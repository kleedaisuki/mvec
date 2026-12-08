using System.Diagnostics;
using System.Net.Http.Json;
using System.Text.Json;
using Mvec;

internal sealed partial class Journey
{
    private async Task DaemonLifecycleAsync(string root)
    {
        const string baseline = "Control lifecycle baseline compiler source.";
        const string saved = "CONTROLFLUSH Persist this edit when stopping the daemon.";
        const string stale = "Do not embed with a configuration that has already been replaced.";
        await InitAsync(root, "openrouter", "exact");
        var project = new Project(root);
        File.AppendAllText(project.ConfigPath, "\n\n[daemon]\nidle_seconds = 0\n");
        var database = Path.Join(project.State, "index.db");
        var log = project.DaemonLog;

        Check(State(await LifecycleAsync(root, "status")) == "stopped"
            && !File.Exists(database) && !File.Exists(log)
            && !File.Exists(Path.Join(project.State, "daemon.lock")) && !File.Exists(Path.Join(project.State, "launch.lock")),
            "stopped status leaves the project state untouched");
        using (var launch = DaemonLock.TryAcquire(project, "launch.lock"))
            Check(launch is not null && State(await LifecycleAsync(root, "status")) == "starting",
                "status distinguishes a launch in progress from a stopped service");
        Check(State(await LifecycleAsync(root, "stop")) == "stopped" && !File.Exists(database) && !File.Exists(log),
            "stopping an inactive daemon does not activate it");
        var idleHold = await CallAsync(root, true, "daemon", "stop", "--hold", "--format", "json");
        Check(State(idleHold) == "stopped" && !idleHold.GetProperty("auto_start").GetBoolean()
            && (await RunAsync(root, "status")).Exit != 0
            && (await RunAsync(root, "search", baseline)).Exit != 0 && !File.Exists(database),
            "hold while stopped blocks both ordinary status and search from starting the daemon");
        await CheckHeldMcpAsync(root);
        Check(!File.Exists(database), "a held MCP tool call leaves the index unopened");

        var peerRoot = root + "-peer";
        var port = await InitHttpAsync(peerRoot, 0, null);
        Write(peerRoot, "peer.md", "An independent index runs in a foreground daemon.");
        using var web = CreateWebClient(port);
        web.Timeout = TimeSpan.FromSeconds(40);
        var foreground = Start(peerRoot, "daemon", "foreground");
        await using var peer = new DaemonProcess(foreground);
        using var ready = await WaitHttpAsync(web, foreground);
        Check(ready.IsSuccessStatusCode, "daemon foreground starts the configured HTTP listener");
        var foregroundState = await LifecycleAsync(peerRoot, "status");
        Check(State(foregroundState) == "running" && Count(foregroundState, "pid") == foreground.Id
            && !foregroundState.GetProperty("background").GetBoolean(), "status identifies the foreground daemon");
        string[][] projectOptions = [
            ["--project", peerRoot, "daemon", "status"],
            ["daemon", "--project", peerRoot, "status"],
            ["daemon", "status", "--project", peerRoot]];
        foreach (var args in projectOptions)
            Check(Count(await CallAsync(root, true, [..args, "--format", "json"]), "pid") == foreground.Id,
                "all documented --project placements address the selected daemon");

        var known = new List<Process>();
        try
        {
            Write(root, "baseline.md", baseline);
            var starts = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => LifecycleAsync(root, "start")));
            var firstPid = (int)Count(starts[0], "pid");
            known.Add(Process.GetProcessById(firstPid));
            Check(starts.All(r => State(r) == "running" && Count(r, "pid") == firstPid
                && r.GetProperty("background").GetBoolean() && r.GetProperty("auto_start").GetBoolean()),
                "concurrent explicit starts clear the hold and share one background daemon");
            var status = await CallAsync(root, true, "status");
            Check(!Complete(status) && Count(status, "files") == 0 && !indexed.ContainsKey(baseline),
                "explicit start waits for readiness without reconciling source files");
            Check(ChunkAt(await SearchAsync(root, baseline, 1), "baseline.md") == baseline,
                "explicitly started daemon serves the existing search CLI");
            Check(ChunkAt(await CallAsync(root, true, "daemon", "--top-k", "1"), "baseline.md") == baseline,
                "the existing implicit single-word daemon query still works");

