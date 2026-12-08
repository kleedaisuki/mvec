using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Numerics;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private const int HnswMaxCandidates = 4096;
    private const int HnswMaxOverlayIds = 4096;
    private const int CandidatePairBytes = sizeof(long) + sizeof(float);
    private const string RankRevisionKey = "rank_revision";
    private const long MaxHnswDeltaBytes = 64 * 1024 * 1024;
    private readonly string hnswCheckpoint;
    private HnswMaintenance? hnsw;
    private readonly Lock hnswStart = new();

    private void EnsureHnsw()
    {
        var index = Volatile.Read(ref hnsw);
        if (index is null)
            lock (hnswStart)
            {
                index = hnsw;
                if (index is null)
                    Volatile.Write(ref hnsw, index = new HnswMaintenance(this));
            }
        index.Ensure();
    }

    private bool HnswReady(long revision) => Volatile.Read(ref hnsw)?.Revision == revision;
    private long HnswGeneration => Volatile.Read(ref hnsw)?.Generation ?? 0;
    private bool HnswPreparationInProgress => Volatile.Read(ref hnsw)?.Preparing == true;

    private void CommitIndex(SqliteTransaction tx, HashSet<long>? activated = null, HashSet<long>? previous = null,
        bool batchHnsw = false)
    {
        var index = Volatile.Read(ref hnsw);
        HnswChange[]? changes = null;
        if (index is not null)
        {
            try { changes = CollectHnswChanges(tx, activated, previous, batchHnsw); }
            catch (SqliteException) { } // Rebuild the derivative instead of preventing the database commit.
        }

        // The WAL snapshot, not the time at which COMMIT returns, determines
        // which delta a reader can use. Publish the immutable delta before commit.
        var odd = Interlocked.Increment(ref indexRevision);
        var next = odd + 1;
        try
        {
            SetMeta(RankRevisionKey, next.ToString(System.Globalization.CultureInfo.InvariantCulture), tx);
            index?.Stage(next, changes);
            if (batchHnsw || activated is not null || previous is not null)
                MarkAlgorithmWrite();
            tx.Commit();
            if (Volatile.Read(ref hnsw) is { } current)
            {
                if (current != index)
                    current.Stage(next, null);
                current.Published(next);
            }
        }
        catch { index?.Aborted(next); throw; }
        finally { Interlocked.Increment(ref indexRevision); }
    }

    private readonly record struct RankView(long Revision, bool Trained);
    private readonly record struct OverlayView(long Floor, long Target, Dictionary<long, byte[]?>? Changes);

    private static RankView ReadRankView(SqliteConnection db, SqliteTransaction? tx = null)
    {
        using var snapshot = Sql(db, """
            SELECT COALESCE(CAST((SELECT value FROM metadata WHERE key='rank_revision') AS INTEGER), 0),
                   (SELECT value FROM metadata WHERE key='mode') IS 'ann'
            """, tx);
        using var rows = snapshot.ExecuteReader();
        rows.Read();
        return new(rows.GetInt64(0), rows.GetBoolean(1));
    }

    private HnswChange[]? CollectHnswChanges(SqliteTransaction tx, HashSet<long>? activated, HashSet<long>? previous,
        bool batch)
    {
        const string select = """
            SELECT d.id,e.vector
            FROM affected d LEFT JOIN embeddings e ON e.id=d.id
                AND EXISTS (SELECT 1 FROM chunks c WHERE c.embedding=d.id)
            ORDER BY e.id
            """;
        const string staged = """
            WITH affected(id) AS (SELECT embedding FROM mvec_refs UNION SELECT embedding FROM mvec_old)
            """;
        const string ids = """
            WITH affected(id) AS (SELECT value FROM json_each($ids))
            """;
        if (!batch && activated is not { Count: > 0 } && previous is not { Count: > 0 })
            return [];

        using var cmd = batch ? Sql(writer, staged + "\n" + select, tx)
            : Sql(writer, ids + "\n" + select, tx,
                ("$ids", "[" + string.Join(',', activated!.Concat(previous!).Distinct()) + "]"));
        using var rows = cmd.ExecuteReader();
        var changes = new List<HnswChange>();
        long bytes = 0;
        while (rows.Read())
        {
            var deleted = rows.IsDBNull(1);
            bytes += 32 + (deleted ? 0 : rows.GetBytes(1, 0, null, 0, 0));
            if (bytes > MaxHnswDeltaBytes)
                return null;
            changes.Add(new(rows.GetInt64(0), deleted ? null : rows.GetFieldValue<byte[]>(1)));
        }
        return changes.ToArray();
    }

    private SearchReply? TrySearchHnsw(HnswMaintenance index, SqliteConnection db, SqliteTransaction tx, long revision,
        byte[] vector, int k, bool includeText, int effort, ref bool leased, ref long graphTicks, bool measureGraph,
        TelemetryTrace? trace)
    {
        const string ranked = """
            WITH nearest AS (
                SELECT id AS rowid, distance AS d FROM mvec_candidate_pairs($neighbors)
            ),
            ranked AS (
                SELECT c.path,n.rowid,c.start_offset,c.end_offset,c.start_line,c.end_line,n.d,
                    row_number() OVER (PARTITION BY c.path ORDER BY n.d,c.start_offset) AS rank
                FROM nearest n CROSS JOIN chunks c ON c.embedding=n.rowid
            )
            """;
        const string selection = """

            , hits AS MATERIALIZED (
                SELECT path,rowid,start_offset,end_offset,start_line,end_line,d
                FROM ranked WHERE rank=1 ORDER BY d,path LIMIT $k
            )
            SELECT h.path,e.text,h.start_offset,h.end_offset,h.start_line,h.end_line,h.d
            FROM hits h JOIN embeddings e ON e.id=h.rowid ORDER BY h.d,h.path
            """;
        const string locations = """

            SELECT path,'',start_offset,end_offset,start_line,end_line,d
            FROM ranked WHERE rank=1 ORDER BY d,path LIMIT $k
            """;
        using var cmd = Sql(db, ranked + (includeText ? selection : locations), tx,
            ("$neighbors", Array.Empty<byte>()), ("$k", k));
        var budget = Math.Min(HnswMaxCandidates, Math.Max(32, k * 4));
        var hits = new List<SearchHit>(k);
        Span<long> ids = stackalloc long[budget];
        Span<float> distances = stackalloc float[budget];
        Span<GraphCandidate> head = stackalloc GraphCandidate[budget];
        long[]? moreIds = null;
        float[]? moreDistances = null;
        try
        {
            while (true)
            {
                if (!leased && !(leased = index.EnterRead()))
                    return null;
                if (!index.TryGetOverlay(revision, out var overlay))
                {
                    trace?.Count("hnsw_overlay_uncovered", 1);
                    return null;
                }
                var graphStart = measureGraph || trace is not null ? Stopwatch.GetTimestamp() : 0;
                var count = index.Search(vector, ids[..budget], distances[..budget], effort);
                index.ExitRead();
                leased = false;
                if (measureGraph)
                    graphTicks += Stopwatch.GetTimestamp() - graphStart;
                trace?.Phase("hnsw_graph", graphStart);
                if (count < 0)
                    return null;
                trace?.Count("hnsw_candidate_searches", 1);
                trace?.Count("hnsw_candidate_count", count);
                var materializeStart = trace?.Stamp() ?? 0;
                var changed = overlay.Changes;
                var needed = count + (changed?.Count ?? 0);
                GraphCandidate[]? overflow = null;
                Span<GraphCandidate> rankedCandidates = needed <= head.Length
                    ? head : (overflow = ArrayPool<GraphCandidate>.Shared.Rent(needed));
                try
                {
                    var total = 0;
                    for (var i = 0; i < count; i++)
                        if (changed is null || !changed.ContainsKey(ids[i]))
                            rankedCandidates[total++] = new(ids[i], distances[i]);
                    if (changed is { Count: > 0 })
                    {
                        trace?.Count("hnsw_overlay_ids", changed.Count);
                        var query = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(vector);
                        var norm = 1 / MathF.Sqrt(Dot(query, query));
                        foreach (var (id, value) in changed)
                        {
                            if (value is null)
                                continue;
                            var values = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, float>(value);
                            var similarity = Dot(query, values) * norm / MathF.Sqrt(Dot(values, values));
                            rankedCandidates[total++] = new(id, 1 - similarity);
                        }
                        rankedCandidates[..total].Sort();
                    }
                    ProjectCandidates(cmd, rankedCandidates[..total], k, hits);
                }
                finally { if (overflow is not null) ArrayPool<GraphCandidate>.Shared.Return(overflow); }
                trace?.Phase("hnsw_materialize", materializeStart);
                if (hits.Count == k || count < budget || budget == HnswMaxCandidates)
                    return new("hnsw", hits.ToArray());
                budget = Math.Min(budget * 2, HnswMaxCandidates);
                if (moreIds is null)
                {
                    moreIds = ArrayPool<long>.Shared.Rent(HnswMaxCandidates);
                    moreDistances = ArrayPool<float>.Shared.Rent(HnswMaxCandidates);
                    ids = moreIds;
                    distances = moreDistances;
                }
            }
        }
        finally
        {
            if (moreIds is not null) ArrayPool<long>.Shared.Return(moreIds);
            if (moreDistances is not null) ArrayPool<float>.Shared.Return(moreDistances);
        }
    }

    private static void ProjectCandidates(SqliteCommand cmd, ReadOnlySpan<GraphCandidate> candidates, int k,
        List<SearchHit> hits)
    {
        var limit = Math.Min(k, candidates.Length);
        while (true)
        {
            // Distances are ascending; once a prefix has k paths, only ties
            // can still affect which file or chunk wins at the boundary.
            while (limit > 0 && limit < candidates.Length &&
                   candidates[limit - 1].Distance == candidates[limit].Distance)
                limit++;
            var packed = new byte[limit * CandidatePairBytes];
            for (var i = 0; i < limit; i++)
                WriteCandidate(packed.AsSpan(i * CandidatePairBytes), candidates[i].Id, candidates[i].Distance);
            cmd.Parameters[0].Value = packed;
            hits.Clear();
            using (var rows = cmd.ExecuteReader())
                while (rows.Read())
                    hits.Add(new(rows.GetString(0), Math.Clamp(1 - rows.GetDouble(6), -1, 1), rows.GetString(1),
                        rows.GetInt32(2), rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5)));
            if (hits.Count == k || limit == candidates.Length)
                return;
            limit = Math.Min(candidates.Length, 2 * limit);
        }
    }

    private static float Dot(ReadOnlySpan<float> a, ReadOnlySpan<float> b)
    {
        var sum = Vector<float>.Zero;
        var width = Vector<float>.Count;
        var i = 0;
        for (; i + width <= a.Length; i += width)
            sum += new Vector<float>(a.Slice(i, width)) * new Vector<float>(b.Slice(i, width));
        var result = Vector.Sum(sum);
        for (; i < a.Length; i++)
            result += a[i] * b[i];
        return result;
    }

    private readonly record struct GraphCandidate(long Id, float Distance) : IComparable<GraphCandidate>
    {
        public int CompareTo(GraphCandidate other) => Distance.CompareTo(other.Distance);
    }

    private static void WriteCandidate(Span<byte> destination, long id, float distance)
    {
        BinaryPrimitives.WriteInt64LittleEndian(destination, id);
        BinaryPrimitives.WriteSingleLittleEndian(destination[sizeof(long)..], distance);
    }

    private readonly record struct HnswChange(long Id, byte[]? Vector);

    private sealed class HnswMaintenance(Store store) : IDisposable
    {
        private const string CheckpointVersion = "1";
        private const int MaxPendingBatches = 1024;
        private readonly Lock pending = new();
        private readonly ReaderWriterLockSlim published = new();
        private readonly CancellationTokenSource stop = new();
        private readonly Queue<GraphUpdate> updates = new();
        private long committedThrough = Volatile.Read(ref store.indexRevision) & ~1L;
        private long lastRead;
        private long readGap = Stopwatch.Frequency / 250;
        private int pendingIds;
        private long resetAfter = -1;
        private long changeBytes;
        private OverlayView overlay;
        private HnswGraph? graph;
        private long revision = -1;
        private long workingRevision = -1;
        private long generation;
        private int growth;
        private int liveCount;
        private int baselineSize;
        private Task? worker;
        private long retryNotBefore;
        private long checkpointRevision = -1;

        public long Revision => Volatile.Read(ref revision);
        public long Generation => Volatile.Read(ref generation);
        public bool Preparing { get { lock (pending) return worker is not null; } }

        public void Ensure()
        {
            if (Revision >= 0)
                return;
            lock (pending) Schedule();
        }

        public void Stage(long revision, HnswChange[]? delta)
        {
            var bytes = delta?.Sum(c => 32L + (c.Vector?.Length ?? 0)) ?? 0;
            lock (pending)
            {
                if (delta is null || updates.Count == MaxPendingBatches || changeBytes + bytes > MaxHnswDeltaBytes)
                {
                    resetAfter = revision;
                    updates.Clear();
                    changeBytes = 0;
                    pendingIds = 0;
                }
                else
                {
                    updates.Enqueue(new GraphUpdate(revision, delta, bytes));
                    changeBytes += bytes;
                    pendingIds += delta.Length;
                }
            }
        }

        public void Published(long revision)
        {
            lock (pending)
            {
                committedThrough = revision;
                Schedule();
            }
        }

        public void Aborted(long revision)
        {
            lock (pending)
            {
                resetAfter = revision;
                updates.Clear();
                changeBytes = 0;
                pendingIds = 0;
            }
        }

        public bool EnterRead()
        {
            if (Revision < 0)
                return false;
            // Once a graph is published, a short mutation lease is cheaper
            // than scanning the corpus. Cold construction never holds this lock.
            published.EnterReadLock();
            if (graph is not null)
            {
                var now = Stopwatch.GetTimestamp();
                var prior = Interlocked.Exchange(ref lastRead, now);
                var gap = now - prior;
                if (prior != 0 && gap > 0 && gap < Stopwatch.Frequency / 25)
                {
                    var average = Volatile.Read(ref readGap);
                    Volatile.Write(ref readGap, average + (gap - average) / 8);
                }
                return true;
            }
            published.ExitReadLock();
            return false;
        }

        public void ExitRead() => published.ExitReadLock();

        public int Search(byte[] vector, Span<long> ids, Span<float> distances, int effort) =>
            graph?.Search(vector, ids, distances, effort) ?? -1;

        // The graph is leased by the caller. A partial batch may have touched any
        // of its IDs; mask the entire batch and score its live rows in the SQL view.
        public bool TryGetOverlay(long target, out OverlayView result)
        {
            result = default;
            var floor = Revision;
            if (graph is null || target < workingRevision)
                return false;
            if (target == floor)
                return true;

            lock (pending)
            {
                if (resetAfter > floor && resetAfter <= target)
                    return false;
                if (overlay.Floor == floor && overlay.Target == target)
                {
                    result = overlay;
                    return true;
                }
                Dictionary<long, byte[]?>? changed = null;
                var next = floor + 2;
                foreach (var update in updates)
                {
                    if (update.Revision <= floor)
                        continue;
                    if (update.Revision != next || update.Revision > target)
                        return false;
                    foreach (var item in update.Changes)
                    {
                        (changed ??= [])[item.Id] = item.Vector;
                        if (changed.Count > HnswMaxOverlayIds)
                            return false;
                    }
                    if (update.Revision == target)
                    {
                        result = overlay = new(floor, target, changed);
                        return true;
                    }
                    next += 2;
                }
            }
            return false;
        }

        private void Schedule()
        {
            if (worker is null && Stopwatch.GetTimestamp() >= retryNotBefore && !stop.IsCancellationRequested)
                worker = Task.Run(Run);
        }

        private async Task Run()
        {
            try
            {
                while (true)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var current = Revision;
                    GraphUpdate? next = null;
                    long delay = 0;
                    lock (pending)
                    {
                        while (updates.TryPeek(out var old) && old.Revision <= current)
                        {
                            changeBytes -= updates.Dequeue().Bytes;
                            pendingIds -= old.Changes.Length;
                        }
                        if (current >= 0 && (current >= resetAfter || resetAfter > committedThrough))
                        {
                            if (updates.TryPeek(out var ready) && ready.Revision <= committedThrough)
                            {
                                next = ready;
                                // Keep serving scored deltas across a read burst.
                                // Larger backlogs use the incremental worker immediately.
                                if (pendingIds < HnswMaxOverlayIds / 2)
                                {
                                    var grace = Math.Clamp(4 * Volatile.Read(ref readGap), Stopwatch.Frequency / 500,
                                        Stopwatch.Frequency / 60);
                                    delay = Volatile.Read(ref lastRead) + grace - Stopwatch.GetTimestamp();
                                }
                            }
                            else
                            {
                                worker = null;
                                return;
                            }
                        }
                    }
                    if (next is { } update && update.Revision == current + 2)
                    {
                        if (delay > 0)
                        {
                            await Task.Delay(TimeSpan.FromMilliseconds(Math.Max(1, delay * (1000.0 / Stopwatch.Frequency))),
                                stop.Token);
                            continue;
                        }
                        Apply(update);
                        continue;
                    }
                    SetGraph(null, -1);
                    var (rebuilt, snapshot, fromCheckpoint) = Build();
                    SetGraph(rebuilt, snapshot.Revision, snapshot.Count);
                    if (fromCheckpoint)
                    {
                        checkpointRevision = snapshot.Revision;
                        Console.Error.WriteLine($"mvec: loaded HNSW checkpoint ({snapshot.Count} live vectors)");
                    }
                    else
                    {
                        Console.Error.WriteLine($"mvec: built HNSW ({snapshot.Count} live vectors)");
                        SaveCheckpoint(rebuilt, snapshot);
                    }
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                lock (pending) worker = null;
            }
            catch (Exception ex) when (ex is IOException or SqliteException or AggregateException or DllNotFoundException
                                      or EntryPointNotFoundException or OutOfMemoryException)
            {
                SetGraph(null, -1);
                Console.Error.WriteLine($"mvec: HNSW: {ex.Message}");
                lock (pending)
                {
                    retryNotBefore = Stopwatch.GetTimestamp() + 10L * Stopwatch.Frequency;
                    worker = null;
                    updates.Clear();
                    changeBytes = 0;
                    pendingIds = 0;
                }
            }
        }

        private void Apply(GraphUpdate update)
        {
            var position = 0;
            while (position < update.Changes.Length)
            {
                published.EnterWriteLock();
                try
                {
                    workingRevision = update.Revision;
                    // Slice a large insertion batch so an interactive reader can
                    // traverse the graph and score still-staged IDs between slices.
                    var end = Stopwatch.GetTimestamp() + Stopwatch.Frequency / 4_000;
                    do
                    {
                        stop.Token.ThrowIfCancellationRequested();
                        var item = update.Changes[position++];
                        if (item.Vector is { } vector)
                        {
                            if (graph!.Add(item.Id, vector))
                            {
                                liveCount++;
                                growth++;
                            }
                        }
                        else if (graph!.Delete(item.Id))
                        {
                            liveCount--;
                            growth++;
                        }
                    }
                    while (position < update.Changes.Length && Stopwatch.GetTimestamp() < end);
                }
                finally { published.ExitWriteLock(); }
                // Register as a writer only after readers waiting on this
                // slice have acquired their leases; otherwise writer priority
                // turns a sequence of short mutations into one long barrier.
                var readers = new SpinWait();
                while (published.WaitingReadCount != 0 && !stop.IsCancellationRequested)
                    readers.SpinOnce();
            }

            published.EnterWriteLock();
            try
            {
                workingRevision = update.Revision;
                if (growth >= Math.Max(128, baselineSize / 8))
                {
                    growth = 0;
                    baselineSize = liveCount;
                    Interlocked.Increment(ref generation);
                }
                Volatile.Write(ref revision, update.Revision);
            }
            finally { published.ExitWriteLock(); }
        }

        private (HnswGraph Graph, HnswSnapshot Snapshot, bool FromCheckpoint) Build()
        {
            if (GetCheckpoint() is { } checkpoint)
            {
                var match = ReadSnapshot(captureVectors: false, stop.Token);
                var graph = TryLoadCheckpoint(checkpoint, match);
                if (graph is not null)
                    return (graph, match, true);
            }
            var snapshot = ReadSnapshot(captureVectors: true, stop.Token);
            var vectors = snapshot.Vectors!;
            var rebuilt = new HnswGraph(snapshot.Dimensions, snapshot.Count, snapshot.Limit);
            try
            {
                if (!rebuilt.IsAvailable)
                    throw new IOException("HNSW could not allocate its graph.");
                var options = new ParallelOptions
                {
                    CancellationToken = stop.Token,
                    MaxDegreeOfParallelism = Math.Clamp(Environment.ProcessorCount / 2, 1, 12)
                };
                Parallel.ForEach(vectors, options, item => rebuilt.BuildAdd(item.Id, item.Vector!));
                return (rebuilt, snapshot, false);
            }
            catch { rebuilt.Dispose(); throw; }
        }

        private HnswSnapshot ReadSnapshot(bool captureVectors, CancellationToken ct)
        {
            using var db = store.Open();
            ct.ThrowIfCancellationRequested();
            using var tx = db.BeginTransaction(deferred: true);
            var before = ReadRankView(db, tx).Revision;
            using var size = Sql(db, "SELECT count(*) FROM vectors", tx);
            var count = (long)size.ExecuteScalar()!;
            if (count == 0)
                throw new IOException("HNSW will build after embeddings are committed.");
            using var cmd = Sql(db, """
                SELECT e.id,e.vector FROM embeddings e
                WHERE EXISTS (SELECT 1 FROM chunks c WHERE c.embedding=e.id)
                ORDER BY e.id
                """, tx);
            using var signature = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            signature.AppendData(Encoding.UTF8.GetBytes(Meta(db, "space", tx) ?? ""));
            using var rows = cmd.ExecuteReader();
            if (!rows.Read())
                throw new IOException("HNSW snapshot contains no live embeddings.");
            var width = (int)rows.GetBytes(1, 0, null, 0, 0);
            var capacity = Capacity(width);
            if (count > capacity)
                throw new IOException($"HNSW cannot hold {count} vectors in the available memory budget (capacity {capacity}).");
            var ready = captureVectors ? new HnswChange[(int)count] : null;
            var actual = DigestVectors(rows, width, signature, ready, ct);
            if (actual != count)
                throw new IOException("HNSW snapshot membership differs from the active vector index.");
            return new(ready, width / sizeof(float), (int)count, capacity, before,
                Convert.ToHexString(signature.GetHashAndReset()));
        }

        private static int DigestVectors(SqliteDataReader rows, int width, IncrementalHash signature,
            HnswChange[]? ready, CancellationToken ct)
        {
            var buffer = ready is null ? ArrayPool<byte>.Shared.Rent(width) : null;
            Span<byte> idBytes = stackalloc byte[sizeof(long)];
            var next = 0;
            try
            {
                do
                {
                    ct.ThrowIfCancellationRequested();
                    var id = rows.GetInt64(0);
                    BinaryPrimitives.WriteInt64LittleEndian(idBytes, id);
                    signature.AppendData(idBytes);
                    if (buffer is not null)
                    {
                        if (rows.GetBytes(1, 0, null, 0, 0) != width || rows.GetBytes(1, 0, buffer, 0, width) != width)
                            throw new IOException("HNSW checkpoint has inconsistent vector dimensions.");
                        signature.AppendData(buffer.AsSpan(0, width));
                    }
                    else
                    {
                        var vector = rows.GetFieldValue<byte[]>(1);
                        if (vector.Length != width)
                            throw new IOException("HNSW snapshot has inconsistent vector dimensions.");
                        signature.AppendData(vector);
                        ready![next] = new(id, vector);
                    }
                    next++;
                }
                while (rows.Read());
                return next;
            }
            finally
            {
                if (buffer is not null)
                    ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        private static string CheckpointFormat =>
            CheckpointVersion + ":" + System.Runtime.InteropServices.RuntimeInformation.ProcessArchitecture;

        private Checkpoint? GetCheckpoint()
        {
            try
            {
                var file = new FileInfo(store.hnswCheckpoint + ".stamp");
                if (!file.Exists || file.Length > 256)
                    return null;
                var lines = File.ReadAllLines(file.FullName);
                if (lines is [var format, var identity, var payload] && format == CheckpointFormat
                    && identity.Length == 64 && payload.Length == 64)
                    return new(identity, payload);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return null;
        }

        private HnswGraph? TryLoadCheckpoint(Checkpoint checkpoint, HnswSnapshot snapshot)
        {
            if (checkpoint.Identity != snapshot.Identity)
                return null;
            try
            {
                using var stream = File.OpenRead(store.hnswCheckpoint);
                if (Convert.ToHexString(SHA256.HashData(stream)) != checkpoint.Payload)
                    return null;
                var loaded = HnswGraph.Load(snapshot.Dimensions, snapshot.Count, snapshot.Limit, store.hnswCheckpoint);
                if (loaded.IsAvailable)
                    return loaded;
                loaded.Dispose();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            return null;
        }

        private void SaveCheckpoint(HnswGraph index, HnswSnapshot snapshot)
        {
            var path = store.hnswCheckpoint;
            var temp = path + ".tmp";
            try
            {
                if (!index.Save(temp))
                    return;
                string payload;
                using (var stream = File.OpenRead(temp))
                    payload = Convert.ToHexString(SHA256.HashData(stream));
                File.WriteAllLines(temp + ".stamp", [CheckpointFormat, snapshot.Identity, payload]);
                File.Move(temp, path, overwrite: true);
                File.Move(temp + ".stamp", path + ".stamp", overwrite: true);
                checkpointRevision = snapshot.Revision;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Console.Error.WriteLine($"mvec: HNSW checkpoint: {ex.Message}");
            }
        }

        private static int Capacity(int vectorBytes)
        {
            // Preparing a graph temporarily retains both the copied vectors and native storage.
            var memory = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return (int)Math.Clamp(memory / 3 / (2L * vectorBytes + 512), 1, 10_000_000);
        }

        private void SetGraph(HnswGraph? next, long at, int points = 0)
        {
            HnswGraph? retired;
            published.EnterWriteLock();
            try
            {
                retired = graph;
                graph = next;
                workingRevision = at;
                liveCount = baselineSize = points;
                growth = 0;
                if (next is not null)
                    Interlocked.Increment(ref generation);
                Volatile.Write(ref revision, at);
            }
            finally { published.ExitWriteLock(); }
            retired?.Dispose();
        }

        public void Dispose()
        {
            stop.Cancel();
            Task? active;
            lock (pending) active = worker;
            active?.GetAwaiter().GetResult();
            if (graph is { } prepared && Revision >= 0 && checkpointRevision != Revision
                && (long)liveCount * (prepared.VectorBytes + 512) <= 64 * 1024 * 1024)
            {
                // This is a regenerable derivative. Limit an extra fingerprint pass during shutdown.
                using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(2));
                try
                {
                    var snapshot = ReadSnapshot(captureVectors: false, budget.Token);
                    if (snapshot.Revision == Revision && !budget.IsCancellationRequested)
                        SaveCheckpoint(prepared, snapshot);
                }
                catch (Exception ex) when (ex is IOException or SqliteException or OperationCanceledException) { }
            }
            SetGraph(null, -1);
            published.Dispose();
            stop.Dispose();
        }

        private sealed record GraphUpdate(long Revision, HnswChange[] Changes, long Bytes);
        private sealed record Checkpoint(string Identity, string Payload);
        private sealed record HnswSnapshot(HnswChange[]? Vectors, int Dimensions, int Count, int Limit,
            long Revision, string Identity);
    }
}
