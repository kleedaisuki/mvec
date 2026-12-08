using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private readonly AdaptiveQueryPlanner algorithmPlanner = new();
    private readonly Lock algorithmMaintenance = new();
    private readonly CancellationTokenSource algorithmStop = new();
    private Task? auditWorker;
    private SqliteConnection? auditReader;
    private Task? ivfWorker;
    private PreparedIvf? preparedIvf;
    private long nextIvfSample;
    private long lastAlgorithmWrite;
    private int ivfBucketForecast;
    private long layoutEpoch;
    private volatile bool ivfAvailable;
    private volatile bool algorithmsStopping;

    public bool HasAlgorithmMaintenance => Volatile.Read(ref preparedIvf) is { } candidate
        && CanPrepareAlternative(candidate.Demand, candidate.Buckets, candidate.Preparation);

    private void MarkAlgorithmWrite() => Volatile.Write(ref lastAlgorithmWrite, Stopwatch.GetTimestamp());

    private long WriteSilence()
    {
        var written = Volatile.Read(ref lastAlgorithmWrite);
        return written == 0 ? long.MaxValue : Stopwatch.GetTimestamp() - written;
    }

    private SearchPlan ChoosePlan(string policy, int k, bool includeText)
    {
        switch (policy)
        {
            case "ann" when ivfAvailable:
                return new(SearchAlgorithm.Ivf, search.Probe, search.Candidates);
            case "hnsw":
                EnsureHnsw();
                return new(SearchAlgorithm.Hnsw, Effort: search.HnswEf);
            case "auto":
                return algorithmPlanner.Choose(k, includeText, CurrentAlgorithmEpoch);
            default:
                return SearchPlan.Exact;
        }
    }

    private SearchOptionsAvailable Available(long revision) => new(ivfAvailable, (revision & 1) == 0 && HnswReady(revision));
    private AlgorithmEpoch CurrentAlgorithmEpoch => new(Volatile.Read(ref layoutEpoch), HnswGeneration);

    private void ObserveAlgorithm(SearchKey key, long revision, long elapsed, long queue, SearchReply primary,
        RankFallback fallback)
    {
        if (algorithmsStopping)
            return;
        var hot = algorithmPlanner.Observe(key.Plan, key.Count, key.IncludeText, elapsed, queue, primary, fallback);
        if (hot && key.Plan == SearchPlan.Exact && primary.Mode == "exact")
            OfferIndexPreparation(new(key.Count, key.IncludeText));

        if (fallback == RankFallback.Unavailable)
            return;
        var available = Available(Volatile.Read(ref indexRevision));
        if (!available.Ivf && !available.Hnsw)
            return;
        var layout = CurrentAlgorithmEpoch;
        lock (algorithmMaintenance)
        {
            if (algorithmsStopping || auditWorker is { IsCompleted: false } || ivfWorker is { IsCompleted: false })
                return;
            if (algorithmPlanner.TryAudit(key.Count, key.IncludeText, key.Vector, key.Plan, available, layout,
                    elapsed, queue, WriteSilence()) is not { } audit)
                return;
            auditWorker = Task.Run(() => Audit(key, audit, revision, layout, primary, elapsed));
        }
    }

    private void Audit(SearchKey key, Calibration sample, long primaryRevision, AlgorithmEpoch layout,
        SearchReply primary, long primaryTime)
    {
        using var trace = TelemetryTrace.Start("algorithm_calibration", "search");
        var started = Stopwatch.GetTimestamp();
        long exactTime = 0, approxTime = 0;
        int found = 0, expected = 0, overlap = 0;
        var fallback = false;
        try
        {
            if (algorithmsStopping)
                return;
            var db = auditReader ??= OpenQueryReader(overflow: true);
            using var interrupt = algorithmStop.Token.UnsafeRegister(
                static state => SQLitePCL.raw.sqlite3_interrupt(((SqliteConnection)state!).Handle!), db);
            if (algorithmsStopping)
                return;
            using var tx = db.BeginTransaction(deferred: true);
            var view = ReadRankView(db, tx);
            if (view.Revision != primaryRevision || !Available(view.Revision).Includes(sample.Plan))
                return;

            // Snapshot quality uses one WAL transaction, including during write bursts. Obtain any graph
            // candidates first; the graph lease binds them to this SQLite snapshot at retrieval time.
            var approx = primary;
            approxTime = primaryTime;
            if (key.Plan != sample.Plan || primary.Mode != sample.Plan.Name)
            {
                var start = Stopwatch.GetTimestamp();
                approx = RankSnapshot(db, tx, view, key.Vector, key.Count, sample.Plan, key.IncludeText,
                    out _, out var disposition, out _, trace);
                if (disposition == RankFallback.Unavailable)
                    return;
                approxTime = Stopwatch.GetTimestamp() - start;
            }
            if (layout != CurrentAlgorithmEpoch)
                return;
            fallback = approx.Mode != sample.Plan.Name;
            var exact = primary;
            exactTime = primaryTime;
            if (primary.Mode != "exact")
            {
                var start = Stopwatch.GetTimestamp();
                exact = RankSnapshot(db, tx, view, key.Vector, key.Count, SearchPlan.Exact, key.IncludeText,
                    out _, out _, out _);
                exactTime = Stopwatch.GetTimestamp() - start;
            }
            var paths = new HashSet<string>(exact.Hits.Select(static h => h.Path), StringComparer.Ordinal);
            found = approx.Hits.Length;
            expected = exact.Hits.Length;
            overlap = approx.Hits.Count(h => paths.Contains(h.Path));
            if (trace is not null)
            {
                trace.SearchAlgorithm = approx.Mode;
                trace.Count("recall_files_matched", overlap);
                trace.Count("recall_files_expected", expected);
                trace.Count("recall_files_returned", found);
                if (fallback)
                    trace.Count("calibration_fell_back_to_exact", 1);
                if (sample.Plan.Algorithm == SearchAlgorithm.Hnsw)
                    trace.Count("calibration_hnsw_ef", sample.Plan.Effort);
                trace.Complete();
            }
        }
        catch (SqliteException)
        {
            trace?.Complete("calibration_unavailable");
        }
        finally
        {
            algorithmPlanner.Complete(sample, layout,
                exactTime, approxTime, found, expected, overlap, fallback, Stopwatch.GetTimestamp() - started);
        }
    }

    private bool CanPrepareAlternative(LayoutDemand demand, int buckets, long preparation = 0)
    {
        if (algorithmsStopping || ivfAvailable)
            return false;
        var revision = Volatile.Read(ref indexRevision);
        if ((revision & 1) != 0)
            return false;
        var graphReady = HnswReady(revision);
        return algorithmPlanner.CanPrepareAlternativeLayout(demand.Count, demand.IncludeText, CurrentAlgorithmEpoch,
            graphReady, HnswPreparationInProgress, buckets, preparation, WriteSilence());
    }

    private void OfferIndexPreparation(LayoutDemand demand)
    {
        if (!HnswReady(Volatile.Read(ref indexRevision)))
            EnsureHnsw();

        var now = Stopwatch.GetTimestamp();
        if (now < Volatile.Read(ref nextIvfSample) || Volatile.Read(ref preparedIvf) is not null
            || !CanPrepareAlternative(demand, Volatile.Read(ref ivfBucketForecast)))
            return;
        lock (algorithmMaintenance)
        {
            if (algorithmsStopping || ivfAvailable || preparedIvf is not null || ivfWorker is { IsCompleted: false }
                || auditWorker is { IsCompleted: false } || now < nextIvfSample)
                return;
            ivfWorker = Task.Run(() => PrepareIvf(demand));
        }
    }

    private void PrepareIvf(LayoutDemand demand)
    {
        using var trace = TelemetryTrace.Start("ivf_preparation", "search");
        var started = Stopwatch.GetTimestamp();
        try
        {
            if (!CanPrepareAlternative(demand, Volatile.Read(ref ivfBucketForecast)))
                return;
            using var db = Open();
            using var interrupt = algorithmStop.Token.UnsafeRegister(
                static state => SQLitePCL.raw.sqlite3_interrupt(((SqliteConnection)state!).Handle!), db);
            if (algorithmsStopping)
                return;
            using var cardinality = Sql(db, "SELECT count(*) FROM vectors");
            var size = (long)cardinality.ExecuteScalar()!;
            if (size < 256)
            {
                DeferIvfSampling();
                return;
            }
            // Bound vector dimensions × samples × centroids even on a large index.
            const long trainingBudget = 256L * 1024 * 1024;
            var bucketLimit = Math.Min(MaxBuckets, (int)Math.Sqrt(trainingBudget / (4L * embeddingDimensions)));
            var buckets = Math.Clamp((int)Math.Sqrt(size), 2, bucketLimit);
            Volatile.Write(ref ivfBucketForecast, buckets);
            if (!CanPrepareAlternative(demand, buckets))
                return;
            var sample = Math.Min(size, Math.Min(64L * buckets,
                Math.Min(16L * 1024 * 1024 / (4L * embeddingDimensions), trainingBudget / (embeddingDimensions * (long)buckets))));
            if (sample < 4L * buckets)
            {
                DeferIvfSampling();
                return;
            }
            DeferIvfSampling();
            using (var temp = Sql(db, "PRAGMA temp_store=MEMORY; CREATE TEMP TABLE vec1_sample(v BLOB NOT NULL)"))
                temp.ExecuteNonQuery();
            using (var collect = Sql(db, """
                WITH sample AS MATERIALIZED (SELECT rowid AS id FROM vectors ORDER BY random() LIMIT $sample)
                INSERT INTO temp.vec1_sample(v)
                SELECT e.vector FROM sample CROSS JOIN embeddings e ON e.id=sample.id
                """, null, ("$sample", sample)))
                if (collect.ExecuteNonQuery() < 4 * buckets)
                    return;
            if (!CanPrepareAlternative(demand, buckets, Stopwatch.GetTimestamp() - started))
                return;
            // This SELECT only reads temp storage, so training does not hold a WAL snapshot.
            var options = FormattableString.Invariant($$"""{"nbucket":{{buckets}},"distance":"cos","quantizer":"none","nthread":1}""");
            using var train = Sql(db, "SELECT vec1_train(v,$options) FROM temp.vec1_sample", null, ("$options", options));
            if (train.ExecuteScalar() is byte[] model && !algorithmsStopping)
            {
                Volatile.Write(ref preparedIvf, new(model, buckets, size, demand, Stopwatch.GetTimestamp() - started));
                trace?.Count("ivf_training_vectors", sample);
                trace?.Complete();
            }
        }
        catch (SqliteException ex)
        {
            if (algorithmsStopping)
                return;
            DeferIvfSampling();
            trace?.Complete("calibration_unavailable");
            Console.Error.WriteLine($"mvec: preparing optional IVF: {ex.Message}");
        }
    }

    private void DeferIvfSampling() => Volatile.Write(ref nextIvfSample, Stopwatch.GetTimestamp() + 30L * Stopwatch.Frequency);

    public void PublishPreparedIvf()
    {
        if (Volatile.Read(ref preparedIvf) is not { } candidate
            || !CanPrepareAlternative(candidate.Demand, candidate.Buckets, candidate.Preparation)
            || !ReferenceEquals(Interlocked.CompareExchange(ref preparedIvf, null, candidate), candidate))
            return;
        using var trace = TelemetryTrace.Start("ivf_publication");
        try
        {
            using var size = Sql(writer, "SELECT count(*) FROM vectors");
            var live = (long)size.ExecuteScalar()!;
            // A radically changed corpus will receive a new bounded sample instead of an obsolete model.
            if (live < candidate.Size / 2 || live > 2 * candidate.Size)
            {
                trace?.Complete("stale_sample");
                return;
            }
            using var tx = writer.BeginTransaction();
            using var rebuild = Sql(writer, "INSERT INTO vectors(cmd,arg) VALUES('rebuild',$model)", tx, ("$model", candidate.Model));
            rebuild.ExecuteNonQuery();
            SetMeta("mode", "ann", tx);
            CommitIndex(tx);
            PublishIvfLayout();
            trace?.Count("ivf_live_vectors", live);
            trace?.Complete();
            Console.Error.WriteLine($"mvec: published calibrated IVF candidate ({live} live vectors; {candidate.Buckets} buckets)");
        }
        catch (SqliteException ex)
        {
            trace?.Complete("publication_unavailable");
            Console.Error.WriteLine($"mvec: publishing optional IVF: {ex.Message}");
        }
    }

    private void PublishIvfLayout()
    {
        Interlocked.Increment(ref layoutEpoch);
        ivfAvailable = true;
    }

    private void StopAlgorithmMaintenance()
    {
        Task? audit, training;
        lock (algorithmMaintenance)
        {
            algorithmsStopping = true;
            audit = auditWorker;
            training = ivfWorker;
        }
        algorithmStop.Cancel();
        // Join both workers before disposing the graph, readers, or project write ownership.
        training?.GetAwaiter().GetResult();
        audit?.GetAwaiter().GetResult();
        auditReader?.Dispose();
        algorithmStop.Dispose();
    }

    private readonly record struct LayoutDemand(int Count, bool IncludeText);
    private sealed record PreparedIvf(byte[] Model, int Buckets, long Size, LayoutDemand Demand, long Preparation);
}
