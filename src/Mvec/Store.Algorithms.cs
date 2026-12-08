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
    private long firstAutoBuild;
    private long layoutEpoch;
    private volatile bool ivfAvailable;
    private volatile bool algorithmsStopping;

    public bool HasAlgorithmMaintenance => Volatile.Read(ref preparedIvf) is not null;

    private SearchPlan ChoosePlan(string policy, int k, bool includeText)
    {
        switch (policy)
        {
            case "ann" when ivfAvailable:
                return new(SearchAlgorithm.Ivf, search.Probe, search.Candidates);
            case "hnsw":
                EnsureHnsw();
                return HnswReady(Volatile.Read(ref indexRevision))
                    ? new(SearchAlgorithm.Hnsw, Effort: search.HnswEf) : SearchPlan.Exact;
            case "auto":
                return algorithmPlanner.Choose(k, includeText, Available(Volatile.Read(ref indexRevision)), CurrentAlgorithmEpoch);
            default:
                return SearchPlan.Exact;
        }
    }

    private SearchOptionsAvailable Available(long revision) => new(ivfAvailable, (revision & 1) == 0 && HnswReady(revision));
    private AlgorithmEpoch CurrentAlgorithmEpoch => new(Volatile.Read(ref layoutEpoch), HnswGeneration);

    private void ObserveAlgorithm(SearchKey key, long revision, long elapsed, long queue, SearchReply primary)
    {
        if (algorithmsStopping)
            return;
        var observed = Volatile.Read(ref indexRevision);
        var available = Available(observed);
        var hot = algorithmPlanner.Observe(key.Plan, key.Count, key.IncludeText, elapsed, queue, primary, available);
        if (hot)
            OfferIndexPreparation(primary.Mode == "exact");

        if (!available.Ivf && !available.Hnsw)
            return;
        var layout = CurrentAlgorithmEpoch;
        lock (algorithmMaintenance)
        {
            if (algorithmsStopping || auditWorker is { IsCompleted: false })
                return;
            if (algorithmPlanner.TryAudit(key.Count, key.IncludeText, key.Vector, key.Plan, available, layout) is not { } audit)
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
            var revision = Volatile.Read(ref indexRevision);
            using var tx = db.BeginTransaction(deferred: true);
            var trained = Meta(db, "mode", tx) == "ann";
            if ((revision & 1) != 0 || revision != Volatile.Read(ref indexRevision) || !Available(revision).Includes(sample.Plan))
                return;

            // Snapshot quality uses one WAL transaction, including during write bursts. Obtain any graph
            // candidates first; the graph lease binds them to this SQLite snapshot at retrieval time.
            var approx = primary;
            approxTime = primaryTime;
            if (primaryRevision != revision || key.Plan != sample.Plan || primary.Mode != sample.Plan.Name)
            {
                var start = Stopwatch.GetTimestamp();
                approx = RankSnapshot(db, tx, revision, trained, key.Vector, key.Count, sample.Plan, key.IncludeText, out _, trace);
                approxTime = Stopwatch.GetTimestamp() - start;
            }
            if (layout != CurrentAlgorithmEpoch)
                return;
            fallback = approx.Mode != sample.Plan.Name;
            var exact = primary;
            exactTime = primaryTime;
            if (primaryRevision != revision || primary.Mode != "exact")
            {
                var start = Stopwatch.GetTimestamp();
                exact = RankSnapshot(db, tx, revision, trained, key.Vector, key.Count, SearchPlan.Exact, key.IncludeText, out _);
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
            algorithmPlanner.Complete(sample, Available(Volatile.Read(ref indexRevision)), layout,
                exactTime, approxTime, found, expected, overlap, fallback, Stopwatch.GetTimestamp() - started);
        }
    }

    private void OfferIndexPreparation(bool stillScanningExactly)
    {
        var now = Stopwatch.GetTimestamp();
        if (Interlocked.CompareExchange(ref firstAutoBuild, now, 0) == 0)
            EnsureHnsw();
        else if (!HnswReady(Volatile.Read(ref indexRevision)))
            EnsureHnsw();

        // Give the graph admission its own window before considering a second durable layout.
        // IVF preparation stays off the search lanes and only one sample can exist at a time.
        if (!stillScanningExactly || ivfAvailable || now - Volatile.Read(ref firstAutoBuild) < Stopwatch.Frequency * 2
            || !algorithmPlanner.CanPrepareAlternativeLayout()
            || now < Volatile.Read(ref nextIvfSample))
            return;
        lock (algorithmMaintenance)
        {
            if (algorithmsStopping || ivfAvailable || preparedIvf is not null || ivfWorker is { IsCompleted: false }
                || now < nextIvfSample)
                return;
            Volatile.Write(ref nextIvfSample, now + Stopwatch.Frequency * 30);
            ivfWorker = Task.Run(PrepareIvf);
        }
    }

    private void PrepareIvf()
    {
        using var trace = TelemetryTrace.Start("ivf_preparation", "search");
        try
        {
            if (algorithmsStopping || ivfAvailable)
                return;
            using var db = Open();
            using var interrupt = algorithmStop.Token.UnsafeRegister(
                static state => SQLitePCL.raw.sqlite3_interrupt(((SqliteConnection)state!).Handle!), db);
            if (algorithmsStopping)
                return;
            using var cardinality = Sql(db, "SELECT count(*) FROM vectors");
            var size = (long)cardinality.ExecuteScalar()!;
            if (size < 256)
                return;
            // Bound vector dimensions × samples × centroids even on a large index.
            const long trainingBudget = 256L * 1024 * 1024;
            var bucketLimit = Math.Min(MaxBuckets, (int)Math.Sqrt(trainingBudget / (4L * embeddingDimensions)));
            var buckets = Math.Clamp((int)Math.Sqrt(size), 2, bucketLimit);
            var sample = Math.Min(size, Math.Min(64L * buckets,
                Math.Min(16L * 1024 * 1024 / (4L * embeddingDimensions), trainingBudget / (embeddingDimensions * (long)buckets))));
            if (sample < 4L * buckets)
                return;
            using (var temp = Sql(db, "PRAGMA temp_store=MEMORY; CREATE TEMP TABLE vec1_sample(v BLOB NOT NULL)"))
                temp.ExecuteNonQuery();
            using (var collect = Sql(db, """
                WITH sample AS MATERIALIZED (SELECT rowid AS id FROM vectors ORDER BY random() LIMIT $sample)
                INSERT INTO temp.vec1_sample(v)
                SELECT e.vector FROM sample CROSS JOIN embeddings e ON e.id=sample.id
                """, null, ("$sample", sample)))
                if (collect.ExecuteNonQuery() < 4 * buckets)
                    return;
            if (algorithmsStopping)
                return;
            // This SELECT only reads temp storage, so training does not hold a WAL snapshot.
            var options = FormattableString.Invariant($$"""{"nbucket":{{buckets}},"distance":"cos","quantizer":"none","nthread":1}""");
            using var train = Sql(db, "SELECT vec1_train(v,$options) FROM temp.vec1_sample", null, ("$options", options));
            if (train.ExecuteScalar() is byte[] model && !algorithmsStopping)
            {
                Volatile.Write(ref preparedIvf, new(model, buckets, size));
                trace?.Count("ivf_training_vectors", sample);
                trace?.Complete();
            }
        }
        catch (SqliteException ex)
        {
            if (algorithmsStopping)
                return;
            trace?.Complete("calibration_unavailable");
            Console.Error.WriteLine($"mvec: preparing optional IVF: {ex.Message}");
        }
    }

    private bool PublishPreparedIvf()
    {
        if (ivfAvailable || Interlocked.Exchange(ref preparedIvf, null) is not { } candidate)
            return false;
        using var size = Sql(writer, "SELECT count(*) FROM vectors");
        var live = (long)size.ExecuteScalar()!;
        // A radically changed corpus will receive a new bounded sample instead of an obsolete model.
        if (live < candidate.Size / 2 || live > 2 * candidate.Size)
            return false;
        try
        {
            using var tx = writer.BeginTransaction();
            using var rebuild = Sql(writer, "INSERT INTO vectors(cmd,arg) VALUES('rebuild',$model)", tx, ("$model", candidate.Model));
            rebuild.ExecuteNonQuery();
            SetMeta("mode", "ann", tx);
            CommitIndex(tx);
            PublishIvfLayout();
            Console.Error.WriteLine($"mvec: published calibrated IVF candidate ({live} live vectors; {candidate.Buckets} buckets)");
            return true;
        }
        catch (SqliteException ex)
        {
            Console.Error.WriteLine($"mvec: publishing optional IVF: {ex.Message}");
            return false;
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

    private sealed record PreparedIvf(byte[] Model, int Buckets, long Size);
}