            await using (var flush = Hold("CONTROLFLUSH"))
            {
                Write(root, "saved.md", saved);
                await WaitAsync(root, "stop test edit queued", HasPending);
                var stopping = CallAsync(root, true, "daemon", "stop", "--hold", "--format", "json");
                try
                {
                    await flush.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
                    var stoppingState = await LifecycleAsync(root, "status");
                    using var owner = DaemonLock.TryAcquire(project);
                    Check(State(stoppingState) == "stopping" && owner is null && !stopping.IsCompleted,
                        "stop waits for final flush and index ownership after closing the listener");
                }
                finally { flush.Release(); }
                var held = await stopping;
                Check(State(held) == "stopped" && !held.GetProperty("auto_start").GetBoolean(),
                    "stop with hold completes after releasing the index");
            }
            Check(State(await LifecycleAsync(root, "status")) == "stopped"
                && !(await LifecycleAsync(root, "stop")).GetProperty("auto_start").GetBoolean()
                && Count(await LifecycleAsync(peerRoot, "status"), "pid") == foreground.Id,
                "stop is idempotent, preserves an existing hold, and only affects the selected project");
            using (var owner = DaemonLock.TryAcquire(project))
                Check(owner is not null, "successful stop released the actual owner lock");

            var reopened = await LifecycleAsync(root, "restart");
            var reopenedPid = (int)Count(reopened, "pid");
            known.Add(Process.GetProcessById(reopenedPid));
            status = await CallAsync(root, true, "status");
            Check(State(reopened) == "running" && reopened.GetProperty("auto_start").GetBoolean()
                && !Complete(status) && Count(status, "files") == 2 && indexed[saved] == 1,
                "restart while stopped clears the hold and reopens the durably flushed index");

            var config = File.ReadAllText(project.ConfigPath)
                .Replace("[search]", "[search]\ntop_k = 1", StringComparison.Ordinal);
            File.WriteAllText(project.ConfigPath, config);
            var restarted = await LifecycleAsync(root, "restart");
            var restartedPid = (int)Count(restarted, "pid");
            known.Add(Process.GetProcessById(restartedPid));
            Check(State(restarted) == "running" && restartedPid != reopenedPid
                && Hits(await CallAsync(root, true, "search", baseline)).Length == 1 && indexed[saved] == 1,
                "restart replaces the active process, reads updated settings, and reuses the index");

            Write(root, "stale.md", stale);
            await WaitAsync(root, "stale configuration edit queued", HasPending);
            File.AppendAllText(project.ConfigPath, "\nmalformed = [\n");
            Check(Count(await LifecycleAsync(root, "status"), "pid") == restartedPid
                && State(await LifecycleAsync(root, "stop")) == "stopped" && !indexed.ContainsKey(stale),
                "lifecycle status and stop work with malformed replacement config; the old provider does not flush new files");
            await CallAsync(root, true, "daemon", "stop", "--hold", "--format", "json");
            var failed = await RunAsync(root, "daemon", "start", "--format", "json");
            var afterFailure = await LifecycleAsync(root, "status");
            Check(failed.Exit != 0 && State(afterFailure) == "stopped" && !afterFailure.GetProperty("auto_start").GetBoolean(),
                "failed explicit startup leaves the project stopped and preserves the hold");
            await CheckDaemonLogsAsync(root, log);

