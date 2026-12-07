using Mvec;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting.Server;
using Microsoft.AspNetCore.Hosting.Server.Features;

if (args.Length != 2)
    throw new ArgumentException("Usage: Mvec.Journey <published mvec> <scratch-directory>");
await new Journey(Path.GetFullPath(args[0]), Path.GetFullPath(args[1])).RunAsync();

internal sealed class Journey(string executable, string scratch)
{
    private readonly ConcurrentDictionary<string, int> indexed = new();
    private readonly ConcurrentDictionary<string, int> queried = new();
    private readonly ConcurrentDictionary<string, Gate> gates = new();
    private readonly ConcurrentDictionary<string, byte> failNextDocument = new();
    private readonly ConcurrentDictionary<string, byte> failNextQuery = new();
    private string? traceProject;
    private string? traceDirectory;
    private int routerCalls;
    private int voyageCalls;
    private int largestBatch;
    private string endpoint = "";
    private const string Initial = "Native lowering emits machine code directly from the compiler intermediate representation.";
    private const string V2 = "V2GATE transient native lowering emits relocatable machine code from the intermediate representation.";
    private const string V3 = "V3GATE final native lowering translates compiler IR into register-allocated machine code.";
    private const string Offline = "OFFLINE Native lowering for the offline compiler target.";
    private const string Summary = "The module converts high-level compiler intermediate representation to optimized native code.";

