using System.Diagnostics;

namespace Mvec;

internal sealed partial class Indexer
{
    private static readonly Task<string?> Clean = Task.FromResult<string?>(null);
    private static readonly TimeSpan SnapshotBatchWindow = TimeSpan.FromMilliseconds(12);
    private RefreshPass? running;
    private RefreshPass? queued;
    private readonly AdaptiveFreshness adaptiveFreshness = new();

    public Task<string?> RefreshAsync(CancellationToken ct, bool snapshot, TelemetryTrace? request) =>
        RefreshAsync(ct, snapshot ? "snapshot" : "fresh", request);

    public Task<string?> RefreshAsync(CancellationToken ct, string consistency, TelemetryTrace? request)
    {
        lock (gate)
        {
            var detached = consistency switch
            {
                "snapshot" => lastScan.HasValue,
                "auto" => ChooseStorageSnapshot(request),
                _ => false,
            };
            // A physical rewrite of committed vectors does not change file visibility.
            var maintenanceOnly = lastScan.HasValue
                && (running is { MaintenanceOnly: true } || queued is { MaintenanceOnly: true } || store.HasAlgorithmMaintenance)
                && (running?.MaintenanceOnly ?? true)
                && (queued?.MaintenanceOnly ?? true)
                && pending.Count == 0 && !ScanDue();
            var target = RequestPass(train: true, detached && !maintenanceOnly, ct, request);
            if (request is not null)
            {
                request.RefreshId = target?.Trace?.RefreshId;
                request.StoragePolicy = detached ? "snapshot" : "fresh";
                if (detached)
                    request.Count("search_snapshot", 1);
            }
            return detached || maintenanceOnly ? Clean : target?.Completion.Task ?? Clean;
        }
    }

    private bool ChooseStorageSnapshot(TelemetryTrace? request)
    {
        var now = Stopwatch.GetTimestamp();
        var oldest = OldestWork(pendingSince, running?.WorkSince ?? queued?.QueuedAt ?? 0);
        var scanDue = ScanDue();
        if (oldest == 0 && scanDue)
            oldest = now;
        return adaptiveFreshness.SelectSnapshot(now, lastScan.HasValue, oldest, pending.Count,
            scanDue || running?.Reconcile == true, running?.Started ?? 0, queued is not null || pending.Count != 0, request);
    }

    private static long OldestWork(long left, long right) =>
        left == 0 ? right : right == 0 ? left : Math.Min(left, right);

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
        if (queued is null)
        {
            var dataWork = ScanDue() || pending.Count != 0;
            if (dataWork || (train ? store.HasAlgorithmMaintenance && running?.MaintenanceOnly != true : running is not null))
            {
                var trace = TelemetryTrace.Start("refresh", train ? "search" : "shutdown", request?.Client, request?.RequestId);
                queued = new RefreshPass(train, detached, trace) { MaintenanceOnly = !dataWork };
                if (running is null)
                    _ = Task.Run(() => RunPassesAsync(ct), CancellationToken.None);
            }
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

            lock (gate)
            {
                pass.Started = Stopwatch.GetTimestamp();
                pass.WorkSince = pendingSince == 0 ? pass.QueuedAt : pendingSince;
                pass.Reconcile = ScanDue();
                running = pass;
                queued = null;
                needsScan = false;
                pass.Paths = pending;
                pending = new(StringComparer.Ordinal);
                pendingSince = 0;
                pass.MaintenanceOnly = !pass.Reconcile && pass.Paths.Count == 0;
                error = null;
            }

            var failure = await ApplyPassAsync(pass, ct);
            lock (gate)
            {
                var now = Stopwatch.GetTimestamp();
                adaptiveFreshness.Observe(pass.Reconcile, pass.Paths.Count, pass.Started, now);
                if (failure is null && pass.Reconcile)
                    lastScan = now;
                running = null;
                pass.Completion.SetResult(failure);
                if (queued is null)
                    return;
            }
        }
    }

    private async Task<string?> ApplyPassAsync(RefreshPass pass, CancellationToken ct)
    {
        using var trace = pass.Trace;
        trace?.Phase("queue", pass.QueuedAt);
        var scan = pass.Reconcile;
        try
        {
            trace?.Count("paths_queued", pass.Paths.Count);
            trace?.Count("reconcile_passes", scan ? 1 : 0);
            ct.ThrowIfCancellationRequested();
            if (!pass.MaintenanceOnly)
            {
                var discovery = new FileDiscovery(project, config, (path, ex) => Report(path, ex));
                var files = scan ? Reconcile(discovery, trace, ct) : ProcessEvents(discovery, pass.Paths.Keys, trace, ct);
                await ApplyAsync(files, trace, ct);
                ct.ThrowIfCancellationRequested();
                var trimming = trace?.Stamp() ?? 0;
                store.TrimEmbeddingCache();
                trace?.Phase("cache_trim", trimming);
            }
            if (pass.Train)
            {
                var started = trace?.Stamp() ?? 0;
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
                foreach (var (path, observed) in pass.Paths)
                    TrackPath(path, observed);
                if (scan)
                    pendingSince = OldestWork(pendingSince, pass.WorkSince);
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
        public long Started;
        public long WorkSince;
        public bool Reconcile;
        public bool MaintenanceOnly;
        public Dictionary<string, long> Paths = null!;

        public void Expedite() => Batch?.TrySetResult();
    }
}
