using Mvec;

internal sealed partial class Journey
{
    private async Task ForegroundFlushAsync(string root)
    {
        const string pending = "FOREGROUNDFLUSH Persist a saved document without a preceding search.";
        await InitAsync(root, "openrouter", "exact");
        using var stop = new CancellationTokenSource();
        var daemon = Daemon.RunAsync(new Project(root), stop.Token);
        try
        {
            var before = await CallAsync(root, true, "status");
            Check(!Complete(before) && Count(before, "files") == 0,
                "foreground startup leaves the first reconciliation pending");
            Write(root, "pending.md", pending);
            await WaitAsync(root, "foreground edit queued", HasPending);
            Check(!indexed.ContainsKey(pending), "status leaves a foreground edit pending until cancellation");
        }
        finally
        {
            await stop.CancelAsync();
            await daemon.WaitAsync(TimeSpan.FromSeconds(15));
        }

        await using var reopened = await StartDaemonAsync(root);
        var after = await CallAsync(root, true, "status");
        Check(!Complete(after) && Count(after, "files") == 1 && indexed[pending] == 1,
            "graceful foreground cancellation persists pending documents before reopening");
    }
}
