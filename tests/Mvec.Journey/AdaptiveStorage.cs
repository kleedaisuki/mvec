using Mvec;

internal sealed partial class Journey
{
    private async Task AdaptiveStorageAsync(string root)
    {
        await InitAsync(root, "openrouter", "exact", queryCacheEntries: 0);
        const string file = "policy.md";
        const string cold = "Storage starts with a consistent index of the baseline document.";
        const string measured = "STORAGE_SAMPLE A measured edit establishes the provider latency.";
        const string blocked = "STORAGE_HELD The newest document must wait on the writer.";
        Write(root, file, cold);
        var project = new Project(root);
        var directory = Path.Join(project.State, "trace");
        await using var daemon = await StartTracedDaemonAsync();
        Check(ChunkAt(await ReadAsync("auto"), file) == cold, "automatic storage waits for startup reconciliation");
        await CheckQuickEditAsync();

        await using (var probe = Hold("STORAGE_SAMPLE"))
        {
            Write(root, file, measured);
            await WaitAsync(root, "storage calibration edit observed", HasPending);
            var refresh = ReadAsync("fresh");
            try
            {
                await probe.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(350);
            }
            finally { probe.Release(); }
            Check(ChunkAt(await refresh, file) == measured, "calibration refresh publishes its edit");
        }

        // Record overlapping demand rather than spending the next request's budget at the process launcher.
        await Task.WhenAll(Enumerable.Range(0, 12).Select(i => ReadAsync("auto", i)));
        await using var hold = Hold("STORAGE_HELD");
        Write(root, file, blocked);
        await WaitAsync(root, "storage policy edit observed", HasPending);
        var fresh = ReadAsync("fresh");
        try
        {
            await hold.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
            var automatic = await ReadAsync("auto").WaitAsync(TimeSpan.FromSeconds(1));
            Check(ChunkAt(automatic, file) == measured && !fresh.IsCompleted,
                "warm storage auto serves the committed snapshot during measured writer pressure");

            await Task.Delay(1_600);
            var agedAutomatic = await ReadAsync("auto").WaitAsync(TimeSpan.FromSeconds(1));
            var snapshot = await ReadAsync("snapshot").WaitAsync(TimeSpan.FromSeconds(1));
            Check(ChunkAt(agedAutomatic, file) == measured && ChunkAt(snapshot, file) == measured && !fresh.IsCompleted,
                "an overdue automatic freshness attempt falls back while explicit fresh waits");
        }
        finally { hold.Release(); }
        Check(ChunkAt(await fresh, file) == blocked, "explicit fresh always waits for the current edit");
        Check(ChunkAt(await ReadAsync("auto"), file) == blocked, "auto sees the completed refresh after falling back");
        await CheckSupersededAgeAsync();

        var expired = Directory.GetFiles(directory, "*.jsonl").SelectMany(ReadTrace).Select(Parse)
            .Where(item => Text(item, "event") == "daemon" && item.TryGetProperty("counts", out var counts)
                && counts.TryGetProperty("storage_fresh_deadline_expired", out var expiry) && expiry.GetInt64() == 1)
            .ToArray();
        Check(expired.Count(item => item.GetProperty("counts").TryGetProperty("storage_pending_age_at_snapshot_us", out var age)
            && age.GetInt64() >= 1_500_000) >= 2
            && expired.All(item => Text(item, "storage_policy") == "snapshot"
            && Count(item.GetProperty("counts"), "storage_refresh_budget_us") is > 0 and <= 18_000
            && Count(item.GetProperty("phases_us"), "storage_fresh_attempt") > 0),
            "expired deadlines and age survive a superseding edit without extending the automatic wait budget");
        await AdaptiveReaderAdmissionAsync(Path.Join(Path.GetDirectoryName(root)!, "lanes"));

        async Task<DaemonProcess> StartTracedDaemonAsync()
        {
            traceProject = root;
            traceDirectory = directory;
            try { return await StartDaemonAsync(root); }
            finally
            {
                traceProject = null;
                traceDirectory = null;
            }
        }

        static IEnumerable<string> ReadTrace(string path)
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
                yield return line;
        }

        async Task CheckQuickEditAsync()
        {
            for (var attempt = 0; attempt < 4; attempt++)
            {
                Write(root, file, "A short alternate text leaves the first embedding in history.");
                await WaitAsync(root, "alternate storage edit observed", HasPending);
                await ReadAsync("fresh");
                Write(root, file, cold);
                await WaitAsync(root, "cached storage edit observed", HasPending);
                if (ChunkAt(await ReadAsync("auto"), file) == cold)
                    return;
                await ReadAsync("fresh");
            }
            throw new InvalidOperationException("automatic storage should wait for a quick cached edit");
        }