    public async Task RunAsync()
    {
        Directory.CreateDirectory(scratch);
        var working = Path.Join(scratch, Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(working);
        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var api = builder.Build();
        api.MapPost("/embeddings", EmbedAsync);
        using var chat = new OAuthFixture();
        chat.Map(api);
        await api.StartAsync();
        var address = api.Services.GetRequiredService<IServer>().Features.Get<IServerAddressesFeature>()!.Addresses.Single();
        endpoint = address + "/embeddings";
        chat.ListenAt(address);
        try
        {
            await ActivationAsync(Path.Join(working, "auto"));
            await DeferredAsync(Path.Join(working, "defer"));
            await PartialDocumentWaveAsync(Path.Join(working, "wave"));
            await ExactAsync(Path.Join(working, "exact"));
            await ApproximateAsync(Path.Join(working, "ann"));
            await QueryCacheAsync(Path.Join(working, "cache"));
            await DenseSnapshotsAsync(Path.Join(working, "dense"));
            await MixedAgentsAsync(Path.Join(working, "mixed"));
            await SnapshotRetirementAsync(Path.Join(working, "retire"));
            await LocalUpdateAsync(Path.Join(working, "local"));
            await DeltaActivationAsync(Path.Join(working, "delta"));
            await BulkActivationAsync(Path.Join(working, "bulk"));
            await RetiredCacheAsync(Path.Join(working, "history"));
            await TraceAsync(Path.Join(working, "trace"));
            await SummaryAsync(Path.Join(working, "oauth"), chat);
            Check(routerCalls > 0 && voyageCalls > 0 && largestBatch > 1, "both provider adapters and batching exercised");
            Console.WriteLine("mvec journey passed: auto-start, deferred refresh, shutdown flush, exact and ANN, mixed fresh/snapshot agents, local updates, query deduplication, bounded history, correlated telemetry, restart, isolation, summaries and MCP");
        }
        finally { Directory.Delete(working, recursive: true); }
    }

    private async Task ActivationAsync(string root)
    {
        const string coldText = "AUTOCOLD The compiler generates native instructions.";
        const string idleText = "IDLEFLUSH A saved document with no subsequent search.";
        const string offlineText = "A document added while the daemon was stopped.";
        await InitAsync(root, "openrouter", "exact");
        var project = new Project(root);
        File.AppendAllText(project.ConfigPath, "\n\n[daemon]\nidle_seconds = 2\n");
        Write(root, "lowering.md", coldText);
        var nested = Path.Join(root, "src");
        Directory.CreateDirectory(nested);
        await using (var firstBatch = Hold("AUTOCOLD"))
        {
            var searches = Enumerable.Range(0, 4).Select(_ => SearchAsync(nested, coldText, 1)).ToArray();
            try { await firstBatch.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10)); }
            catch (TimeoutException)
            {
                var status = await RunAsync(root, "status");
                Console.Error.WriteLine($"cold status exited {status.Exit}: {status.Out}{status.Err}");
                if (File.Exists(project.DaemonLog))
                {
                    using var log = new StreamReader(new FileStream(project.DaemonLog, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                    Console.Error.WriteLine(await log.ReadToEndAsync());
                }
                throw;
            }
            // The first request remains active beyond the idle timeout.
            await Task.Delay(TimeSpan.FromSeconds(3));
            Check(searches.All(search => !search.IsCompleted) && indexed[coldText] == 1,
                "concurrent searches wait on one cold embedding batch");
            Check(Busy(await CallAsync(root, true, "status")), "status stays responsive during search indexing");
            using (var owner = DaemonLock.TryAcquire(project))
                Check(owner is null, "an in-flight search keeps the daemon alive");
            firstBatch.Release();
            var results = await Task.WhenAll(searches);
            Check(results.All(result => ChunkAt(result, "lowering.md") == coldText) && indexed[coldText] == 1,
                "a shared cold refresh is searchable from a subdirectory");
        }

        await using (var finalBatch = Hold("IDLEFLUSH"))
        {
            Write(root, "idle.md", idleText);
            var pending = await WaitAsync(root, "idle edit queued", HasPending);
            Check(!Busy(pending) && Count(pending, "files") == 1 && !finalBatch.Arrived.Task.IsCompleted,
                "a watched change queues without starting a document embedding");
            await finalBatch.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            using (var owner = DaemonLock.TryAcquire(project))
                Check(owner is null, "idle flush retains index ownership");
            finalBatch.Release();
            await WaitForIdleExitAsync(project);
        }
        Write(root, "offline.md", offlineText);
        var retired = await CallAsync(root, true, "status");
        Check(Count(retired, "files") == 2 && !Complete(retired)
            && indexed[idleText] == 1 && !indexed.ContainsKey(offlineText),
            "idle retirement persisted its pending file and status leaves offline edits untouched");
        await TestMcpAsync(root);
        await WaitPathsAsync(root, "MCP activation reconciles offline changes", "idle.md", "lowering.md", "offline.md");

        var config = File.ReadAllText(project.ConfigPath);
        File.WriteAllText(project.ConfigPath, config.Replace("enabled = true", "enabled = false", StringComparison.Ordinal));
        var disabled = await RunAsync(root, "summary", "lowering.md");
        Check(disabled.Exit == 1 && Text(Parse(disabled.Out).GetProperty("error"), "message")
            .StartsWith("Enable [summary]", StringComparison.Ordinal), "the next command picks up configuration changes");
        await WaitForIdleExitAsync(project);
        Check(indexed[coldText] == 1, "reopening the index does not re-embed unchanged documents");

        File.AppendAllText(project.ConfigPath, "\ninvalid = [\n");
        var failure = await RunAsync(root, "status");
        Check(failure.Exit != 0 && failure.Err.Length != 0
            && !failure.Err.Contains("Timed out", StringComparison.Ordinal), "startup configuration errors reach the client");
    }

    private static async Task WaitForIdleExitAsync(Project project)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            using (var owner = DaemonLock.TryAcquire(project))
                if (owner is not null)
                    return;
            await Task.Delay(100);
        } while (elapsed.Elapsed < TimeSpan.FromSeconds(10));
        throw new TimeoutException("The background daemon did not release the index lock when idle.");
    }

    private async Task DeferredAsync(string project)
    {
        const string baseline = "Burst baseline";
        const string interim = "Burst intermediate edit";
        const string final = "Burst final saved content";
        const string retry = "Retry this document after a provider failure";
        await InitAsync(project, "openrouter", "exact", reconcileSeconds: 1);
        Write(project, "burst.md", baseline);
        await using var daemon = await StartDaemonAsync(project);
        Check(ChunkAt(await SearchAsync(project, baseline, 1), "burst.md") == baseline, "baseline is searchable");

        Write(project, "burst.md", interim);
        await WaitAsync(project, "intermediate edit queued", HasPending);
        Write(project, "burst.md", final);
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        var summary = await CallAsync(project, true, "summary", "burst.md", "--cache-only");
        var pending = await CallAsync(project, true, "status");
        Check(Text(summary, "cache") == "miss" && !Busy(pending) && HasPending(pending)
            && !indexed.ContainsKey(interim) && !indexed.ContainsKey(final),
            "watcher notifications, elapsed reconciliation interval, status and summary do not embed edits");
        Check(ChunkAt(await SearchAsync(project, final, 1), "burst.md") == final
            && indexed[final] == 1 && !indexed.ContainsKey(interim), "search embeds only the final saved version of a burst");
        var reads = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => SearchAsync(project, final, 1)));
        Check(reads.All(result => ChunkAt(result, "burst.md") == final) && indexed[final] == 1,
            "a burst of searches with unchanged files does not send document embeddings");

        Write(project, "retry.md", retry);
        await WaitAsync(project, "retry edit queued", HasPending);
        Check(failNextDocument.TryAdd(retry, 0), "inject a one-shot provider failure");
        var failed = await RunAsync(project, "search", retry);
        Check(failed.Exit == 1 && Text(Parse(failed.Out).GetProperty("error"), "code") == "indexing_failed",
            "the triggering search reports a failed index update");
        await Task.Delay(TimeSpan.FromMilliseconds(1200));
        var afterFailure = await CallAsync(project, true, "status");
        Check(!Busy(afterFailure) && Count(afterFailure, "files") == 1 && indexed[retry] == 1,
            "failed work leaves prior commits intact and is not retried until requested");
        Check(ChunkAt(await SearchAsync(project, retry, 2), "retry.md") == retry && indexed[retry] == 2,
            "the next search retries and publishes failed work");
    }

    private async Task PartialDocumentWaveAsync(string project)
    {
        await InitAsync(project, "openrouter", "exact");
        var documents = Enumerable.Range(0, 16).Select(i => $"Wave document {i:00}").ToArray();
        for (var i = 0; i < documents.Length; i++)
            Write(project, $"wave-{i:00}.md", documents[i]);
        await using var daemon = await StartDaemonAsync(project);
        Check(failNextDocument.TryAdd(documents[0], 0), "inject one failed document request in a parallel wave");
        var failed = await RunAsync(project, "search", "find wave documents");
        Check(failed.Exit == 1 && Text(Parse(failed.Out).GetProperty("error"), "code") == "indexing_failed",
            "a failed response prevents publishing the wave");
        Check(Count(await CallAsync(project, true, "status"), "files") == 0
            && documents.All(text => indexed[text] == 1),
            "other HTTP batches complete but no file is published");
        var result = await SearchAsync(project, "find wave documents", documents.Length);
        Check(result.GetProperty("hits").GetArrayLength() == documents.Length
            && documents.Count(text => indexed[text] == 2) == 8,
            "retry uses persisted successful responses and fetches only the failed batch");
    }

    private async Task ExactAsync(string project)
    {
        await InitAsync(project, "openrouter", "exact");
        Directory.CreateDirectory(Path.Join(project, "src"));
        Write(project, "src/lower.md", Initial);
        Write(project, "src/duplicate.md", Initial);
        Write(project, "docs.txt", new string('x', 127) + "\n" + Summary);
        Write(project, "secrets.env", "Not part of the semantic index");
        File.WriteAllBytes(Path.Join(project, "binary.dat"), [0, 1, 2]);
        await using (var daemon = await StartDaemonAsync(project))
        {
            var before = await CallAsync(project, true, "status");
            Check(Count(before, "files") == 0 && !Complete(before) && !Busy(before) && !indexed.ContainsKey(Initial),
                "foreground serve and status leave the initial scan queued");
            var initial = await SearchAsync(project, Initial, 2);
            var stable = await CallAsync(project, true, "status");
            Check(Complete(stable) && Count(stable, "files") == 3 && Count(stable, "chunks") == 4
                && Count(stable, "vectors") == 3 && indexed[Initial] == 1, "search commits the initial scan and reuses duplicate content");
            Check(Hits(initial).Length == 2 && Hits(initial).All(h => Text(h, "chunk") == Initial), "top-k keeps duplicate files");
            var located = Hits(await SearchAsync(project, Summary, 3)).Single(h => Text(h, "path") == "docs.txt");
            Check(Text(located, "chunk") == Summary && Count(located, "start_line") == 2
                && Count(located, "start_offset") == 128, "result offsets and lines refer to original content");
            await OutputAsync(project);

            await CallAsync(project, false, "serve");
            await using (var a = Hold("V2GATE"))
            {
                Write(project, "src/lower.md", V2);
                await WaitAsync(project, "in-flight test edit queued", HasPending);
                var updating = SearchAsync(project, V2, 3);
                await a.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(25));
                Write(project, "src/lower.md", V3);
                a.Release();
                Check(ChunkAt(await updating, "src/lower.md") == Initial && !indexed.ContainsKey(V3),
                    "superseded input never commits and newer work waits for another trigger");
                Check(ChunkAt(await SearchAsync(project, V3, 3), "src/lower.md") == V3 && indexed[V3] == 1,
                    "the next search applies the edit made during the prior refresh");
            }

            File.Move(Path.Join(project, "src/duplicate.md"), Path.Join(project, "renamed.md"));
            Directory.Move(Path.Join(project, "src"), Path.Join(project, "moved"));
            await WaitPathsAsync(project, "rename and directory move", "renamed.md", "moved/lower.md", "docs.txt");
            Check(indexed[Initial] == 1 && indexed[V3] == 1, "moves do not re-embed");
            File.Delete(Path.Join(project, "renamed.md"));
            await WaitAsync(project, "deleted path queued", HasPending);
            Check(Count(await CallAsync(project, true, "search", "something", "--top-k", "100"), "hits") == 2,
                "top-k returns available distinct files when the index is smaller");
            var afterDelete = await CallAsync(project, true, "status");
            Check(Count(afterDelete, "files") == 2 && Count(afterDelete, "vectors") == 3,
                "search removes paths deleted since the last refresh");

            var miss = await CallAsync(project, true, "summary", "docs.txt", "--cache-only");
            Check(Text(miss, "cache") == "miss", "cache-only summary works without a ChatGPT login");
            var denial = await RunAsync(project, "summary", "docs.txt");
            Check(denial.Exit == 1 && Text(Parse(denial.Out).GetProperty("error"), "code") == "chatgpt_sign_in_required",
                "the published daemon reports a missing OAuth session without spawning a program");
            await TestMcpAsync(project);
            await TestMcpAsync(project, compact: true);
        }

        File.Delete(Path.Join(project, "docs.txt"));
        Write(project, "offline.md", Offline);
        await using var hold = Hold("OFFLINE");
        await using var reopened = await StartDaemonAsync(project);
        var previous = await CallAsync(project, true, "status");
        Check(Count(previous, "files") == 2 && !Complete(previous) && !hold.Arrived.Task.IsCompleted,
            "restart opens the durable index and defers reconciliation until search");
        var waiting = SearchAsync(project, V3, 100);
        await hold.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(25));
        Check(!waiting.IsCompleted, "warm search waits for offline changes to be indexed");
        hold.Release();
        var refreshed = await waiting;
        Check(ChunkAt(refreshed, "moved/lower.md") == V3 && ChunkAt(refreshed, "offline.md") == Offline
            && ChunkAt(refreshed, "docs.txt") is null, "restart reconciliation preserves unchanged data and applies offline edits");
    }

    private async Task SummaryAsync(string projectPath, OAuthFixture fixture)
    {
        const string revised = "A new optimizer repairs invalid branches and simplifies control flow.";
        await InitAsync(projectPath, "openrouter", "exact");
        Write(projectPath, "summary.txt", Summary);
        var project = new Project(projectPath);
        using var http = new HttpClient();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        var ct = timeout.Token;
        var oauth = new ChatGptOAuth(project, http, fixture.Endpoints);
        await fixture.SignInAsync(oauth, ct);
        using (var stop = CancellationTokenSource.CreateLinkedTokenSource(ct))
        {
            var daemon = Daemon.RunAsync(project, stop.Token, fixture.Endpoints);
            try
            {
                var existingEmbeddings = indexed.GetValueOrDefault(Summary);
                var before = await CallAsync(projectPath, true, "status");
                Check(!Complete(before) && Count(before, "files") == 0, "summary fixture starts with a deferred index");
                Check(fixture.Summaries == 0 && fixture.Refreshes == 0, "file indexing doesn't use the ChatGPT session");
                var fresh = await CallAsync(projectPath, true, "summary", "summary.txt");
                var cached = await CallAsync(projectPath, true, "summary", "summary.txt");
                Check(Text(fresh, "cache") == "generated" && Text(fresh, "summary") == "A concise OAuth summary."
                    && Text(cached, "cache") == "exact" && fixture.Summaries == 1 && fixture.Refreshes == 1,
                    "configured model uses a refreshed OAuth credential and only a completed stream is cached");
                Write(projectPath, "copied-summary.txt", Summary);
                var copied = await CallAsync(projectPath, true, "summary", "copied-summary.txt", "--cache-only");
                Write(projectPath, "copied-summary.txt", Summary + "!");
                var copiedMinor = await CallAsync(projectPath, true, "summary", "copied-summary.txt", "--cache-only");
                Check(Text(copied, "cache") == "exact" && Text(copiedMinor, "cache") == "small_change"
                    && fixture.Summaries == 1, "an exact content hit at a new path establishes the baseline for later edits");
                File.Delete(Path.Join(projectPath, "copied-summary.txt"));
                Write(projectPath, "summary.txt", Summary + "!");
                var minor = await CallAsync(projectPath, true, "summary", "summary.txt");
                Check(Text(minor, "cache") == "small_change" && Text(minor, "summary_hash") != Text(minor, "document_hash")
                    && fixture.Summaries == 1, "small edit reuses a versioned summary");
                Write(projectPath, "summary.txt", revised);
                fixture.Interrupt = true;
                var interrupted = await RunAsync(projectPath, "summary", "summary.txt");
                Check(interrupted.Exit == 1 && Text(await CallAsync(projectPath, true, "summary", "summary.txt", "--cache-only"), "cache") == "miss",
                    "partial Responses streams never form cache entries");
                fixture.Interrupt = false;
                var major = await CallAsync(projectPath, true, "summary", "summary.txt");
                Check(Text(major, "cache") == "generated" && fixture.Summaries == 3, "large edit regenerates only on request");
                Check(indexed.GetValueOrDefault(Summary) == existingEmbeddings && !indexed.ContainsKey(revised),
                    "summary generation and status never send document embeddings");
                Check((await oauth.ModelsAsync(ct)).Single().Slug == OAuthFixture.Model, "account-specific list uses the same authorization");
                Check(await oauth.SignOutAsync(ct) && fixture.Revocations == 1, "logout revokes the rotated token");
            }
            finally { await stop.CancelAsync(); await daemon; }
        }
        await using var restarted = await StartDaemonAsync(projectPath);
        var persisted = await CallAsync(projectPath, true, "status");
        Check(Count(persisted, "files") == 1 && !Complete(persisted) && indexed[revised] == 1,
            "graceful foreground cancellation persisted the final document without a search");
        var restart = await CallAsync(projectPath, true, "summary", "summary.txt");
        Check(Text(restart, "cache") == "exact" && fixture.Summaries == 3, "summary stays cached after restart and logout");
    }

    private async Task ApproximateAsync(string project)
    {
        await InitAsync(project, "voyage", "ann");
        for (var i = 0; i < 48; i++)
            Write(project, $"doc-{i:00}.md", $"Cluster-{i % 8} synthetic vector group; document {i:00}.");
        await using (var daemon = await StartDaemonAsync(project))
        {
            var ann = await SearchAsync(project, "Cluster-4", 1);
            var trained = await CallAsync(project, true, "status");
            Check(Complete(trained) && Text(trained, "mode") == "ann" && Count(trained, "files") == 48,
                "first search trains a ready ANN index");
            var exact = await SearchAsync(project, "Cluster-4", 1, "exact");
            Check(Text(ann, "mode") == "ann" && Text(exact, "mode") == "exact"
                && Text(Hits(ann).Single(), "chunk").StartsWith("Cluster-4", StringComparison.Ordinal)
                && Text(Hits(exact).Single(), "chunk").StartsWith("Cluster-4", StringComparison.Ordinal), "trained ANN and exact escape hatch");
            File.Delete(Path.Join(project, Text(Hits(ann).Single(), "path")));
            Write(project, "added.md", "Cluster-7 addition to the trained index.");
            await WaitAsync(project, "ANN deletion and insertion queued", s => Count(s, "pending_paths") >= 2);
            var updated = await SearchAsync(project, "Cluster-7 addition to the trained index.", 8);
            Check(Hits(updated).Any(h => Text(h, "path") == "added.md"), "ANN includes incremental insert");
            Check(Count(await CallAsync(project, true, "status"), "files") == 48,
                "ANN applies insertion and deletion within the same refresh");
        }
        await using var restart = await StartDaemonAsync(project);
        var persisted = await CallAsync(project, true, "status");
        Check(Text(persisted, "mode") == "ann" && Count(persisted, "vectors") == 48 && !Complete(persisted),
            "ANN model survives restart before the deferred pass");
    }

    private async Task QueryCacheAsync(string project)
    {
        const string same = "QUERYSHARE shared query in the CLI and MCP";
        const string second = "LRU second query";
        const string third = "LRU third query";
        const string failure = "Retry a failed query embedding";
        await InitAsync(project, "openrouter", "exact", queryCacheEntries: 2);
        Write(project, "one.md", "A codebase with a reusable index.");
        await using var daemon = await StartDaemonAsync(project);
        await SearchAsync(project, "Prime document index", 1);
        await using (var gate = Hold("QUERYSHARE"))
        {
            var requests = Enumerable.Range(0, 6).Select(_ => SearchAsync(project, same, 1)).ToArray();
            await gate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(15));
            gate.Release();
            Check((await Task.WhenAll(requests)).All(r => Hits(r).Length == 1) && queried[same] == 1,
                "concurrent identical searches share one query embedding");
        }
        await SearchAsync(project, second, 1);
        await SearchAsync(project, same, 2, "exact");
        await SearchAsync(project, third, 1);
        await SearchAsync(project, second, 1);
        Check(queried[same] == 1 && queried[second] == 2, "query cache reuses exact text and evicts the least recently used entry");
        Check(failNextQuery.TryAdd(failure, 0), "inject a one-shot query-provider failure");
        await CallAsync(project, false, "search", failure);
        await SearchAsync(project, failure, 1);
        Check(queried[failure] == 2, "provider failures do not enter the query cache");
        await PipelinedMcpAsync(project);
    }

    private async Task PipelinedMcpAsync(string project)
    {
        await using var slow = Hold("MCP_PIPELINE");
        using var child = Start(project, "mcp");
        await child.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
        Check(Count(Parse((await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!), "id") == 1,
            "pipelined MCP session initialized");
        await child.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await child.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"mvec_search","arguments":{"query":"MCP_PIPELINE a held query"}}}""");
        await slow.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await child.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":3,"method":"tools/call","params":{"name":"mvec_status"}}""");
        var fast = Parse((await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
        Check(Count(fast, "id") == 3 && fast.TryGetProperty("result", out _),
            "a tool call on one MCP connection can finish while another waits on the provider");
        slow.Release();
        child.StandardInput.Close();
        var search = Parse((await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!);
        Check(Count(search, "id") == 2 && search.TryGetProperty("result", out _),
            "closing input drains pending tool calls");
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(child.ExitCode == 0, "pipelined MCP exits when all replies are sent");
    }

    private async Task DenseSnapshotsAsync(string project)
    {
        const string left = "Initial compiler source for exact search.";
        const string right = "Unchanged compiler source for exact search.";
        const string updated = "Revised compiler source for exact search.";
        await InitAsync(project, "openrouter", "exact");
        Write(project, "left.md", left);
        Write(project, "right.md", right);
        await using var daemon = await StartDaemonAsync(project);
        var target = new Project(project);
        for (var i = 0; i < 3; i++)
            Check(ChunkAt(await SearchAsync(project, right, 2), "left.md") == left, "old revision can be cached");

        await using var providerWait = Hold("DENSE_QUERY_BEFORE_UPDATE");
        var waiting = SearchAsync(project, "DENSE_QUERY_BEFORE_UPDATE find source", 2);
        await providerWait.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Write(project, "left.md", updated);
        await WaitAsync(project, "dense edit queued", HasPending);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var wave = Enumerable.Range(0, 12).Select(i => Ipc.CallAsync(target,
            new Request("search", i % 2 == 0 ? right : $"Find source variation {i}", 2, "exact"), limit.Token));
        foreach (var reply in await Task.WhenAll(wave))
        {
            Check(reply.Ok && reply.Result is { } result && Current(result),
                "dense cached and uncached searches rank both files in the newly committed snapshot");
        }
        Check(!waiting.IsCompleted, "independent queries and commits progress during an unrelated provider wait");
        providerWait.Release();
        Check(Current(await waiting), "a postponed query acquires its snapshot when ranking becomes ready");

        bool Current(JsonElement result)
        {
            var matches = Hits(result);
            return matches.Length == 2 && ChunkAt(result, "left.md") == updated && ChunkAt(result, "right.md") == right
                && matches[0].GetProperty("score").GetDouble() >= matches[1].GetProperty("score").GetDouble();
        }
    }

    private async Task MixedAgentsAsync(string root)
    {
        const string left = "MIX_COLD original compiler emitter";
        const string right = "MIX_RIGHT original compiler parser";
        const string newLeft = "MIX_LEFT_UPDATE revised compiler emitter";
        const string newRight = "MIX_RIGHT_UPDATE revised compiler parser";
        const string failing = "MIX_FAILURE new compiler emitter";
        const string query = "Locate the mixed-workload compiler components";
        await InitAsync(root, "openrouter", "exact");
        var project = new Project(root);
        var config = File.ReadAllText(project.ConfigPath);
        File.WriteAllText(project.ConfigPath, config.Replace("[search]", "[search]\nconsistency = \"snapshot\"", StringComparison.Ordinal));
        Write(root, "left.cs", left);
        Write(root, "right.cs", right);
        await using var daemon = await StartDaemonAsync(root);
        await using (var cold = Hold("MIX_COLD"))
        {
            var firstSearch = ReadAsync();
            await cold.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(!firstSearch.IsCompleted, "snapshot mode shares initialization rather than returning an uninitialized index");
            cold.Release();
            Check(ChunkAt(await firstSearch, "left.cs") == left && indexed[left] == 1, "cold snapshot initializes normally");
        }

        await using (var publishingLeft = Hold("MIX_LEFT_UPDATE"))
        await using (var publishingRight = Hold("MIX_RIGHT_UPDATE"))
        {
            Write(root, "left.cs", newLeft);
            await WaitAsync(root, "left agent's write observed", HasPending);
            var first = await ReadAsync().WaitAsync(TimeSpan.FromSeconds(5));
            await publishingLeft.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            Check(ChunkAt(first, "left.cs") == left, "default snapshot read returns the prior committed source");

            Write(root, "right.cs", newRight);
            await WaitAsync(root, "right agent's write observed during the first refresh", HasPending);
            var exploration = await Task.WhenAll(Enumerable.Range(0, 8)
                .Select(_ => ReadAsync("snapshot"))).WaitAsync(TimeSpan.FromSeconds(5));
            Check(exploration.All(result => ChunkAt(result, "left.cs") == left && ChunkAt(result, "right.cs") == right)
                && !publishingRight.Arrived.Task.IsCompleted && queried[query] == 1,
                "exploration uses one committed revision while the writer owns the first pass");

            var verify = ReadAsync("fresh");
            publishingLeft.Release();
            await publishingRight.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var mid = await ReadAsync("snapshot").WaitAsync(TimeSpan.FromSeconds(5));
            Check(!verify.IsCompleted && ChunkAt(mid, "left.cs") == newLeft && ChunkAt(mid, "right.cs") == right,
                "the fresh request waits for the queued cut while snapshot reads see the completed first transaction");
            publishingRight.Release();
            var committed = await verify;
            Check(ChunkAt(committed, "left.cs") == newLeft && ChunkAt(committed, "right.cs") == newRight
                && indexed[newLeft] == 1 && indexed[newRight] == 1 && queried[query] == 1,
                "the next cut publishes both agents' current files and invalidates the cached result");
        }

        Write(root, "left.cs", failing);
        await WaitAsync(root, "failure test write observed", HasPending);
        Check(failNextDocument.TryAdd(failing, 0), "inject a failure for the detached update");
        Check(ChunkAt(await ReadAsync("snapshot"), "left.cs") == newLeft,
            "a detached refresh failure leaves the committed snapshot usable");
        await WaitAsync(root, "failed detached work remains pending", status =>
            !Busy(status) && HasPending(status) && status.TryGetProperty("last_error", out _));
        Check(ChunkAt(await ReadAsync("fresh"), "left.cs") == failing && indexed[failing] == 2,
            "a fresh request retries a failed detached update");

        var cli = await CallAsync(root, true, "search", query, "--consistency", "snapshot", "--top-k", "2");
        Check(ChunkAt(cli, "left.cs") == failing, "CLI accepts explicit snapshot consistency");
        await TestMcpAsync(root, consistency: "snapshot");
        var invalid = await RunAsync(root, "search", query, "--consistency", "unknown");
        Check(invalid.Exit == 1 && Text(Parse(invalid.Out).GetProperty("error"), "code") == "invalid_request",
            "invalid consistency is rejected without changing the displayed result");

        async Task<JsonElement> ReadAsync(string? consistency = null)
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var reply = await Ipc.CallAsync(project, new Request("search", query, 2, "exact", Consistency: consistency), timeout.Token);
            Check(reply.Ok && reply.Result.HasValue, $"mixed {consistency} retrieval succeeds: {reply.Error}");
            return reply.Result!.Value;
        }
    }

    private async Task SnapshotRetirementAsync(string root)
    {
        const string baseline = "RETIRE source checked in at bootstrap";
        const string first = "RETIRE_ACTIVE source freezes in the active pass";
        const string tail = "RETIRE_TAIL source pending when the daemon retires";
        await InitAsync(root, "openrouter", "exact");
        var project = new Project(root);
        File.AppendAllText(project.ConfigPath, "\n[daemon]\nidle_seconds = 1\n");
        Write(root, "main.cs", baseline);
        Check(ChunkAt(await SearchAsync(root, baseline, 2), "main.cs") == baseline, "background index initialized");

        await using var active = Hold("RETIRE_ACTIVE");
        await using var final = Hold("RETIRE_TAIL");
        Write(root, "main.cs", first);
        await WaitAsync(root, "snapshot retirement active edit observed", HasPending);
        var snapshot = await CallAsync(root, true, "search", baseline, "--consistency", "snapshot", "--top-k", "2");
        Check(ChunkAt(snapshot, "main.cs") == baseline, "detached search completes before idle retirement");
        await active.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Write(root, "tail.cs", tail);
        await WaitAsync(root, "snapshot retirement pending edit observed", HasPending);
        using var limit = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (await Ipc.TryConnectAsync(project, limit.Token) is { } listener)
        {
            await listener.DisposeAsync();
            await Task.Delay(TimeSpan.FromMilliseconds(1100), limit.Token);
        }
        using (var owner = DaemonLock.TryAcquire(project))
            Check(owner is null, "retirement drains the detached writer after closing the listener");
        active.Release();
        await final.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(5));
        final.Release();
        await WaitForIdleExitAsync(project);
        var reopened = await CallAsync(root, true, "status");
        Check(Count(reopened, "files") == 2 && indexed[first] == 1 && indexed[tail] == 1,
            "retirement publishes the active pass and the pending tail without a new search");
        await WaitForIdleExitAsync(project);
    }

    private async Task DeltaActivationAsync(string project)
    {
        const string file = "compiler.cs";
        const string shared = "mirror.cs";
        const int lines = 8;
        var original = "// DELTASTORE selected lowering block".PadRight(80, ' ') + "\n";
        var updated = original.Replace("selected", "replaced", StringComparison.Ordinal);
        var tail = string.Concat(Enumerable.Range(1, lines - 1).Select(i =>
            $"// DELTASTORE unchanged compiler case {i}".PadRight(80, ' ') + "\n"));
        await InitAsync(project, "openrouter", "exact");
        Write(project, file, original + tail);
        Write(project, shared, original);
        await using var daemon = await StartDaemonAsync(project);
        await SearchAsync(project, original, 2);
        Check(Count(await CallAsync(project, true, "status"), "vectors") == lines,
            "two paths share the first vector of a large indexed file");

        Write(project, file, updated + tail);
        await WaitAsync(project, "single-file delta queued", HasPending);
        var changed = await SearchAsync(project, updated, 2);
        Check(ChunkAt(changed, file) == updated && ChunkAt(changed, shared) == original,
            "an equal-width block edit preserves the old vector in its other file");
        Check(Count(await CallAsync(project, true, "status"), "vectors") == lines + 1,
            "the single-file delta activates only the changed block");

        File.Delete(Path.Join(project, shared));
        await WaitAsync(project, "last old vector reference queued", HasPending);
        await SearchAsync(project, updated, 2);
        Check(Count(await CallAsync(project, true, "status"), "vectors") == lines,
            "deleting the last reference retires the old block");

        Write(project, file, original + tail);
        await WaitAsync(project, "single-file revert queued", HasPending);
        Check(ChunkAt(await SearchAsync(project, original, 1), file) == original
            && indexed[original] == 1 && indexed[updated] == 1,
            "the single-file delta reactivates a retired block from the historical cache");
    }

    private async Task BulkActivationAsync(string project)
    {
        await InitAsync(project, "openrouter", "exact");
        const int paths = 8, slices = 6;
        var shared = Payload("shared outside the replaced paths");
        Write(project, "retained.md", shared);
        for (var i = 0; i < paths; i++)
            Write(project, $"bulk-{i}.md", Payload($"original bulk file {i}"));

        await using var daemon = await StartDaemonAsync(project);
        var initial = await SearchAsync(project, "bulk activation reconciliation", 100);
        var status = await CallAsync(project, true, "status");
        Check(Hits(initial).Length == paths + 1 && Count(status, "chunks") == (paths + 1) * slices
            && Count(status, "vectors") == (paths + 1) * slices, "bulk activation publishes every distinct vector");

        for (var i = 0; i < paths; i++)
            Write(project, $"bulk-{i}.md", shared);
        await WaitAsync(project, "all replacements queued", s => Count(s, "pending_paths") == paths);
        var replaced = await SearchAsync(project, "bulk shared-vector replacement", 100);
        status = await CallAsync(project, true, "status");
        Check(Hits(replaced).Length == paths + 1 && Count(status, "chunks") == (paths + 1) * slices
            && Count(status, "vectors") == slices, "bulk replacement keeps outside references and retires only unreferenced vectors");

        for (var i = 0; i < paths; i++)
            Write(project, $"bulk-{i}.md", Payload($"original bulk file {i}"));
        await WaitAsync(project, "all reversions queued", s => Count(s, "pending_paths") == paths);
        await SearchAsync(project, "bulk reactivation uses retired embeddings", 100);
        status = await CallAsync(project, true, "status");
        Check(Count(status, "vectors") == (paths + 1) * slices
            && indexed[Payload("original bulk file 0")[..97]] == 1, "bulk reactivation restores recent history without new document requests");

        static string Payload(string label) => string.Concat(Enumerable.Range(0, slices)
            .Select(i => $"{label}, slice {i}: ".PadRight(96, 'x') + "\n"));
    }

    private async Task RetiredCacheAsync(string project)
    {
        const string reused = "Revert target with a cached document embedding";
        await InitAsync(project, "openrouter", "exact", retiredCacheBytes: 1200);
        await using var daemon = await StartDaemonAsync(project);
        foreach (var text in new[] { reused, "Second retained edit", reused, "Third retained edit", "Fourth retained edit", reused })
        {
            Write(project, "history.md", text);
            await WaitAsync(project, "history edit queued", HasPending);
            Check(ChunkAt(await SearchAsync(project, "find the current version", 1), "history.md") == text,
                "historical eviction leaves current index results intact");
            if (text == "Third retained edit")
                Check(indexed[reused] == 1, "recent revert reuses a stored embedding");
        }
        Check(indexed[reused] == 2, "older retired content is evicted and can be embedded again");
    }

    private async Task LocalUpdateAsync(string root)
    {
        const string marker = "LOCAL_UPDATE_CASE";
        const string originalPath = "large.txt";
        const string renamedPath = "renamed.txt";
        const string inserted = "LOCAL_UPDATE_CASE inserted résumé 🧪\r\n";
        var source = string.Concat(Enumerable.Range(0, 250).Select(i =>
            $"{marker} item {i:D4}: identifier value{i} has a syntax tree.\r\n"));
        var target = new Document(originalPath, "", source).Chunks(128).Last();
        await InitAsync(root, "openrouter", "exact");
        Write(root, originalPath, source);
        await using (var daemon = await StartDaemonAsync(root))
            Check(ChunkAt(await SearchAsync(root, target.Text, 1), originalPath) == target.Text,
                "legacy segmentation publishes the expected suffix");

        var before = Inputs();
        var project = new Project(root);
        var settings = File.ReadAllText(project.ConfigPath);
        File.WriteAllText(project.ConfigPath, settings.Replace("[index]", "[index]\nchunking = \"stable\"", StringComparison.Ordinal));
        await using (var daemon = await StartDaemonAsync(root))
        {
            Check(ChunkAt(await SearchAsync(root, target.Text, 1), originalPath) == target.Text && Inputs() == before,
                "enabling stable chunking does not re-embed an unchanged legacy index");
            Write(root, originalPath, inserted + source);
            await WaitAsync(root, "local insertion observed", HasPending);
            var changed = Hits(await SearchAsync(root, target.Text, 1)).Single();
            Check(Text(changed, "chunk") == target.Text && Count(changed, "start_offset") == target.StartOffset + inserted.Length
                && Count(changed, "end_offset") == target.EndOffset + inserted.Length
                && Count(changed, "start_line") == target.StartLine + 1 && Count(changed, "end_line") == target.EndLine + 1,
                "an insertion shifts UTF-16 offsets and CRLF lines without changing suffix text");
            var after = Inputs();
            Check(after > before && after - before <= 3, "a local insertion embeds only the changed area");

            File.Move(Path.Join(root, originalPath), Path.Join(root, renamedPath));
            await WaitAsync(root, "both rename paths observed", s => Count(s, "pending_paths") >= 2);
            Check(ChunkAt(await SearchAsync(root, target.Text, 1), renamedPath) == target.Text && Inputs() == after,
                "a same-content rename keeps the edited chunk layout and all vectors");
        }

        int Inputs() => indexed.Where(item => item.Key.Contains(marker, StringComparison.Ordinal)).Sum(item => item.Value);
    }

    private async Task TraceAsync(string root)
    {
        const string privateText = "TELEMETRY_TEST_PRIVATE_PAYLOAD";
        const string revised = privateText + " edited";
        await InitAsync(root, "openrouter", "exact");
        var project = new Project(root);
        File.AppendAllText(project.ConfigPath, "\n\n[daemon]\nidle_seconds = 2\n");
        Write(root, "telemetry.md", privateText);
        var directory = Path.Join(project.State, "trace");
        traceProject = root;
        traceDirectory = directory;
        try
        {
            await SearchAsync(root, privateText, 1);
            await SearchAsync(root, privateText, 1);
            await SearchAsync(root, privateText, 1);
            Write(root, "telemetry.md", revised);
            await WaitAsync(root, "trace edit queued", HasPending);
            Check(ChunkAt(await SearchAsync(root, privateText, 1), "telemetry.md") == revised,
                "a committed edit invalidates cached ranked hits while keeping the query vector");
            Check(ChunkAt(await SearchAsync(root, privateText, 1), "telemetry.md") == revised,
                "the current revision can be cached");
            await TestMcpAsync(root);
            File.Delete(Path.Join(root, "telemetry.md"));
            await WaitAsync(root, "trace deletion queued", HasPending);
            Check(Hits(await SearchAsync(root, privateText, 1)).Length == 0,
                "a committed deletion invalidates cached ranked hits");
            await WaitForIdleExitAsync(project);
        }
        finally
        {
            traceProject = null;
            traceDirectory = null;
        }

        var lines = Directory.GetFiles(directory, "*.jsonl").SelectMany(File.ReadLines).ToArray();
        Check(lines.All(line => !line.Contains(privateText, StringComparison.Ordinal)), "telemetry excludes request and document text");
        var events = lines.Select(Parse).ToArray();
        var searches = events.Where(e => Text(e, "event") == "daemon" && Text(e, "method") == "search").ToArray();
        Check(searches.Length == 7 && searches.All(e =>
        {
            var id = Text(e, "request_id");
            return events.Any(client => Text(client, "event") == "client" && Text(client, "request_id") == id)
                && e.GetProperty("phases_us").TryGetProperty("sqlite_search", out _);
        }), "CLI and MCP request IDs link to daemon phases");
        var updates = searches.Where(e => e.TryGetProperty("refresh_id", out _)).ToArray();
        Check(updates.Length == 3 && updates.All(update =>
            events.Any(e => Text(e, "event") == "refresh" && Text(e, "refresh_id") == Text(update, "refresh_id")))
            && events.Count(e => Text(e, "event") == "query_provider") == 2
            && searches.Any(e => Text(e, "query_origin") == "cache"),
            "shared refresh and successful query cache hits have distinct accounting");
        Check(searches.Count(e => e.GetProperty("counts").TryGetProperty("search_cache_hit", out var hit)
            && hit.GetInt64() == 1) == 3 && searches.Count(e => e.GetProperty("counts")
                .TryGetProperty("search_rank_executions", out var executed) && executed.GetInt64() == 1) == 4,
            "ranking executions and ranking cache hits are distinct from query vector hits");
        Check(events.Any(e => Text(e, "event") == "startup") && events.Any(e => Text(e, "event") == "shutdown"),
            "daemon lifecycle telemetry is available");
    }

    private async Task InitAsync(string project, string provider, string mode, int reconcileSeconds = 300,
        int queryCacheEntries = 128, long retiredCacheBytes = 8 * 1024 * 1024)
    {
        Directory.CreateDirectory(project);
        await RunAsync(project, "init");
        var name = provider == "voyage" ? "" : "mongodb/";
        File.WriteAllText(Path.Join(project, ".mvec", "config.toml"), $$"""
            [embedding]
            provider = "{{provider}}"
            route = "voyageai"
            model = "{{name}}voyage-4-large"
            query_model = "{{name}}voyage-4-lite"
            dimensions = 256
            batch_size = 8
            query_cache_entries = {{queryCacheEntries}}
            endpoint = "{{endpoint}}"
            key_env = "MVEC_TEST_KEY_NOT_SET"

            [search]
            mode = "{{mode}}"
            train_min_vectors = 16
            probe = 0.9

            [index]
            chunk_chars = 128
            reconcile_seconds = {{reconcileSeconds}}
            retired_cache_bytes = {{retiredCacheBytes}}

            [summary]
            enabled = true
            model = "{{OAuthFixture.Model}}"
            """);
    }

    private async Task EmbedAsync(HttpContext context)
    {
        using var document = await JsonDocument.ParseAsync(context.Request.Body, cancellationToken: context.RequestAborted);
        var request = document.RootElement;
        var texts = request.GetProperty("input").EnumerateArray().Select(e => e.GetString()!).ToArray();
        var type = Text(request, "input_type");
        var query = type is "query" or "search_query";
        var model = Text(request, "model");
        Check(model.EndsWith(query ? "voyage-4-lite" : "voyage-4-large", StringComparison.Ordinal), "correct model and input role");
        var direct = request.TryGetProperty("output_dimension", out var dimension);
        if (direct)
        {
            Interlocked.Increment(ref voyageCalls);
            Check(type is "query" or "document", "Voyage API input_type");
        }
        else
        {
            Interlocked.Increment(ref routerCalls);
            dimension = request.GetProperty("dimensions");
            Check(type is "search_query" or "search_document"
                && Text(request.GetProperty("provider").GetProperty("only")[0]) == "voyageai", "OpenRouter input_type and route");
        }

        if (query)
        {
            foreach (var text in texts)
            {
                queried.AddOrUpdate(text, 1, (_, calls) => calls + 1);
                await AwaitGatesAsync(text, context.RequestAborted);
            }
            if (texts.Any(text => failNextQuery.TryRemove(text, out _)))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
        }
        else
        {
            Interlocked.Exchange(ref largestBatch, Math.Max(largestBatch, texts.Length));
            foreach (var text in texts)
            {
                indexed.AddOrUpdate(text, 1, (_, calls) => calls + 1);
                await AwaitGatesAsync(text, context.RequestAborted);
            }
            if (texts.Any(text => failNextDocument.TryRemove(text, out _)))
            {
                context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return;
            }
        }
        var data = texts.Select((text, index) => new { index, embedding = Vector(text, dimension.GetInt32()) }).Reverse();
        await context.Response.WriteAsJsonAsync(new { data });
    }

    private async Task AwaitGatesAsync(string text, CancellationToken ct)
    {
        foreach (var (prefix, gate) in gates)
        {
            if (!text.StartsWith(prefix, StringComparison.Ordinal))
                continue;
            gate.Arrived.TrySetResult();
            await gate.Released.Task.WaitAsync(ct);
        }
    }

    private static float[] Vector(string text, int width)
    {
        var v = new float[width];
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(text));
        var cluster = text.IndexOf("Cluster-", StringComparison.Ordinal);
        if (cluster >= 0)
            v[text[cluster + 8] - '0'] = 16;
        else
            v[text.Contains("compiler", StringComparison.OrdinalIgnoreCase) ? 16 : 17] = 4;
        for (var n = 0; n < hash.Length; n++)
            v[32 + n] = (hash[n] - 128) / 128f;
        return v;
    }

    private Gate Hold(string prefix)
    {
        var gate = new Gate();
        Check(gates.TryAdd(prefix, gate), $"one gate per fixture prefix: {prefix}");
        return gate;
    }

    private async Task WaitPathsAsync(string project, string label, params string[] expected)
    {
        var until = Stopwatch.StartNew();
        do
        {
            var query = await SearchAsync(project, "native compiler lowering", 100);
            var paths = Hits(query).Select(h => Text(h, "path")).Order(StringComparer.Ordinal);
            if (paths.SequenceEqual(expected.Order(StringComparer.Ordinal), StringComparer.Ordinal))
                return;
            await Task.Delay(150);
        } while (until.Elapsed < TimeSpan.FromSeconds(25));
        throw new InvalidOperationException($"Timed out waiting for {label}.");
    }

    private async Task<JsonElement> WaitAsync(string project, string label, Func<JsonElement, bool> condition)
    {
        string? last = null;
        var until = Stopwatch.StartNew();
        do
        {
            var status = await RunAsync(project, "status");
            last = status.Out + status.Err;
            if (status.Exit == 0)
            {
                var result = Parse(status.Out).GetProperty("result");
                if (condition(result))
                    return result;
            }
            await Task.Delay(150);
        } while (until.Elapsed < TimeSpan.FromSeconds(35));
        throw new InvalidOperationException($"Timed out waiting for {label}: {last}");
    }

    private async Task OutputAsync(string project)
    {
        string[] search = ["search", Initial, "--top-k", "1"];
        var json = await RunAsync(project, search);
        var hit = Hits(Parse(json.Out).GetProperty("result")).Single();
        var path = Text(hit, "path");
        var location = path + ":1";

        var terse = await RunAsync(project, [..search, "--format", "compact"]);
        Check(terse.Exit == 0 && terse.Out.TrimEnd() == location, "compact search emits just one file location");
        var text = await RunAsync(project, [..search, "--format", "text"]);
        Check(text.Exit == 0 && text.Out.Contains("1 file · exact", StringComparison.Ordinal)
            && text.Out.Contains($"1. {location}", StringComparison.Ordinal)
            && text.Out.Contains(Initial, StringComparison.Ordinal) && !text.Out.Contains('\u001b'),
            "redirected text shows rank, location and preview without ANSI escapes");
        var colored = await RunAsync(project, [..search, "--format", "text", "--color", "always"]);
        Check(colored.Exit == 0 && colored.Out.Contains($"\u001b[1;36m{location}\u001b[0m", StringComparison.Ordinal),
            "color marks the location, not the entire response");

        var status = await RunAsync(project, "status", "--format", "text");
        var summary = await RunAsync(project, "summary", "docs.txt", "--cache-only", "--format", "text");
        Check(status.Exit == 0 && status.Out.Contains("Index · ready · exact", StringComparison.Ordinal)
            && summary.Exit == 0 && summary.Out.Contains("No cached summary.", StringComparison.Ordinal),
            "status and cached summary are readable outside JSON");
    }

    private async Task TestMcpAsync(string project, bool compact = false, string? consistency = null)
    {
        using var child = Start(project, compact ? ["mcp", "--format", "compact"] : ["mcp"]);
        await child.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"initialize","params":{"protocolVersion":"2025-11-25"}}""");
        Check(Text(Parse((await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!)
            .GetProperty("result"), "protocolVersion") == "2025-11-25", "MCP handshake");
        await child.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","method":"notifications/initialized"}""");
        await child.StandardInput.WriteLineAsync(consistency is null
            ? """{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"mvec_search","arguments":{"query":"native lowering","top_k":1}}}"""
            : $$$$"""{"jsonrpc":"2.0","id":2,"method":"tools/call","params":{"name":"mvec_search","arguments":{"query":"native lowering","top_k":1,"consistency":"{{{{consistency}}}}"}}}""");
        var result = Parse((await child.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)))!).GetProperty("result");
        var content = Text(result.GetProperty("content")[0], "text");
        if (compact)
            Check(content.Contains(':') && !content.StartsWith('{') && !content.Contains('\n') && !content.Contains('\u001b'),
                "compact MCP is a plain, one-location result");
        else
            Check(Hits(Parse(content)).Length == 1, "default MCP returns JSON search results");
        child.StandardInput.Close();
        await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
        Check(child.ExitCode == 0, "MCP exits on stdin EOF");
    }

    private async Task<DaemonProcess> StartDaemonAsync(string root)
    {
        var process = Start(root, "serve");
        var daemon = new DaemonProcess(process);
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var project = new Project(root);
            while (!process.HasExited)
            {
                if (await Ipc.TryConnectAsync(project, timeout.Token) is { } stream)
                {
                    await stream.DisposeAsync();
                    return daemon;
                }
                await Task.Delay(40, timeout.Token);
            }
            throw new InvalidOperationException($"The foreground daemon exited with code {process.ExitCode}.");
        }
        catch
        {
            await daemon.DisposeAsync();
            throw;
        }
    }

    private async Task<JsonElement> SearchAsync(string project, string text, int k, string? mode = null)
    {
        string[] args = ["search", text, "--top-k", k.ToString(System.Globalization.CultureInfo.InvariantCulture)];
        return await CallAsync(project, true, mode is null ? args : [..args, "--mode", mode]);
    }

    private async Task<JsonElement> CallAsync(string project, bool success, params string[] args)
    {
        var (exit, stdout, error) = await RunAsync(project, args);
        Check((exit == 0) == success, $"mvec {string.Join(' ', args)} exit {exit}: {stdout}{error}");
        return success ? Parse(stdout).GetProperty("result") : default;
    }

    private async Task<(int Exit, string Out, string Err)> RunAsync(string project, params string[] args)
    {
        using var child = Start(project, args);
        var output = child.StandardOutput.ReadToEndAsync();
        var errors = child.StandardError.ReadToEndAsync();
        try { await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)); }
        catch (TimeoutException)
        {
            child.Kill(entireProcessTree: true);
            await child.WaitForExitAsync();
            throw new TimeoutException($"mvec {string.Join(' ', args)} did not exit.");
        }
        try
        {
            var streams = await Task.WhenAll(output, errors).WaitAsync(TimeSpan.FromSeconds(15));
            return (child.ExitCode, streams[0], streams[1]);
        }
        catch (TimeoutException ex)
        {
            throw new TimeoutException($"mvec {string.Join(' ', args)} exited, but its output pipes stayed open.", ex);
        }
    }

    private Process Start(string project, params string[] args)
    {
        var psi = new ProcessStartInfo(executable)
        {
            WorkingDirectory = project,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        foreach (var arg in args)
            psi.ArgumentList.Add(arg);
        if (project == traceProject)
            psi.Environment["MVEC_TELEMETRY_DIR"] = traceDirectory;
        return Process.Start(psi)!;
    }

    private static void Write(string project, string path, string content) => File.WriteAllText(Path.Join(project, path), content);
    private static JsonElement Parse(string text) { using var doc = JsonDocument.Parse(text); return doc.RootElement.Clone(); }
    private static JsonElement[] Hits(JsonElement result) => result.GetProperty("hits").EnumerateArray().ToArray();
    private static string? ChunkAt(JsonElement result, string path) => Hits(result).Where(h => Text(h, "path") == path)
        .Select(h => Text(h, "chunk")).SingleOrDefault();
    private static long Count(JsonElement parent, string key)
    {
        var e = parent.GetProperty(key);
        return e.ValueKind == JsonValueKind.Array ? e.GetArrayLength() : e.GetInt64();
    }
    private static string Text(JsonElement parent, string? key = null) => (key is null ? parent : parent.GetProperty(key)).GetString()!;
    private static bool Busy(JsonElement status) => status.GetProperty("busy").GetBoolean();
    private static bool Complete(JsonElement status) => status.GetProperty("initial_scan_complete").GetBoolean() && !Busy(status);
    private static bool HasPending(JsonElement status) => Count(status, "pending_paths") > 0;
    private static void Check(bool condition, string description)
    {
        if (!condition)
            throw new InvalidOperationException($"Journey failed: {description}");
    }

    private sealed class Gate : IAsyncDisposable
    {
        public TaskCompletionSource Arrived { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Released { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => Released.TrySetResult();
        public ValueTask DisposeAsync() { Release(); return ValueTask.CompletedTask; }
    }

    private sealed class DaemonProcess(Process process) : IAsyncDisposable
    {
        private readonly Task<string> diagnostics = process.StandardError.ReadToEndAsync();
        public async ValueTask DisposeAsync()
        {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            var logs = await diagnostics;
            if (!string.IsNullOrWhiteSpace(logs))
                Console.Write(logs);
            process.Dispose();
        }
    }
}
