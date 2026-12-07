namespace Mvec;

internal static class Daemon
{
    private static readonly TimeSpan FlushBudget = TimeSpan.FromSeconds(10);

    public static async Task RunAsync(Project project, CancellationToken ct, ChatGptEndpoints? chatGptEndpoints = null,
        bool background = false)
    {
        using var owner = DaemonLock.TryAcquire(project);
        if (owner is null)
        {
            if (background)
                return;
            throw new IOException($"An mvec daemon already owns the index for {project.Root}.");
        }

        if (!background)
        {
            await RunServiceAsync(project, chatGptEndpoints, background, ct);
            return;
        }
        var stderr = Console.Error;
        using var log = new StreamWriter(new FileStream(project.DaemonLog, FileMode.Create, FileAccess.Write, FileShare.Read))
            { AutoFlush = true };
        Console.SetError(log);
        try { await RunServiceAsync(project, chatGptEndpoints, background, ct); }
        catch (Exception ex) { Console.Error.WriteLine(ex); throw; }
        finally { Console.SetError(stderr); }
    }

    private static async Task RunServiceAsync(Project project, ChatGptEndpoints? chatGptEndpoints, bool background,
        CancellationToken ct)
    {
        using var startup = TelemetryTrace.Start("startup");
        var stage = startup?.Stamp() ?? 0;
        var configTime = File.GetLastWriteTimeUtc(project.ConfigPath);
        var config = Config.Load(project);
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
        var queryEmbeddings = new QueryEmbeddings(embeddings, config.Embedding);
        var endpoints = chatGptEndpoints ?? ChatGptEndpoints.Official;
        using var summaries = new Summaries(project, config, store,
            new ChatGptSummary(http, new ChatGptOAuth(project, http, endpoints), endpoints));
        stage = startup?.Stamp() ?? 0;
        using var indexer = new Indexer(project, config.Index, store, embeddings);
        startup?.Phase("watcher", stage);
        var idle = background ? TimeSpan.FromSeconds(config.Daemon.IdleSeconds) : Timeout.InfiniteTimeSpan;
        using var indexing = new CancellationTokenSource();
        using var reload = new CancellationTokenSource();
        var drained = false;
        try
        {
            stage = startup?.Stamp() ?? 0;
            var service = Ipc.ServeAsync(project, DispatchAsync, idle, ct, reload.Token);
            startup?.Phase("listener", stage);
            if (!service.IsFaulted)
                startup?.Complete();
            startup?.Dispose();
            await service;
            drained = true;
        }
        finally
        {
            using var shutdown = TelemetryTrace.Start("shutdown");
            // A replacement daemon reconciles under the new provider and path exclusions.
            var flush = drained && !reload.IsCancellationRequested
                && File.GetLastWriteTimeUtc(project.ConfigPath) == configTime;
            if (flush)
                indexing.CancelAfter(FlushBudget);
            else
                await indexing.CancelAsync();
            stage = shutdown?.Stamp() ?? 0;
            var failure = await indexer.StopAsync(flush, indexing.Token, shutdown);
            shutdown?.Phase("flush", stage);
            shutdown?.Complete(!drained ? "service_failed" : !flush ? "config_reload" : indexing.IsCancellationRequested
                ? "flush_timeout" : failure is not null ? "indexing_failed" : ct.IsCancellationRequested ? "signal" : "idle");
        }

        async Task<Reply> DispatchAsync(Request request, TelemetryTrace? trace, CancellationToken token)
        {
            try
            {
                if (background && (reload.IsCancellationRequested || File.GetLastWriteTimeUtc(project.ConfigPath) != configTime))
                {
                    await reload.CancelAsync();
                    return Reply.Fail(Ipc.Reloading, "The project configuration changed before this request ran.");
                }
                return request.Method switch
                {
                    "status" => Reply.From(indexer.Status(), Wire.Default.DaemonStatus),
                    "search" => await SearchAsync(request, trace, token),
                    "summary" when !string.IsNullOrWhiteSpace(request.Path) => await SummaryAsync(request, trace, token),
                    "summary" => Reply.Fail("invalid_request", "summary requires a path."),
                    _ => Reply.Fail("unknown_method", $"Unknown method: {request.Method}")
                };
            }
            catch (ArgumentException ex) { return Reply.Fail("invalid_request", ex.Message); }
            catch (FileNotFoundException ex) { return Reply.Fail("not_found", ex.Message); }
            catch (ChatGptException ex) { return Reply.Fail(ex.Code, ex.Message); }
            catch (HttpRequestException ex) when (request.Method == "summary") { return Reply.Fail("chatgpt_request_failed", ex.Message); }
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

        async Task<Reply> SummaryAsync(Request request, TelemetryTrace? trace, CancellationToken token)
        {
            var started = trace?.Stamp() ?? 0;
            try
            {
                var result = await summaries.GetAsync(request.Path!, request.CacheOnly, token, trace);
                if (trace is not null)
                    trace.SummaryCache = result.Cache;
                return Reply.From(result, Wire.Default.SummaryReply);
            }
            finally { trace?.Phase("summary", started); }
        }

        async Task<Reply> SearchAsync(Request request, TelemetryTrace? trace, CancellationToken token)
        {
            var k = request.TopK ?? 10;
            var consistency = request.Consistency ?? config.Search.Consistency;
            if (k is < 1 or > 100 || request.Mode is not (null or "exact" or "ann")
                || consistency is not ("fresh" or "snapshot")
                || string.IsNullOrWhiteSpace(request.Query) || request.Query.Length > 16000)
                return Reply.Fail("invalid_request", "search requires a query of 1–16000 characters, top_k of 1–100, mode exact or ann, and consistency fresh or snapshot.");
            var started = trace?.Stamp() ?? 0;
            var refresh = indexer.RefreshAsync(indexing.Token, consistency == "snapshot", trace);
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
            SearchReply result;
            try
            {
                result = await store.SearchAsync(query.Vector, k, request.Mode, includeText: request.LocationsOnly != true,
                    cacheable: config.Embedding.QueryCacheEntries > 0, trace: trace, ct: token);
            }
            finally { trace?.Phase("sqlite_search", started); }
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
}