            using (var warm = await web.PostAsJsonAsync("/search", new { query = "Warm the foreground index." }))
                Check(warm.IsSuccessStatusCode, "independent foreground daemon stays responsive");
            await CheckDaemonCancelsHttpAsync(peerRoot, foreground, web);
            await CheckDaemonPollAllowsIdleAsync(root + "-idle");
        }
        finally
        {
            try { await RunAsync(root, "daemon", "stop"); }
            finally
            {
                foreach (var process in known)
                {
                    using (process)
                    {
                        if (!process.HasExited)
                            process.Kill();
                        await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
                    }
                }
            }
        }
    }

    private async Task CheckHeldMcpAsync(string root)
    {
        using var mcp = Start(root, "mcp");
        try
        {
            await mcp.StandardInput.WriteLineAsync("""{"jsonrpc":"2.0","id":1,"method":"tools/call","params":{"name":"mvec_status","arguments":{}}}""");
            mcp.StandardInput.Close();
            var line = await mcp.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8));
            Check(line is not null && Parse(line).GetProperty("result").GetProperty("isError").GetBoolean(),
                "a held project reports daemon unavailability to MCP instead of starting it");
            await mcp.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            Check(mcp.ExitCode == 0, "holding the daemon leaves the MCP adapter operational");
        }
        finally
        {
            if (!mcp.HasExited)
                mcp.Kill();
        }
    }

    private async Task CheckDaemonLogsAsync(string root, string log)
    {
        var recent = await RunAsync(root, "daemon", "logs", "--lines", "20");
        Check(recent.Exit == 0 && !string.IsNullOrWhiteSpace(recent.Out), "daemon logs shows the recorded startup error");
        File.WriteAllText(log, "old log\r\n\r\nlast β\r\n");
        var tail = await RunAsync(root, "daemon", "logs", "--lines", "2");
        Check(tail.Exit == 0
            && tail.Out.Replace("\r\n", "\n", StringComparison.Ordinal) == "\nlast β\n",
            "daemon logs tails UTF-8 lines and preserves blank lines");

        using var follower = Start(root, "daemon", "logs", "-n", "1", "--follow");
        var errors = follower.StandardError.ReadToEndAsync();
        try
        {
            Check(await follower.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) == "last β",
                "daemon logs follow prints the requested history first");
            File.AppendAllText(log, "appended line\n");
            Check(await follower.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8)) == "appended line",
                "daemon logs follow streams newly appended lines");
            File.WriteAllText(log, "new background run replaced the previous log contents\n");
            Check(await follower.StandardOutput.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(8))
                == "new background run replaced the previous log contents", "daemon logs follow reads from the start after truncation");
        }
        finally
        {
            if (!follower.HasExited)
                follower.Kill();
            await follower.WaitForExitAsync();
            Check((await errors).Length == 0, "daemon log follower has no diagnostics");
        }
    }

    private async Task CheckDaemonCancelsHttpAsync(string root, Process foreground, HttpClient web)
    {
        await using var hold = Hold("CONTROLHTTPSTALL");
        var hanging = web.PostAsJsonAsync("/search", new { query = "CONTROLHTTPSTALL Wait for the provider." });
        await hold.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
        var elapsed = Stopwatch.StartNew();
        Check(State(await LifecycleAsync(root, "stop")) == "stopped",
            "local stop works for a foreground daemon with an unresponsive HTTP query");
        await foreground.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Check(foreground.ExitCode == 0 && elapsed.Elapsed < TimeSpan.FromSeconds(20)
            && State(await LifecycleAsync(root, "status")) == "stopped",
            "foreground shutdown completes within the drain budget without releasing the provider");
        try
        {
            using var interrupted = await hanging.WaitAsync(TimeSpan.FromSeconds(5));
            Check(!interrupted.IsSuccessStatusCode, "a cancelled HTTP query does not report success");
        }
        catch (HttpRequestException) { }
        try
        {
            using var unexpectedlyListening = await web.GetAsync("/status").WaitAsync(TimeSpan.FromSeconds(5));
            Check(false, "foreground stop also closes the HTTP listener");
        }
        catch (HttpRequestException) { }
    }

    private async Task CheckDaemonPollAllowsIdleAsync(string root)
    {
        await InitAsync(root, "openrouter", "exact");
        File.AppendAllText(new Project(root).ConfigPath, "\n\n[daemon]\nidle_seconds = 2\n");
        try
        {
            Check(State(await LifecycleAsync(root, "start")) == "running", "explicit start honors the background idle policy");
            var elapsed = Stopwatch.StartNew();
            do
            {
                if (State(await LifecycleAsync(root, "status")) == "stopped")
                    return;
                await Task.Delay(70);
            } while (elapsed.Elapsed < TimeSpan.FromSeconds(6));
            throw new InvalidOperationException("Lifecycle status kept an otherwise idle daemon awake.");
        }
        finally { await RunAsync(root, "daemon", "stop"); }
    }

    private Task<JsonElement> LifecycleAsync(string root, string action) =>
        CallAsync(root, true, "daemon", action, "--format", "json");

    private static string State(JsonElement lifecycle) => Text(lifecycle, "state");
}
