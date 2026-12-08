namespace Mvec;

internal static class Daemon
{
    private static readonly TimeSpan FlushBudget = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan RequestDrainBudget = TimeSpan.FromSeconds(10);

    public static async Task RunAsync(Project project, CancellationToken ct,
        bool background = false)
    {
        using var launch = background ? null : await DaemonControl.AcquireLaunchAsync(project, ct);
        using var owner = await AcquireOwnerAsync(project, ct, retry: !background);
        if (owner is null)
        {
            if (background)
                return;
            throw new IOException($"An mvec daemon already owns the index for {project.Root}.");
        }

        try
        {
            ClearRetirement(project);
            if (launch is not null)
            {
                await RunServiceAsync(project, background, ct, () =>
                {
                    DaemonControl.ClearHold(project);
                    launch.Dispose();
                });
                return;
            }
            await RunBackgroundAsync(project, ct);
        }
        finally { ClearRetirement(project); }
    }

    private static async ValueTask<FileStream?> AcquireOwnerAsync(Project project, CancellationToken ct, bool retry)
    {
        var owner = DaemonLock.TryAcquire(project);
        if (owner is not null || !retry)
            return owner;
        // A read-only lifecycle status probe can briefly hold the free lock.
        await Task.Delay(20, ct);
        return DaemonLock.TryAcquire(project);
    }

    private static async Task RunBackgroundAsync(Project project, CancellationToken ct)
    {
        var stderr = Console.Error;
        using var log = new StreamWriter(new FileStream(project.DaemonLog, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete))
            { AutoFlush = true };
        Console.SetError(log);
        try
        {
            Log(FormattableString.Invariant($"{DateTimeOffset.UtcNow:O} mvec daemon starting (pid {Environment.ProcessId})"));
            await RunServiceAsync(project, background: true, ct);
        }
        catch (Exception ex) { Console.Error.WriteLine(ex); throw; }
        finally { Console.SetError(stderr); }
    }

