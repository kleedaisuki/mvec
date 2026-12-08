using System.Diagnostics;

namespace Mvec;

internal sealed partial class Indexer
{
    private static readonly Task<string?> Clean = Task.FromResult<string?>(null);
    private static readonly TimeSpan SnapshotBatchWindow = TimeSpan.FromMilliseconds(12);
    private RefreshPass? running;
    private RefreshPass? queued;

    public Task<string?> RefreshAsync(CancellationToken ct, bool snapshot, TelemetryTrace? request)
    {
        lock (gate)
        {
            var detached = snapshot && lastScan.HasValue;
            var target = RequestPass(train: true, detached, ct, request);
            if (request is not null)
            {
                request.RefreshId = target?.Trace?.RefreshId;
                if (detached)
                    request.Count("search_snapshot", 1);
            }
            return detached ? Clean : target?.Completion.Task ?? Clean;
        }
    }

    public Task<string?> StopAsync(bool flush, CancellationToken ct, TelemetryTrace? trace = null)
    {
        watcher.EnableRaisingEvents = false;
        lock (gate)
        {
            var target = flush ? RequestPass(train: false, detached: false, ct, trace) : queued ?? running;
            queued?.Expedite();
            if (trace is not null)
                trace.RefreshId = target?.Trace?.RefreshId;
            return target?.Completion.Task ?? Clean;
        }
    }

    // Only search and shutdown arm the worker. Watcher events merely accumulate
    // in the set that the next admitted pass will take.
    private RefreshPass? RequestPass(bool train, bool detached, CancellationToken ct, TelemetryTrace? request)
    {
        if (queued is null && (ScanDue() || pending.Count != 0 || (!train && running is not null)))
        {
            var trace = TelemetryTrace.Start("refresh", train ? "search" : "shutdown", request?.Client, request?.RequestId);
            queued = new RefreshPass(train, detached, trace);
            if (running is null)
                _ = Task.Run(() => RunPassesAsync(ct), CancellationToken.None);
        }
        if (!detached)
            queued?.Expedite();
        return queued ?? running;
    }

    private bool ScanDue() => needsScan ||
        (running?.Reconcile != true && lastScan is { } time && Stopwatch.GetElapsedTime(time) >= reconcileInterval);

    private async Task RunPassesAsync(CancellationToken ct)
    {
        while (true)
        {
            RefreshPass pass;
            lock (gate)
                pass = queued!;

            if (pass.Batch is { Task.IsCompleted: false } batch &&
                (SnapshotBatchWindow - Stopwatch.GetElapsedTime(pass.QueuedAt)) is { Ticks: > 0 } delay)
            {
                var started = pass.Trace?.Stamp() ?? 0;
                await Task.WhenAny(batch.Task, Task.Delay(delay, ct));
                pass.Trace?.Phase("snapshot_batch", started);
            }

            HashSet<string> paths;
            lock (gate)
            {
                pass.Reconcile = ScanDue();
                running = pass;
                queued = null;
                needsScan = false;
                paths = pending;
                pending = new(StringComparer.Ordinal);
                error = null;
            }

            var failure = await ApplyPassAsync(pass, paths, ct);
            lock (gate)
            {
                if (failure is null && pass.Reconcile)
                    lastScan = Stopwatch.GetTimestamp();
                running = null;
                pass.Completion.SetResult(failure);
                if (queued is null)
                    return;
            }
        }
    }

    private async Task<string?> ApplyPassAsync(RefreshPass pass, HashSet<string> paths, CancellationToken ct)
    {
        using var trace = pass.Trace;
        trace?.Phase("queue", pass.QueuedAt);
        var scan = pass.Reconcile;
        try
        {
            trace?.Count("paths_queued", paths.Count);
            trace?.Count("reconcile_passes", scan ? 1 : 0);
            ct.ThrowIfCancellationRequested();
            var discovery = new FileDiscovery(project, config, (path, ex) => Report(path, ex));
            var files = scan ? Reconcile(discovery, trace, ct) : ProcessEvents(discovery, paths, trace, ct);
            await ApplyAsync(files, trace, ct);
            ct.ThrowIfCancellationRequested();
            var started = trace?.Stamp() ?? 0;
            store.TrimEmbeddingCache();
            trace?.Phase("cache_trim", started);
            if (pass.Train)
            {
                started = trace?.Stamp() ?? 0;
                store.TrainIfReady();
                trace?.Phase("train_check", started);
            }

            trace?.Complete();
            return null;
        }
        catch (Exception ex)
        {
            lock (gate)
            {
                needsScan |= scan;
                pending.UnionWith(paths);
            }
            trace?.Complete(ct.IsCancellationRequested ? "cancelled" : "indexing_failed");
            return Report("indexing", ex);
        }
    }

    private sealed class RefreshPass(bool train, bool detached, TelemetryTrace? trace)
    {
        public readonly TaskCompletionSource<string?> Completion = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource? Batch = detached ? new(TaskCreationOptions.RunContinuationsAsynchronously) : null;
        public readonly TelemetryTrace? Trace = trace;
        public readonly bool Train = train;
        public readonly long QueuedAt = Stopwatch.GetTimestamp();
        public bool Reconcile;

        public void Expedite() => Batch?.TrySetResult();
    }
}
