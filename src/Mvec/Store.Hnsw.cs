using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private const int HnswMaxCandidates = 4096;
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

    private void CommitIndex(SqliteTransaction tx, HashSet<long>? activated = null, HashSet<long>? previous = null,
        bool batchHnsw = false)
    {
        // The odd sequence marks the interval in which neither a graph nor a cached
        // result can be paired with the latest database transaction.
        var odd = Interlocked.Increment(ref indexRevision);
        var index = Volatile.Read(ref hnsw);
        HnswChange[]? changes = null;
        try
        {
            if (index is not null)
            {
                try { changes = CollectHnswChanges(tx, activated, previous, batchHnsw); }
                catch (SqliteException) { } // Rebuild the derivative instead of preventing the database commit.
            }
            try { tx.Commit(); }
            catch
            {
                index?.Post(odd + 1, []);
                throw;
            }
            index?.Post(odd + 1, changes);
        }
        finally { Interlocked.Increment(ref indexRevision); }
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

    private SearchReply? TrySearchHnsw(SqliteConnection db, SqliteTransaction tx, long revision,
        byte[] vector, int k, bool includeText, int effort, ref long graphTicks, bool measureGraph, TelemetryTrace? trace)
    {
        var index = Volatile.Read(ref hnsw);
        if (index?.Revision != revision)
            return null;

        const string nearest = """
            WITH nearest AS MATERIALIZED (
                SELECT json_extract(value,'$[0]') AS rowid,json_extract(value,'$[1]') AS d
                FROM json_each($neighbors)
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
        using var cmd = Sql(db, nearest + (includeText ? selection : locations), tx, ("$neighbors", ""), ("$k", k));
        var budget = Math.Min(HnswMaxCandidates, Math.Max(32, k * 4));
        var json = new ArrayBufferWriter<byte>();
        var hits = new List<SearchHit>(k);
        var ids = ArrayPool<long>.Shared.Rent(HnswMaxCandidates);
        var distances = ArrayPool<float>.Shared.Rent(HnswMaxCandidates);
        try
        {
            while (true)
            {
                var graphStart = measureGraph || trace is not null ? Stopwatch.GetTimestamp() : 0;
                var count = index.Search(revision, vector, ids.AsSpan(0, budget), distances.AsSpan(0, budget), effort);
                if (measureGraph)
                    graphTicks += Stopwatch.GetTimestamp() - graphStart;
                trace?.Phase("hnsw_graph", graphStart);
                if (count < 0)
                    return null;
                trace?.Count("hnsw_candidate_searches", 1);
                trace?.Count("hnsw_candidate_count", count);
                var materializeStart = trace?.Stamp() ?? 0;
                json.ResetWrittenCount();
                using (var output = new Utf8JsonWriter(json))
                {
                    output.WriteStartArray();
                    for (int i = 0; i < count; i++)
                    {
                        output.WriteStartArray();
                        output.WriteNumberValue(ids[i]);
                        output.WriteNumberValue(distances[i]);
                        output.WriteEndArray();
                    }
                    output.WriteEndArray();
                }
                cmd.Parameters[0].Value = Encoding.UTF8.GetString(json.WrittenSpan);
                hits.Clear();
                using var rows = cmd.ExecuteReader();
                while (rows.Read())
                    hits.Add(new(rows.GetString(0), Math.Clamp(1 - rows.GetDouble(6), -1, 1),
                        rows.GetString(1), rows.GetInt32(2), rows.GetInt32(3), rows.GetInt32(4), rows.GetInt32(5)));
                trace?.Phase("hnsw_materialize", materializeStart);
                if (hits.Count == k || count < budget || budget == HnswMaxCandidates)
                    return new("hnsw", hits.ToArray());
                budget = Math.Min(budget * 2, HnswMaxCandidates);
            }
        }
        finally
        {
            ArrayPool<long>.Shared.Return(ids);
            ArrayPool<float>.Shared.Return(distances);
        }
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
        private long resetAfter = -1;
        private long changeBytes;
        private HnswGraph? graph;
        private long revision = -1;
        private long generation;
        private int growth;
        private int liveCount;
        private int baselineSize;
        private Task? worker;
        private long retryNotBefore;
        private long checkpointRevision = -1;

        public long Revision => Volatile.Read(ref revision);
        public long Generation => Volatile.Read(ref generation);

        public void Ensure()
        {
            if (Revision >= 0)
                return;
            lock (pending) Schedule();
        }

        public void Post(long committed, HnswChange[]? delta)
        {
            var bytes = delta?.Sum(c => 32L + (c.Vector?.Length ?? 0)) ?? 0;
            lock (pending)
            {
                if (delta is null || updates.Count == MaxPendingBatches || changeBytes + bytes > MaxHnswDeltaBytes)
                {
                    resetAfter = committed;
                    updates.Clear();
                    changeBytes = 0;
                }
                else
                {
                    updates.Enqueue(new GraphUpdate(committed, delta, bytes));
                    changeBytes += bytes;
                }
                Schedule();
            }
        }

        public int Search(long expected, byte[] vector, Span<long> ids, Span<float> distances, int effort)
        {
            if (Revision != expected || !published.TryEnterReadLock(0))
                return -1;
            try { return Revision == expected && graph is not null ? graph.Search(vector, ids, distances, effort) : -1; }
            finally { published.ExitReadLock(); }
        }

        private void Schedule()
        {
            if (worker is null && Stopwatch.GetTimestamp() >= retryNotBefore && !stop.IsCancellationRequested)
                worker = Task.Run(Run);
        }

        private void Run()
        {
            try
            {
                while (true)
                {
                    stop.Token.ThrowIfCancellationRequested();
                    var current = Revision;
                    GraphUpdate? next = null;
                    lock (pending)
                    {
                        while (updates.TryPeek(out var old) && old.Revision <= current)
                            changeBytes -= updates.Dequeue().Bytes;
                        if (current >= resetAfter && current >= 0)
                        {
                            if (!updates.TryDequeue(out next))
                            {
                                worker = null;
                                return;
                            }
                            changeBytes -= next.Bytes;
                        }
                    }
                    if (next is { } update && update.Revision == current + 2)
                    {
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
                }
            }
        }

        private void Apply(GraphUpdate update)
        {
            published.EnterWriteLock();
            try
            {
                Volatile.Write(ref revision, -1);
                foreach (var item in update.Changes)
                {
                    stop.Token.ThrowIfCancellationRequested();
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
            for (var attempt = 0; attempt < 32; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                var before = Volatile.Read(ref store.indexRevision);
                if ((before & 1) != 0)
                {
                    Thread.Sleep(2);
                    continue;
                }
                using var tx = db.BeginTransaction(deferred: true);
                using var size = Sql(db, "SELECT count(*) FROM vectors", tx);
                var count = (long)size.ExecuteScalar()!;
                if (before != Volatile.Read(ref store.indexRevision))
                    continue;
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
            throw new IOException("HNSW could not acquire a stable index revision for its snapshot.");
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
            published.EnterWriteLock();
            try
            {
                graph?.Dispose();
                graph = next;
                liveCount = baselineSize = points;
                growth = 0;
                if (next is not null)
                    Interlocked.Increment(ref generation);
                Volatile.Write(ref revision, at);
            }
            finally { published.ExitWriteLock(); }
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