    private static async Task RunServiceAsync(Project project, bool background,
        CancellationToken ct, Action? ready = null)
    {
        using var startup = TelemetryTrace.Start("startup");
        var stage = startup?.Stamp() ?? 0;
        var configTime = File.GetLastWriteTimeUtc(project.ConfigPath);
        var config = Config.Load(project);
        var binding = HttpSearch.ReadBinding(config.Http);
        startup?.Phase("config", stage);
        using var http = new HttpClient(new SocketsHttpHandler
        {
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            AllowAutoRedirect = false
        }) { Timeout = TimeSpan.FromSeconds(90) };
        stage = startup?.Stamp() ?? 0;
        using var store = new Store(project, config);
        startup?.Phase("sqlite_open", stage);
        var embeddings = new Embeddings(http, config.Embedding);
        using var requests = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var queryEmbeddings = new QueryEmbeddings(embeddings, config.Embedding, requests.Token);
        stage = startup?.Stamp() ?? 0;
        using var indexer = new Indexer(project, config.Index, store, embeddings);
        startup?.Phase("watcher", stage);
        var idleTimeout = background && config.Daemon.IdleSeconds > 0
            ? TimeSpan.FromSeconds(config.Daemon.IdleSeconds) : Timeout.InfiniteTimeSpan;
        using var indexing = new CancellationTokenSource();
        using var reload = new CancellationTokenSource();
        using var stopping = new CancellationTokenSource();
        using var accepting = CancellationTokenSource.CreateLinkedTokenSource(ct, reload.Token, stopping.Token);
        var explicitShutdown = 0;
        var marked = 0;
        using var retirement = accepting.Token.Register(MarkRetiring);
        await using var idle = new IdleDeadline(idleTimeout, accepting);
        var drained = false;
        try
        {
            stage = startup?.Stamp() ?? 0;
            using var web = binding is null ? null : await HttpSearch.StartAsync(binding, DispatchAsync, idle, requests.Token);
            var service = Ipc.ServeAsync(project, DispatchAsync, idle, requests.Token, accepting.Token, AcknowledgeStop);
            var webDrain = web is null ? null : HttpSearch.DrainAsync(web, accepting.Token, requests.Token);
            idle.Arm();
            startup?.Phase("listener", stage);
            try
            {
                if (!service.IsFaulted)
                {
                    ready?.Invoke();
                    startup?.Complete();
                }
                startup?.Dispose();
                await service;
            }
            finally
            {
                if (!service.IsCompleted)
                {
                    await requests.CancelAsync();
                    await accepting.CancelAsync();
                    await service;
                }
                if (webDrain is not null)
                {
                    await accepting.CancelAsync();
                    await webDrain;
                }
            }
            drained = true;
        }
        finally
        {
            using var shutdown = TelemetryTrace.Start("shutdown");
            // A replacement daemon reconciles under the new provider and path exclusions.
            var flush = drained && !reload.IsCancellationRequested && explicitShutdown != 2
                && File.GetLastWriteTimeUtc(project.ConfigPath) == configTime;
            if (flush)
                indexing.CancelAfter(FlushBudget);
            else
                await indexing.CancelAsync();
            stage = shutdown?.Stamp() ?? 0;
            var failure = await indexer.StopAsync(flush, indexing.Token, shutdown);
            shutdown?.Phase("flush", stage);
            var reason = !drained ? "service_failed" : explicitShutdown == 2 ? "restart"
                : explicitShutdown == 1 ? "stop" : !flush ? "config_reload" : ct.IsCancellationRequested ? "signal" : "idle";
            var flushResult = !flush ? "skipped" : indexing.IsCancellationRequested ? "timeout" : failure is not null ? "failed" : "ok";
            if (background || failure is not null)
                Log(FormattableString.Invariant($"{DateTimeOffset.UtcNow:O} mvec daemon stopped (pid {Environment.ProcessId}; reason {reason}; index flush {flushResult})"));
            if (explicitShutdown != 0)
                shutdown?.Count(explicitShutdown == 2 ? "restart_requested" : "stop_requested", 1);
            shutdown?.Complete(flushResult == "timeout" ? "flush_timeout" : flushResult == "failed" ? "indexing_failed" : reason);
        }

        void AcknowledgeStop(bool restart)
        {
            if (Interlocked.CompareExchange(ref explicitShutdown, restart ? 2 : 1, 0) != 0)
                return;
            MarkRetiring();
            requests.CancelAfter(RequestDrainBudget);
            stopping.Cancel();
        }

        void MarkRetiring()
        {
            if (Interlocked.Exchange(ref marked, 1) != 0)
                return;
            try { DaemonControl.MarkStopping(project); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                Log($"mvec: could not record daemon stopping state: {ex.Message}");
            }
        }

        async Task<Reply> DispatchAsync(Request request, TelemetryTrace? trace, CancellationToken token)
        {
            try
            {
                if (request.Method is DaemonControl.Info or DaemonControl.Stop or DaemonControl.Restart)
                {
                    var state = request.Method == DaemonControl.Info && !accepting.IsCancellationRequested ? "running" : "stopping";
                    return Reply.From(new DaemonLifecycle(state, Environment.ProcessId, background, !DaemonControl.IsHeld(project)),
                        Wire.Default.DaemonLifecycle);
                }
                if (stopping.IsCancellationRequested)
                    return Reply.Fail(DaemonControl.Stopping, "The project daemon is stopping.");
                if (background && (reload.IsCancellationRequested || File.GetLastWriteTimeUtc(project.ConfigPath) != configTime))
                {
                    await reload.CancelAsync();
                    return Reply.Fail(Ipc.Reloading, "The project configuration changed before this request ran.");
                }
                return request.Method switch
                {
                    "status" => Reply.From(indexer.Status(), Wire.Default.DaemonStatus),
                    Request.Index => await IndexAsync(request, trace, token),
                    "search" or Request.ScopedSearch => await SearchAsync(request, trace, token),
                    _ => Reply.Fail("unknown_method", $"Unknown method: {request.Method}")
                };
            }
            catch (ArgumentException ex) { return Reply.Fail("invalid_request", ex.Message); }
            catch (FileNotFoundException ex) { return Reply.Fail("not_found", ex.Message); }
            catch (HttpRequestException ex) { return Reply.Fail("embedding_failed", ex.Message); }
            catch (OperationCanceledException) when (!token.IsCancellationRequested)
            {
                return Reply.Fail("timeout", $"{request.Method} provider timed out.");
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                Console.Error.WriteLine($"mvec: {request.Method}: {ex}");
                return Reply.Fail("operation_failed", ex.Message);
            }
        }

        async Task<Reply> IndexAsync(Request request, TelemetryTrace? trace, CancellationToken token)
        {
            if (request.Query is not null || request.TopK is not null || request.Mode is not null
                || request.LocationsOnly is not null || request.Consistency is not null || request.Paths is not null)
                return Reply.Fail("invalid_request", "index takes no search parameters.");

            var started = trace?.Stamp() ?? 0;
            string? failure;
            try { failure = await indexer.ReconcileAsync(indexing.Token, trace).WaitAsync(token); }
            finally { trace?.Phase("refresh_wait", started); }
            return failure is null
                ? Reply.From(indexer.Status(), Wire.Default.DaemonStatus)
                : Reply.Fail("indexing_failed", failure);
        }

        async Task<Reply> SearchAsync(Request request, TelemetryTrace? trace, CancellationToken token)
        {
            if (request.Method != Request.SearchMethod(request.Paths))
                return Reply.Fail("invalid_request", request.Method == Request.ScopedSearch
                    ? "search_scoped requires at least one path pattern."
                    : "Use search_scoped with path patterns.");
            var k = request.TopK ?? config.Search.TopK;
            var consistency = request.Consistency ?? config.Search.Consistency;
            if (k is < 1 or > 100 || (request.Mode is not null && !SearchPolicies.IsAlgorithm(request.Mode))
                || !SearchPolicies.IsStorage(consistency)
                || string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > 16000)
                return Reply.Fail("invalid_request", "search requires a query of 1–16000 characters, top_k of 1–100, mode exact, ann, hnsw or auto, and consistency fresh, snapshot or auto.");
            var scope = PathScope.Compile(request.Paths);
            if (scope?.IsUnrestricted == true)
                scope = null;
            var started = trace?.Stamp() ?? 0;
            var refresh = indexer.RefreshAsync(indexing.Token, consistency, trace, token);
            var concurrentQuery = config.Search.OverlapQuery && !refresh.IsCompleted
                ? QueryAsync(request.Query, trace, token).AsTask()
                : null;
            var indexed = false;
            try
            {
                if (await refresh.WaitAsync(token) is { } failure)
                    return Reply.Fail("indexing_failed", failure);
                indexed = true;
            }
            finally
            {
                trace?.Phase("refresh_wait", started);
                if (!indexed && concurrentQuery is not null)
                    _ = ObserveAsync(concurrentQuery);
            }
            var query = concurrentQuery is not null ? await concurrentQuery : await QueryAsync(request.Query, trace, token);
            if (trace is not null)
            {
                trace.QueryOrigin = query.Origin switch
                {
                    QueryEmbeddingOrigin.Provider => "provider",
                    QueryEmbeddingOrigin.Shared => "shared",
                    _ => "cache"
                };
            }
            started = trace?.Stamp() ?? 0;
            var automaticStorage = consistency == "auto" || config.Search.Consistency == "auto";
            SearchReply result;
            try
            {
                result = await store.SearchAsync(query.Vector, k, request.Mode, includeText: request.LocationsOnly != true,
                    cacheable: config.Embedding.QueryCacheEntries > 0, trace: trace, ct: token,
                    automaticStorage: automaticStorage, scope: scope);
            }
            finally { trace?.Phase("sqlite_search", started); }
            if (trace is not null)
                trace.SearchAlgorithm = result.Mode;
            trace?.Count("hits", result.Hits.Length);
            return Reply.From(result, Wire.Default.SearchReply);
        }

        async ValueTask<QueryEmbedding> QueryAsync(string text, TelemetryTrace? trace, CancellationToken token)
        {
            var started = trace?.Stamp() ?? 0;
            try { return await queryEmbeddings.GetAsync(text, token, trace); }
            finally { trace?.Phase("query_embedding", started); }
        }
    }

    private static async Task ObserveAsync(Task query)
    {
        try { await query; }
        catch (Exception) { }
    }

    private static void ClearRetirement(Project project)
    {
        try { DaemonControl.ClearStopping(project); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Log($"mvec: could not clear daemon stopping state: {ex.Message}");
        }
    }

    private static void Log(string message)
    {
        try { Console.Error.WriteLine(message); }
        catch (IOException) { }
    }
}