        async Task<System.Text.Json.JsonElement> ReadAsync(string consistency, int request = -1)
        {
            var reply = await Ipc.CallAsync(project, new Request("search", $"Find storage policy example {request}",
                TopK: 1, Mode: "exact", Consistency: consistency), CancellationToken.None);
            Check(reply.Ok, $"storage {consistency} query succeeded: {reply.Error?.Message}");
            return reply.Result!.Value;
        }

        async Task CheckSupersededAgeAsync()
        {
            const string first = "STORAGE_SUPERSEDED First saved version becomes obsolete before publishing.";
            const string final = "STORAGE_RETRY_HELD Latest saved version follows the superseded input.";
            await using var oldGate = Hold("STORAGE_SUPERSEDED");
            await using var newGate = Hold("STORAGE_RETRY_HELD");
            Write(root, file, first);
            await WaitAsync(root, "first superseded edit observed", HasPending);
            var oldRead = ReadAsync("fresh");
            try
            {
                await oldGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                await Task.Delay(1_600);
                Write(root, file, final);
                await WaitAsync(root, "replacement edit observed", HasPending);
                var newRead = ReadAsync("fresh");
                oldGate.Release();
                await newGate.Arrived.Task.WaitAsync(TimeSpan.FromSeconds(10));
                var automatic = await ReadAsync("auto").WaitAsync(TimeSpan.FromSeconds(1));
                Check(ChunkAt(automatic, file) == blocked && !newRead.IsCompleted,
                    "the automatic deadline leaves the superseding refresh active");
                newGate.Release();
                Check(ChunkAt(await newRead, file) == final && ChunkAt(await ReadAsync("auto"), file) == final,
                    "the retained refresh publishes the replacement version for fresh and subsequent automatic reads");
            }
            finally
            {
                oldGate.Release();
                newGate.Release();
                await oldRead;
            }
        }
    }

    private async Task AdaptiveReaderAdmissionAsync(string root)
    {
        if (Environment.ProcessorCount < 2)
            return;

        await InitAsync(root, "openrouter", "exact");
        var project = new Project(root);
        File.WriteAllText(project.ConfigPath, File.ReadAllText(project.ConfigPath)
            .Replace("[search]", "[search]\nreader_parallelism = 1", StringComparison.Ordinal));
        for (var file = 0; file < 96; file++)
            Write(root, $"lane-{file:D3}.txt", string.Join('\n', Enumerable.Range(0, 24)
                .Select(line => $"Reader admission fixture file {file:D3}, independent code vector {line:D2}. {new string('x', 64)}")));

        var directory = Path.Join(project.State, "trace");
        traceProject = root;
        traceDirectory = directory;
        try
        {
            await using var daemon = await StartDaemonAsync(root);
            await SendAsync("fresh", "Initialize reader admission workload", 1);
            for (var burst = 0; burst < 5; burst++)
            {
                var query = $"Sustained reader demand {burst}";
                await Task.WhenAll(Enumerable.Range(1, 24).Select(k => SendAsync("auto", query, k)));
            }
            await Task.WhenAll(Enumerable.Range(1, 16).Select(k => SendAsync("snapshot", "Fixed readers still honor the hint", k)));
        }
        finally
        {
            traceProject = null;
            traceDirectory = null;
        }

        var events = Directory.GetFiles(directory, "*.jsonl").SelectMany(File.ReadLines).Select(Parse)
            .Where(item => Text(item, "event") == "daemon" && Text(item, "method") == "search")
            .Where(item => item.TryGetProperty("counts", out var counts) && counts.TryGetProperty("storage_reader_limit", out _))
            .ToArray();
        var auto = events.Where(item => item.TryGetProperty("storage_tier", out _)).ToArray();
        var fixedReads = events.Where(item => !item.TryGetProperty("storage_tier", out _)).ToArray();
        Check(auto.Any(item => Count(item.GetProperty("counts"), "storage_reader_limit") > 1),
            "automatic reader admission can increase an underprovisioned hint during sustained IPC bursts");
        Check(fixedReads.Length >= 16 && fixedReads.All(item => Count(item.GetProperty("counts"), "storage_reader_limit") == 1
            && Count(item.GetProperty("counts"), "storage_readers_active") == 1),
            "explicit storage retains the configured single reader even after auto expands");

        async Task SendAsync(string consistency, string query, int k)
        {
            var reply = await Ipc.CallAsync(project, new Request("search", query,
                TopK: k, Mode: "exact", Consistency: consistency), CancellationToken.None);
            Check(reply.Ok && Hits(reply.Result!.Value).Length == k,
                $"reader admission serves a complete top-{k} result: {reply.Error?.Message}");
        }
    }
}
