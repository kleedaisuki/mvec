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

    public SearchReply Search(byte[] vector, int k, string? requestedMode, bool includeText = true,
        bool cacheable = false, TelemetryTrace? trace = null)
    {
        lock (readGate)
        {
            if (!cacheable)
                return SearchSnapshot(vector, k, requestedMode, includeText);

            var revision = Volatile.Read(ref indexRevision);
            if ((revision & 1) != 0)
                return SearchSnapshot(vector, k, requestedMode, includeText);

            var cache = searchResults ??= new();
            var key = new SearchKey(vector, k, requestedMode, includeText);
            if (cache.Find(revision, key) is { } hit)
            {
                trace?.Count("search_cache_hit", 1);
                return hit;
            }

            var result = SearchSnapshot(vector, k, requestedMode, includeText);
            if (revision == Volatile.Read(ref indexRevision))
                cache.Add(key, result);
            return result;
        }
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
