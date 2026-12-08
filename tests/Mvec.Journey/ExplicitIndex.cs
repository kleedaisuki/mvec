using Mvec;

internal sealed partial class Journey
{
    private async Task ExplicitIndexAsync(string root)
    {
        const string cold = "EXPLICIT_INDEX_COLD Committed during the first index command.";
        const string warm = "EXPLICIT_INDEX_WARM Saved after the first index command.";
        const string retry = "An explicit index request retries this transient embedding failure.";
        await InitAsync(root, "openrouter", "exact", reconcileSeconds: 86400);
        var project = new Project(root);
        var config = File.ReadAllText(project.ConfigPath);
        File.WriteAllText(project.ConfigPath, config.Replace("[search]",
            "[search]\nconsistency = \"snapshot\"", StringComparison.Ordinal));
        File.AppendAllText(project.ConfigPath, "\n\n[daemon]\nidle_seconds = 0\n");
        Write(root, "cold.md", cold);
        var queriesBefore = queried.Values.Sum();
        Check(State(await LifecycleAsync(root, "status")) == "stopped",
            "explicit indexing can activate a stopped daemon");

        try
        {
            long pid;
            await using (var coldBatch = Hold("EXPLICIT_INDEX_COLD"))
            {
                var first = CallAsync(root, true, "--project", root, "index", "--format", "json");
                var second = CallAsync(root, true, "index", "--project", root);
                try
                {
                    await coldBatch.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
                    var pending = await CallAsync(root, true, "status");
                    pid = Count(await LifecycleAsync(root, "status"), "pid");
                    Check(Busy(pending) && Count(pending, "files") == 0
                        && !first.IsCompleted && !second.IsCompleted,
                        "explicit index callers wait while the cold document embedding is blocked");
                }
                finally { coldBatch.Release(); }

                var results = await Task.WhenAll(first, second);
                Check(results.All(result => result.GetProperty("initial_scan_complete").GetBoolean() && Count(result, "files") == 1
                    && Count(result, "chunks") == 1 && Count(result, "vectors") == 1)
                    && indexed[cold] == 1, "concurrent index commands share the writer and report committed data");
            }

            var unchanged = await CallAsync(root, true, "index");
            Check(Count(unchanged, "files") == 1 && indexed[cold] == 1,
                "re-running the incremental reconciliation reuses unchanged vectors");

            await using (var warmBatch = Hold("EXPLICIT_INDEX_WARM"))
            {
                Write(root, "warm.md", warm);
                var pending = await WaitAsync(root, "explicit index edit queued", HasPending);
                Check(!Busy(pending) && Count(pending, "files") == 1
                    && !warmBatch.Arrived.Task.IsCompleted, "status leaves a watched change pending");

                var updating = CallAsync(root, true, "index");
                try
                {
                    await warmBatch.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(8));
                    var during = await CallAsync(root, true, "status");
                    Check(Busy(during) && Count(during, "files") == 1 && !updating.IsCompleted,
                        "explicit index waits for a new commit even with a warm snapshot-default workspace");
                }
                finally { warmBatch.Release(); }

                var updated = await updating;
                Check(Complete(updated) && Count(updated, "files") == 2 && indexed[warm] == 1,
                    "the successful index response reflects newly committed files");
            }

            Write(root, "retry.md", retry);
            Check(failNextDocument.TryAdd(retry, 0), "inject a one-shot explicit index failure");
            var failed = await RunAsync(root, "index", "--format", "json");
            Check(failed.Exit != 0 && Text(Parse(failed.Out).GetProperty("error"), "code") == "indexing_failed",
                "explicit index surfaces provider failure in its exit status and JSON error");
            Check(Count(await CallAsync(root, true, "status"), "files") == 2,
                "a failed document batch preserves earlier commits");
            var recovered = await CallAsync(root, true, "index");
            Check(Count(recovered, "files") == 3 && indexed[retry] == 2, "explicit retry publishes the failed file");

            File.Delete(Path.Join(root, "cold.md"));
            var deleted = await CallAsync(root, true, "index");
            Check(Count(deleted, "files") == 2 && Count(deleted, "vectors") == 2
                && indexed[warm] == 1 && indexed[retry] == 2,
                "explicit index reconciles deletion without embedding surviving files again");
            var terminal = await RunAsync(root, "index", "--format", "text");
            Check(terminal.Exit == 0 && terminal.Out.Contains("2 files", StringComparison.Ordinal),
                "explicit index exposes its totals in terminal format");
            Check(Count(await LifecycleAsync(root, "status"), "pid") == pid
                && queried.Values.Sum() == queriesBefore,
                "index commands retain the daemon and issue zero query embeddings");
        }
        finally
        {
            Check(State(await LifecycleAsync(root, "stop")) == "stopped", "explicit index test shuts down its daemon");
        }
    }
}
