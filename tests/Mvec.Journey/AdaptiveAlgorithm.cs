using System.Buffers.Binary;
using System.Diagnostics;
using Mvec;

internal sealed partial class Journey
{
    private async Task AdaptiveAlgorithmAsync(string root)
    {
        VerifyAlgorithmCalibration();
        await InitAsync(root, "openrouter", "ann");
        var path = new Project(root).ConfigPath;
        File.WriteAllText(path, File.ReadAllText(path).Replace("probe = 0.9", "probe = 0.10\ncandidates = 1",
            StringComparison.Ordinal));

        const string query = "Cluster-0 compiler search, with too many close paragraphs in one file";
        Write(root, "crowded.md", string.Join('\n', Enumerable.Range(0, 27)
            .Select(i => $"Cluster-0 compiler implementation paragraph {i}.".PadRight(117, 'x'))));
        for (var i = 1; i < 9; i++)
            Write(root, $"other-{i}.md", $"Cluster-{i} unrelated compiler path");
        await using var daemon = await StartDaemonAsync(root);

        var ivf = await SearchAsync(root, query, 6, "ann");
        var paths = Hits(ivf).Select(hit => Text(hit, "path")).ToArray();
        Check(Text(ivf, "mode") == "ann" && paths.Length == 6 && paths.Distinct().Count() == paths.Length
            && paths[0] == "crowded.md", "IVF expands both candidate budget and bucket coverage after file deduplication");
        var exact = await SearchAsync(root, query, 6, "exact");
        Check(Text(exact, "mode") == "exact" && ChunkAt(exact, "crowded.md") == ChunkAt(ivf, "crowded.md"),
            "explicit exact scans the trained index while ANN shares its indexed source text");
    }

    private static void VerifyAlgorithmCalibration()
    {
        var shape = new SearchOptionsAvailable(Ivf: false, Hnsw: true);
        var epoch = new AlgorithmEpoch(0, 1);
        var exactCost = Stopwatch.Frequency / 20;
        var now = Stopwatch.Frequency;
        var planner = new AdaptiveQueryPlanner(() => now);
        var exact = new SearchReply("exact", []);
        var approximate = new SearchReply("hnsw", []);
        Span<byte> vector = stackalloc byte[8];

        var promoted = SearchPlan.Exact;
        Calibration lastTrial = default;
        for (var n = 0; n < 800; n++)
        {
            now += Stopwatch.Frequency / 20;
            // Deliberately replay a tiny warmup ring during the first part of the trace.
            BinaryPrimitives.WriteInt64LittleEndian(vector, n < 160 ? n % 4 : n);
            planner.Observe(SearchPlan.Exact, 10, true, exactCost, 0, exact, shape);
            if (planner.TryAudit(10, true, vector, SearchPlan.Exact, shape, epoch) is { } sample)
            {
                lastTrial = sample;
                var elapsed = exactCost / 20 + exactCost * sample.Plan.Effort / 10000;
                planner.Complete(sample, shape, epoch, exactCost, elapsed, 10, 10,
                    sample.Plan.Effort >= 2048 || n < 160 ? 10 : 5, fallback: false, elapsed);
            }
            promoted = planner.Choose(10, true, shape, epoch);
            if (n < 160)
                Check(promoted.Algorithm == SearchAlgorithm.Exact, "repeated query vectors cannot qualify an approximation");
            else if (promoted.Algorithm == SearchAlgorithm.Hnsw)
                break;
        }
        Check(promoted.Algorithm == SearchAlgorithm.Hnsw && promoted.Effort >= 2048,
            "an expensive exact path admits wider HNSW trials and promotes only with distinct validation evidence");
        for (var i = 0; i < 7; i++)
            planner.Observe(promoted, 10, true, exactCost, exactCost, approximate, shape);
        Check(planner.Choose(10, true, shape, epoch).Algorithm == SearchAlgorithm.Exact,
            "foreground queue and service regression revoke a serial canary winner");
        now += 121L * Stopwatch.Frequency;
        planner.Complete(lastTrial with { Query = ulong.MaxValue }, shape, epoch, exactCost, exactCost / 20,
            10, 10, 10, fallback: false, exactCost / 20);
        Check(planner.Choose(10, true, shape, epoch).Algorithm == SearchAlgorithm.Exact,
            "one completed comparison does not promote an expired independent cohort");

        planner = new AdaptiveQueryPlanner(() => now);
        for (var n = 0; n < 300; n++)
        {
            now += Stopwatch.Frequency / 20;
            BinaryPrimitives.WriteInt64LittleEndian(vector, n);
            planner.Observe(SearchPlan.Exact, 10, true, exactCost, 0, exact, shape);
            if (planner.TryAudit(10, true, vector, SearchPlan.Exact, shape, epoch) is { } sample)
            {
                var elapsed = exactCost / 10 + exactCost * sample.Plan.Effort / 4_500;
                planner.Complete(sample, shape, epoch, exactCost, elapsed, 10, 10,
                    sample.Plan.Effort >= 1024 ? 10 : 9, fallback: false, elapsed);
            }
        }
        var winner = planner.Choose(10, true, shape, epoch);
        Check(winner.Algorithm == SearchAlgorithm.Hnsw && winner.Effort < 1024,
            "a large measured speedup can justify approximate results over a slower perfect search");

        planner = new AdaptiveQueryPlanner(() => now);
        for (var n = 0; n < 1200; n++)
        {
            now += Stopwatch.Frequency / 20;
            BinaryPrimitives.WriteInt64LittleEndian(vector, n);
            planner.Observe(SearchPlan.Exact, 10, true, exactCost, 0, exact, shape);
            if (planner.TryAudit(10, true, vector, SearchPlan.Exact, shape, epoch) is not { } sample)
                continue;
            Check(sample.Plan.Effort <= 576, "a measured expensive graph rejects wider points before running them");
            var elapsed = 2 * exactCost / 5 + exactCost * sample.Plan.Effort / 600;
            planner.Complete(sample, shape, epoch, exactCost, elapsed, 10, 10, 9, fallback: false, elapsed);
        }
        Check(planner.Choose(10, true, shape, epoch).Algorithm == SearchAlgorithm.Exact,
            "exact remains chosen when no measured graph point provides sufficient quality and speed");
    }
}
