using System.Diagnostics;

namespace Mvec;

internal enum QueryEmbeddingOrigin { Provider, Shared, Cache }

internal readonly record struct QueryEmbedding(byte[] Vector, QueryEmbeddingOrigin Origin);

internal sealed class QueryEmbeddings(Embeddings embeddings, EmbeddingConfig config, CancellationToken lifetimeToken = default)
{
    private readonly Lock gate = new();
    private readonly Dictionary<string, Task<byte[]>> active = new(StringComparer.Ordinal);
    private readonly Dictionary<string, LinkedListNode<Entry>> cached = new(StringComparer.Ordinal);
    private readonly LinkedList<Entry> recency = new();
    private readonly int limit = config.QueryCacheEntries;
    private readonly int byteLimit = config.QueryCacheBytes;
    private readonly TimeSpan lifetime = TimeSpan.FromSeconds(config.QueryCacheSeconds);
    private int bytes;

    public ValueTask<QueryEmbedding> GetAsync(string query, CancellationToken ct, TelemetryTrace? request = null)
    {
        ct.ThrowIfCancellationRequested();
        if (limit == 0)
            return FetchAsync(query, ct, request);

        TaskCompletionSource<byte[]> pending;
        lock (gate)
        {
            if (cached.TryGetValue(query, out var node))
            {
                if (Stopwatch.GetElapsedTime(node.Value.Created) < lifetime)
                {
                    recency.Remove(node);
                    recency.AddFirst(node);
                    return ValueTask.FromResult(new QueryEmbedding(node.Value.Vector, QueryEmbeddingOrigin.Cache));
                }
                Remove(node);
            }
            if (active.TryGetValue(query, out var shared))
                return WaitAsync(shared, QueryEmbeddingOrigin.Shared, ct);
            pending = new(TaskCreationOptions.RunContinuationsAsynchronously);
            active.Add(query, pending.Task);
        }

        _ = CompleteAsync(query, pending, request);
        return WaitAsync(pending.Task, QueryEmbeddingOrigin.Provider, ct);
    }

    private async ValueTask<QueryEmbedding> FetchAsync(string query, CancellationToken ct, TelemetryTrace? request)
    {
        using var provider = TelemetryTrace.Start("query_provider", "search", request?.Client, request?.RequestId);
        var vectors = await embeddings.GetAsync([query], query: true, ct, provider);
        provider?.Complete();
        return new(vectors[0], QueryEmbeddingOrigin.Provider);
    }

    private static async ValueTask<QueryEmbedding> WaitAsync(
        Task<byte[]> pending, QueryEmbeddingOrigin origin, CancellationToken ct) =>
        new(await pending.WaitAsync(ct), origin);

    private async Task CompleteAsync(string query, TaskCompletionSource<byte[]> pending, TelemetryTrace? request)
    {
        try
        {
            // The daemon's HTTP lifetime owns shared work; individual callers can stop waiting.
            var result = await FetchAsync(query, lifetimeToken, request);
            lock (gate)
            {
                var weight = 2 * query.Length + result.Vector.Length;
                if (lifetime > TimeSpan.Zero && weight <= byteLimit)
                {
                    while (recency.Count >= limit || bytes + weight > byteLimit)
                        Remove(recency.Last!);
                    var entry = new Entry(query, result.Vector, Stopwatch.GetTimestamp());
                    cached.Add(query, recency.AddFirst(entry));
                    bytes += weight;
                }
                active.Remove(query);
            }
            pending.SetResult(result.Vector);
        }
        catch (Exception ex)
        {
            lock (gate) active.Remove(query);
            pending.SetException(ex);
            _ = pending.Task.Exception;
        }
    }

    private void Remove(LinkedListNode<Entry> node)
    {
        recency.Remove(node);
        cached.Remove(node.Value.Query);
        bytes -= node.Value.Bytes;
    }

    private sealed record Entry(string Query, byte[] Vector, long Created)
    {
        public int Bytes => 2 * Query.Length + Vector.Length;
    }
}
