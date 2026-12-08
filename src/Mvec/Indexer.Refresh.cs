using System.Diagnostics;

namespace Mvec;

internal sealed partial class Indexer
{
    private static readonly Task<string?> Clean = Task.FromResult<string?>(null);
    private static readonly TimeSpan SnapshotBatchWindow = TimeSpan.FromMilliseconds(12);
    private enum RefreshTrigger { Search, Index, Shutdown }

    private RefreshPass? running;
    private RefreshPass? queued;
    private Task? worker;
    private bool stopping;
    private readonly AdaptiveFreshness adaptiveFreshness = new();

    public Task<string?> RefreshAsync(CancellationToken ct, bool snapshot, TelemetryTrace? request) =>
        RefreshAsync(ct, snapshot ? "snapshot" : "fresh", request);

    public Task<string?> RefreshAsync(CancellationToken ct, string consistency, TelemetryTrace? request,
        CancellationToken caller = default)
    {
        lock (gate)
        {
            var budget = consistency == "auto" ? ChooseStorageWait(request) : null;
            var detached = budget == TimeSpan.Zero || (consistency == "snapshot" && lastScan.HasValue);
            var target = RequestPass(RefreshTrigger.Search, detached, ct, request);
            if (request is not null)
            {
                request.RefreshId = target?.Trace?.RefreshId;
                request.StoragePolicy = "fresh";
                if (detached)
                    ReportSnapshot(request, automatic: budget is not null);
            }

            if (detached || target is null)
                return Clean;
            var completion = target.Completion.Task;
            return budget is { } wait ? TryFreshAsync(completion, wait, request, caller) : completion;
        }
    }

    public Task<string?> ReconcileAsync(CancellationToken ct, TelemetryTrace? request)
    {
        lock (gate)
        {
            // A queued pass can take this scan; a running pass may already have read the edited file.
            MarkScanDue();
            var target = RequestPass(RefreshTrigger.Index, detached: false, ct, request)!;
            if (request is not null)
                request.RefreshId = target.Trace?.RefreshId;
            return target.Completion.Task;
        }
    }

    private TimeSpan? ChooseStorageWait(TelemetryTrace? request)
    {
        var now = Stopwatch.GetTimestamp();
        return adaptiveFreshness.WaitBudget(now, lastScan.HasValue, ActiveRefresh(), QueuedRefresh(now), request);
    }

    private AdaptiveFreshness.Work ActiveRefresh() => running is { } pass
        ? new(pass.WorkSince, pass.Reconcile, pass.Paths.Count, pass.Started) : default;

    private AdaptiveFreshness.Work QueuedRefresh(long now)
    {
        var scanDue = ScanDue();
        var since = pendingSince != 0 ? pendingSince : queued?.QueuedAt ?? (scanDue ? now : 0);
        return new(since, scanDue, pending.Count);
    }

    private async Task<string?> TryFreshAsync(Task<string?> completion, TimeSpan budget, TelemetryTrace? request,
        CancellationToken caller)
    {
        var started = request?.Stamp() ?? 0;
        try { return await completion.WaitAsync(budget, caller); }
        catch (TimeoutException)
        {
            if (completion.IsCompleted)
                return await completion;
            if (request is not null)
            {
                request.Count("storage_fresh_deadline_expired", 1);
                lock (gate) ReportSnapshot(request, automatic: true);
            }
            return null;
        }
        finally { request?.Phase("storage_fresh_attempt", started); }
    }

    private void ReportSnapshot(TelemetryTrace request, bool automatic)
    {
        request.StoragePolicy = "snapshot";
        request.Count("search_snapshot", 1);
        if (!automatic)
            return;
        var now = Stopwatch.GetTimestamp();
        var since = OldestWork(ActiveRefresh().Since, QueuedRefresh(now).Since);
        if (since != 0)
            request.Count("storage_pending_age_at_snapshot_us", Stopwatch.GetElapsedTime(since, now).Ticks / 10);
    }

    private static long OldestWork(long left, long right) =>
        left == 0 ? right : right == 0 ? left : Math.Min(left, right);

    public async Task<string?> StopAsync(bool flush, CancellationToken ct, TelemetryTrace? trace = null)
    {
        watcher.EnableRaisingEvents = false;
        Task? drain;
        RefreshPass? target;
        lock (gate)
        {
            stopping = true;
            target = flush ? RequestPass(RefreshTrigger.Shutdown, detached: false, ct, trace) : queued ?? running;
            queued?.Expedite();
            drain = worker;
            if (trace is not null)
                trace.RefreshId = target?.Trace?.RefreshId;
        }
        // A writer that already started an atomic layout rewrite still owns the store.
        if (drain is not null)
            await drain;
        return target is null ? null : await target.Completion.Task;
    }

    // Requests and shutdown arm the worker. Watcher events merely accumulate
    // in the set that the next admitted pass will take.
    private RefreshPass? RequestPass(RefreshTrigger trigger, bool detached, CancellationToken ct, TelemetryTrace? request)
    {
        var train = trigger != RefreshTrigger.Shutdown;
        if (queued is null && (HasPendingDocuments() || (!train && running is not null)))
        {
            var method = trigger switch
            {
                RefreshTrigger.Index => Request.Index,
                RefreshTrigger.Shutdown => "shutdown",
                _ => "search"
            };
            var trace = TelemetryTrace.Start("refresh", method, request?.Client, request?.RequestId);
            queued = new RefreshPass(train, detached, trace);
        }
        if (!detached)
            queued?.Expedite();
        if (worker is null && (queued is not null || (!stopping && store.HasAlgorithmMaintenance)))
            worker = Task.Run(() => RunPassesAsync(ct), CancellationToken.None);
        return queued ?? running;
    }

    private bool HasPendingDocuments() => pending.Count != 0 || ScanDue();

    private bool ScanDue() => needsScan ||
        (running?.Reconcile != true && lastScan is { } time && Stopwatch.GetElapsedTime(time) >= reconcileInterval);

    private async Task RunPassesAsync(CancellationToken ct)
    {
        while (true)
        {
            RefreshPass? pass;
            lock (gate)
            {
                pass = queued;
                if (pass is null && (stopping || ct.IsCancellationRequested || !store.HasAlgorithmMaintenance || HasPendingDocuments()))
                {
                    worker = null;
                    return;
                }
            }

            // Only admit the physical job when observed document work has drained.
            // It uses the same writer, but carries no freshness barrier or edit age.
            if (pass is null)
            {
                store.PublishPreparedIvf();
                continue;
            }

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
            if (scan || pass.Paths.Count != 0)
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
        public Dictionary<string, long> Paths = null!;

        public void Expedite() => Batch?.TrySetResult();
    }
}
