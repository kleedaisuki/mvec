using System.Numerics;
using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private long indexRevision;
    private SearchResults? searchResults;

    private void CommitIndex(SqliteTransaction tx)
    {
        // The serialized index writer makes the revision odd around commit.
        // WAL readers can still run, but cannot reuse or cache that snapshot.
        Interlocked.Increment(ref indexRevision);
        try { tx.Commit(); }
        finally { Interlocked.Increment(ref indexRevision); }
    }

    private readonly Lock resultGate = new();
    private static readonly int ReaderCount = Math.Min(4, Environment.ProcessorCount);
    private readonly SqliteConnection?[] queryReaders = new SqliteConnection?[ReaderCount];
    private readonly SemaphoreSlim querySlots = new(ReaderCount);
    private readonly Lock poolGate = new();
    private uint leasedSlots;

    public async ValueTask<SearchReply> SearchAsync(byte[] vector, int k, string? requestedMode,
        bool includeText, bool cacheable, TelemetryTrace? trace, CancellationToken ct)
    {
        var key = new SearchKey(vector, k, requestedMode, includeText);
        if (cacheable && FindCached(key, out _) is { } firstHit)
        {
            trace?.Count("search_cache_hit", 1);
            return firstHit;
        }

        var queued = trace?.Stamp() ?? 0;
        await querySlots.WaitAsync(ct);
        trace?.Phase("sqlite_queue", queued);
        try
        {
            ct.ThrowIfCancellationRequested();
            long revision = -1;
            if (cacheable && FindCached(key, out revision) is { } hit)
            {
                trace?.Count("search_cache_hit", 1);
                return hit;
            }

            int slot;
            lock (poolGate)
            {
                slot = BitOperations.TrailingZeroCount(~leasedSlots);
                leasedSlots |= 1U << slot;
            }

            SearchReply result;
            try
            {
                result = SearchWithReader(slot, vector, k, requestedMode, includeText);
            }
            finally
            {
                lock (poolGate)
                    leasedSlots &= ~(1U << slot);
            }

            if ((revision & 1) == 0)
                RememberResult(revision, key, result);
            return result;
        }
        finally { querySlots.Release(); }
    }

    private SearchReply SearchWithReader(int slot, byte[] vector, int k, string? requestedMode, bool includeText)
    {
        if (slot != 0)
        {
            var db = queryReaders[slot] ??= OpenQueryReader(overflow: true);
            return SearchSnapshot(db, vector, k, requestedMode, includeText);
        }

        // Reuse the control connection and existing pager budget on the usual single-query path.
        lock (readGate)
            return SearchSnapshot(reader, vector, k, requestedMode, includeText);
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
            ConfigureQueryMapping(db);
            return db;
        }
        catch
        {
            db.Dispose();
            throw;
        }
    }

    private void ConfigureQueryMapping(SqliteConnection db)
    {
        if (search.MmapBytes == 0)
            return;
        using var configure = Sql(db, FormattableString.Invariant($"PRAGMA mmap_size={search.MmapBytes}"));
        configure.ExecuteScalar();
    }

    private SearchReply? FindCached(SearchKey key, out long revision)
    {
        lock (resultGate)
        {
            revision = Volatile.Read(ref indexRevision);
            return (revision & 1) == 0 ? searchResults?.Find(revision, key) : null;
        }
    }

    private void RememberResult(long revision, SearchKey key, SearchReply result)
    {
        lock (resultGate)
        {
            if (revision != Volatile.Read(ref indexRevision))
                return;
            var cache = searchResults ??= new();
            if (cache.Find(revision, key) is null)
                cache.Add(key, result);
        }
    }

    private void DisposeQueryReaders()
    {
        foreach (var db in queryReaders)
            db?.Dispose();
        querySlots.Dispose();
    }

    // The embedding cache shares the same immutable vector reference on a
    // repeated query. Entries do not compare or hash every float in the vector.
    private readonly record struct SearchKey(byte[] Vector, int Count, string? Mode, bool IncludeText);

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
