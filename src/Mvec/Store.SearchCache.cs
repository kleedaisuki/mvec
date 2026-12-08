using System.Diagnostics;
using System.Numerics;
using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private long indexRevision;
    private SearchResults? searchResults;
    private readonly Dictionary<(long Revision, SearchKey Query), Ranking> rankings = new();

    private readonly Lock resultGate = new();
    private readonly SqliteConnection?[] queryReaders;
    private readonly SemaphoreSlim querySlots;
    private readonly int fixedReaderLimit;
    private readonly int automaticReaderLimit;
    private readonly Lock poolGate = new();
    private ulong leasedSlots;

    public async ValueTask<SearchReply> SearchAsync(byte[] vector, int k, string? requestedMode,
        bool includeText, bool cacheable, TelemetryTrace? trace, CancellationToken ct, bool automaticStorage = false,
        PathScope? scope = null)
    {
        ct.ThrowIfCancellationRequested();
        DescribeStorageTier(automaticStorage, trace);
        if (scope?.IsUnrestricted == true)
            scope = null;
        cacheable &= scope is null;
        var policy = requestedMode ?? search.Mode;
        var automaticAlgorithm = scope is null && policy == "auto";
        var plan = scope is null ? ChoosePlan(policy, k, includeText) : SearchPlan.Exact;
        var generation = plan.Algorithm == SearchAlgorithm.Hnsw ? HnswGeneration : 0;
        var key = new SearchKey(vector, k, plan, includeText, generation);
        var job = cacheable ? LookupSearch(key, register: false) : default;
        if (job.Result is { } firstHit)
        {
            trace?.Count("search_cache_hit", 1);
            return firstHit;
        }
        if (job.Shared is { } running)
            return await ShareRankingAsync(running, trace, ct);

        var queued = trace?.Stamp() ?? 0;
        var observeQueue = automaticStorage || automaticAlgorithm;
        var storageQueued = observeQueue ? Stopwatch.GetTimestamp() : 0;
        var adaptiveAdmission = automaticStorage ? GetAdaptiveReaders() : null;
        if (adaptiveAdmission is not null)
            await adaptiveAdmission.EnterAsync(ct);
        else
            await querySlots.WaitAsync(ct);
        var storageQueueTicks = observeQueue ? Stopwatch.GetTimestamp() - storageQueued : 0;
        trace?.Phase("sqlite_queue", queued);
        try
        {
            ct.ThrowIfCancellationRequested();
            job = cacheable ? LookupSearch(key, register: true) : default;
            if (job.Result is { } hit)
            {
                trace?.Count("search_cache_hit", 1);
                return hit;
            }
            if (job.Shared is null)
                return ExecuteRanking(key, job.Owner, trace, automaticAlgorithm, automaticStorage, storageQueueTicks, scope, ct);
        }
        finally
        {
            if (adaptiveAdmission is not null)
                adaptiveAdmission.Leave();
            else
            {
                querySlots.Release();
                Volatile.Read(ref adaptiveReaders)?.FixedLaneReleased();
            }
        }

        return await ShareRankingAsync(job.Shared, trace, ct);
    }

    private SearchReply ExecuteRanking(SearchKey key, Ranking? ranking, TelemetryTrace? trace,
        bool automaticAlgorithm, bool automaticStorage, long storageQueueTicks, PathScope? scope, CancellationToken ct)
    {
        int slot;
        lock (poolGate)
        {
            slot = BitOperations.TrailingZeroCount(~leasedSlots);
            leasedSlots |= 1UL << slot;
        }

        try
        {
            trace?.Count("search_rank_executions", 1);
            var started = automaticAlgorithm ? Stopwatch.GetTimestamp() : 0;
            var (result, fallback, revision) = SearchWithReader(slot, key.Vector, key.Count, key.Plan, key.IncludeText, trace, automaticStorage,
                storageQueueTicks, scope, ct);
            if (ranking is not null)
                PublishRanking(key, ranking, result);
            if (automaticAlgorithm)
                ObserveAlgorithm(key, revision, Stopwatch.GetTimestamp() - started, storageQueueTicks, result, fallback);
            return result;
        }
        catch (Exception ex) when (ranking is not null)
        {
            lock (resultGate)
                rankings.Remove((ranking.Revision, key));
            if (ranking.Reply is { } reply)
            {
                reply.SetException(ex);
                _ = reply.Task.Exception;
            }
            throw;
        }
        finally
        {
            lock (poolGate)
                leasedSlots &= ~(1UL << slot);
        }
    }

    private static async ValueTask<SearchReply> ShareRankingAsync(
        Task<SearchReply> ranking, TelemetryTrace? trace, CancellationToken ct)
    {
        trace?.Count("search_rank_shared", 1);
        var started = trace?.Stamp() ?? 0;
        try { return await ranking.WaitAsync(ct); }
        finally { trace?.Phase("sqlite_shared", started); }
    }

    private (SearchReply Reply, RankFallback Fallback, long Revision) SearchWithReader(int slot, byte[] vector, int k, SearchPlan plan,
        bool includeText,
        TelemetryTrace? trace, bool automaticStorage, long storageQueueTicks, PathScope? scope, CancellationToken ct)
    {
        if (slot != 0)
        {
            var db = queryReaders[slot] ??= OpenQueryReader(overflow: true);
            return Rank(db);
        }

        // Reuse the control connection and existing pager budget on the usual single-query path.
        lock (readGate)
            return Rank(reader);

        (SearchReply, RankFallback, long) Rank(SqliteConnection db)
        {
            var read = BeginStorageRead(slot, db, automaticStorage, storageQueueTicks, plan, trace);
            // Scoped scans use different work from a global exact scan. Share the
            // reader policy without feeding scoped costs into its global model.
            if (scope is not null)
                return (RankScoped(db, scope, vector, k, includeText, trace, ct), RankFallback.None, 0);
            var result = SearchSnapshot(db, vector, k, plan, includeText, out var graphTicks, out var fallback, out var revision, trace,
                measureGraph: automaticStorage);
            FinishStorageRead(read, result, graphTicks);
            return (result, fallback, revision);
        }
    }

    private SqliteConnection OpenQueryReader(bool overflow)
    {
        var db = Open();
        try
        {
            if (overflow)
            {
                using var configure = Sql(db, "PRAGMA query_only=ON; PRAGMA cache_size=-512;");
                configure.ExecuteNonQuery();
            }
            if (search.MmapBytes != 0)
                ApplyMapping(db, search.MmapBytes);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private static int ApplyMapping(SqliteConnection db, int bytes)
    {
        using var configure = Sql(db, FormattableString.Invariant($"PRAGMA mmap_size={bytes}"));
        return configure.ExecuteScalar() is long applied ? (int)Math.Min(applied, int.MaxValue) : 0;
    }

    private SearchJob LookupSearch(SearchKey key, bool register)
    {
        lock (resultGate)
        {
            var revision = Volatile.Read(ref indexRevision);
            if ((revision & 1) != 0)
                return default;
            if (searchResults?.Find(revision, key) is { } cached)
                return new(cached, null, null);
            if (rankings.TryGetValue((revision, key), out var active))
                return new(null, null, active.Join());
            if (!register)
                return default;

            // Only a reader lease can create a flight. Its synchronous WAL
            // read stays owned by the initiating handler until completion.
            var ranking = new Ranking(revision);
            rankings.Add((revision, key), ranking);
            return new(null, ranking, null);
        }
    }

    private void PublishRanking(SearchKey key, Ranking ranking, SearchReply result)
    {
        lock (resultGate)
        {
            if (ranking.Revision == Volatile.Read(ref indexRevision) && key.Plan.Name == result.Mode)
            {
                var cache = searchResults ??= new();
                if (cache.Find(ranking.Revision, key) is null)
                    cache.Add(key, result);
            }
            rankings.Remove((ranking.Revision, key));
        }
        ranking.Reply?.SetResult(result);
    }

    private void DisposeQueryReaders()
    {
        DisposeAdaptiveReaders();
        foreach (var db in queryReaders)
            db?.Dispose();
        querySlots.Dispose();
    }

    // The embedding cache shares the same immutable vector reference on a
    // repeated query. Entries do not compare or hash every float in the vector.
    private readonly record struct SearchKey(byte[] Vector, int Count, SearchPlan Plan, bool IncludeText, long Generation);
    private readonly record struct SearchJob(SearchReply? Result, Ranking? Owner, Task<SearchReply>? Shared);

    private sealed class Ranking(long revision)
    {
        public long Revision { get; } = revision;
        public TaskCompletionSource<SearchReply>? Reply { get; private set; }

        public Task<SearchReply> Join() =>
            (Reply ??= new(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    private sealed class SearchResults
    {
        private const int MaxEntries = 32;
        private const int MaxBytes = 2 * 1024 * 1024;
        private readonly Dictionary<SearchKey, LinkedListNode<Entry>> entries = new();
        private readonly LinkedList<Entry> recency = new();
        private long revision = -1;
        private int bytes;

        public SearchReply? Find(long currentRevision, SearchKey key)
        {
            if (revision != currentRevision)
            {
                entries.Clear();
                recency.Clear();
                revision = currentRevision;
                bytes = 0;
            }

            if (!entries.TryGetValue(key, out var node))
                return null;
            recency.Remove(node);
            recency.AddFirst(node);
            return node.Value.Result;
        }

        public void Add(SearchKey key, SearchReply result)
        {
            var size = 128L + key.Vector.Length;
            foreach (var hit in result.Hits)
                size += 80L + 2L * (hit.Path.Length + hit.Chunk.Length);
            if (size > MaxBytes)
                return;

            while (entries.Count >= MaxEntries || bytes + size > MaxBytes)
            {
                var oldest = recency.Last!;
                recency.RemoveLast();
                entries.Remove(oldest.Value.Key);
                bytes -= oldest.Value.Bytes;
            }
            entries.Add(key, recency.AddFirst(new Entry(key, result, (int)size)));
            bytes += (int)size;
        }

        private sealed record Entry(SearchKey Key, SearchReply Result, int Bytes);
    }
}
