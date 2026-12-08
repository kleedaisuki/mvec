using System.Buffers.Binary;
using System.Diagnostics;
using System.Security.Cryptography;

namespace Mvec;

internal enum SearchAlgorithm : byte { Exact, Ivf, Hnsw }

internal readonly record struct SearchPlan(SearchAlgorithm Algorithm, double Probe = 0, int Candidates = 0, int Effort = 0)
{
    public static SearchPlan Exact => default;
    public string Name => Algorithm switch
    {
        SearchAlgorithm.Ivf => "ann",
        SearchAlgorithm.Hnsw => "hnsw",
        _ => "exact"
    };
}

internal readonly record struct SearchOptionsAvailable(bool Ivf, bool Hnsw)
{
    public bool Includes(SearchPlan plan) => plan.Algorithm switch
    {
        SearchAlgorithm.Ivf => Ivf,
        SearchAlgorithm.Hnsw => Hnsw,
        _ => true
    };
}

internal readonly record struct Calibration(int Profile, SearchPlan Plan, long EstimatedCost, ulong Query);
internal readonly record struct AlgorithmEpoch(long Ivf, long Graph);

internal sealed class AdaptiveQueryPlanner(Func<long>? clock = null)
{
    private const int ScoutPairs = 6;
    private const int PromotionPairs = 24;
    private const int ValidationPairs = 10;
    private const int EvidenceLimit = 64;
    private const double MeanMissPrice = 10;
    private const double SevereMissPrice = 3;
    private const double UnderfillPrice = 5;
    private const int FirstWideHnsw = 5;
    private const int HnswEnd = 9;
    private static readonly long AuditInterval = Stopwatch.Frequency / 25;
    private static readonly long AttemptInterval = Stopwatch.Frequency / 200;
    private static readonly long BurstCredit = Stopwatch.Frequency;
    private static readonly long BuildAdmission = Stopwatch.Frequency / 30;
    private static readonly long EvidenceLifetime = 120L * Stopwatch.Frequency;
    private static readonly SearchPlan[] Plans =
    [
        new(SearchAlgorithm.Hnsw, Effort: 72),
        new(SearchAlgorithm.Hnsw, Effort: 144),
        new(SearchAlgorithm.Hnsw, Effort: 288),
        new(SearchAlgorithm.Hnsw, Effort: 384),
        new(SearchAlgorithm.Hnsw, Effort: 576),
        new(SearchAlgorithm.Hnsw, Effort: 1024),
        new(SearchAlgorithm.Hnsw, Effort: 2048),
        new(SearchAlgorithm.Hnsw, Effort: 4096),
        new(SearchAlgorithm.Hnsw, Effort: 8192),
        new(SearchAlgorithm.Ivf, .10, 4),
        new(SearchAlgorithm.Ivf, .25, 8),
        new(SearchAlgorithm.Ivf, .45, 12),
        new(SearchAlgorithm.Ivf, .70, 16)
    ];

    private readonly Lock gate = new();
    private readonly Profile?[] profiles = new Profile[200];
    private long exactWork;
    private long lastSignal;
    private long lastAudit;
    private long lastAttempt;
    private long credit;
    private int consecutiveScans;
    private bool auditPending;
    private AlgorithmEpoch layout;
    private long Now() => clock?.Invoke() ?? Stopwatch.GetTimestamp();

    public SearchPlan Choose(int k, bool includeText, SearchOptionsAvailable available, AlgorithmEpoch epoch)
    {
        lock (gate)
        {
            RefreshLayout(epoch);
            var profile = profiles[Key(k, includeText)];
            if (profile is null || !available.Includes(profile.Selected))
                return SearchPlan.Exact;
            if (profile.Selected != SearchPlan.Exact)
            {
                var index = Array.IndexOf(Plans, profile.Selected);
                if (profile.Evidence[index].Expired(Now()))
                {
                    profile.Evidence[index] = new();
                    profile.Selected = SearchPlan.Exact;
                }
            }
            return profile.Selected;
        }
    }

    public bool Observe(SearchPlan plan, int k, bool includeText, long elapsed, long queue,
        SearchReply reply, SearchOptionsAvailable available)
    {
        var now = Now();
        lock (gate)
        {
            // An idle project cannot pay for an index with work from a previous session.
            if (now - lastSignal > 10 * Stopwatch.Frequency)
            {
                exactWork = 0;
                consecutiveScans = 0;
                credit = 0;
            }
            lastSignal = now;
            credit = Math.Min(BurstCredit, credit + Math.Max(1, elapsed / 8));
            var profile = profiles[Key(k, includeText)] ??= new();
            if (reply.Mode == "exact")
            {
                if (plan == SearchPlan.Exact)
                {
                    profile.Exact.Add(elapsed);
                    profile.ExactServing.Add(elapsed + queue);
                    profile.LastExact = now;
                }
                exactWork = Math.Min(BurstCredit, exactWork + elapsed);
                consecutiveScans = Math.Min(64, consecutiveScans + 1);
                if (plan != SearchPlan.Exact)
                    profile.Selected = SearchPlan.Exact;
            }
            else if (reply.Mode == plan.Name)
            {
                var index = Array.IndexOf(Plans, plan);
                if (index >= 0)
                {
                    var evidence = profile.Evidence[index];
                    evidence.ServingCost.Add(elapsed + queue);
                    evidence.LastServe = now;
                    if (evidence.ServingCost.Count >= ScoutPairs && plan == profile.Selected)
                        Select(profile, available, now);
                }
            }
            return consecutiveScans >= 4 && exactWork >= BuildAdmission;
        }
    }

    public bool CanPrepareAlternativeLayout()
    {
        lock (gate)
            return consecutiveScans >= 8 && exactWork >= Stopwatch.Frequency / 4;
    }

    public Calibration? TryAudit(int k, bool includeText, ReadOnlySpan<byte> vector, SearchPlan primary,
        SearchOptionsAvailable available, AlgorithmEpoch epoch)
    {
        var now = Now();
        lock (gate)
        {
            RefreshLayout(epoch);
            if (layout != epoch)
                return null;
            var key = Key(k, includeText);
            var profile = profiles[key];
            if (profile is null || profile.Exact.Count == 0 || auditPending || now - lastAudit < AuditInterval
                || now - lastAttempt < AttemptInterval)
                return null;

            lastAttempt = now;
            Span<byte> digest = stackalloc byte[32];
            SHA256.HashData(vector, digest);
            var query = BinaryPrimitives.ReadUInt64LittleEndian(digest);
            var chosen = Trial(profile, available, query, now);
            if (chosen < 0)
                return null;
            var target = Plans[chosen];
            var estimatedCost = CostForecast(profile, chosen);
            if (primary != SearchPlan.Exact)
                estimatedCost += profile.Exact.Estimate;
            if (credit < estimatedCost)
                return null;
            credit -= estimatedCost;
            auditPending = true;
            lastAudit = now;
            profile.NextTrial = (chosen + 1) % Plans.Length;
            return new(key, target, estimatedCost, query);
        }
    }

    public void Complete(Calibration calibration, SearchOptionsAvailable available, AlgorithmEpoch epoch, long exact, long approximate,
        int found, int expected, int overlap, bool fallback, long elapsed)
    {
        lock (gate)
        {
            auditPending = false;
            credit = Math.Clamp(credit + calibration.EstimatedCost - elapsed, -BurstCredit, BurstCredit);
            if (layout != epoch || expected == 0 || profiles[calibration.Profile] is not { } profile)
                return;
            profile.ExactPaired.Add(exact);
            var index = Array.IndexOf(Plans, calibration.Plan);
            var now = Now();
            if (profile.Evidence[index].Expired(now))
                profile.Evidence[index] = new();
            profile.Evidence[index].Add(calibration.Query, found, expected, overlap, fallback, approximate, now);
            Select(profile, available, now);
        }
    }

    private void RefreshLayout(AlgorithmEpoch epoch)
    {
        if (epoch.Ivf > layout.Ivf)
        {
            layout = layout with { Ivf = epoch.Ivf };
            foreach (var profile in profiles)
                profile?.Invalidate(SearchAlgorithm.Ivf);
        }
        if (epoch.Graph > layout.Graph)
        {
            layout = layout with { Graph = epoch.Graph };
            foreach (var profile in profiles)
                profile?.Invalidate(SearchAlgorithm.Hnsw);
        }
    }

    private static int Trial(Profile profile, SearchOptionsAvailable available, ulong query, long now)
    {
        for (var index = 0; index < Plans.Length; index++)
            if (profile.Evidence[index].Expired(now))
                profile.Evidence[index] = new();

        var incumbent = Array.IndexOf(Plans, profile.Selected);
        var ceiling = CostCeiling(profile, available, now);
        // A cheap first sample can be an unusually easy query or a warmed cache. Scout the
        // compact graph frontier before committing the validation budget to its apparent winner.
        for (var offset = 0; offset < Plans.Length; offset++)
        {
            var index = (profile.NextTrial + offset) % Plans.Length;
            if (index < FirstWideHnsw && CanTrial(profile, index, available, query, ceiling)
                && profile.Evidence[index].Count < ScoutPairs)
                return index;
        }

        var cheapest = -1;
        var bestPriority = double.PositiveInfinity;
        for (var index = 0; index < Plans.Length; index++)
        {
            var evidence = profile.Evidence[index];
            var cost = AdjustedCost(profile, evidence, now);
            if (!available.Includes(Plans[index]) || evidence.Count < ScoutPairs || evidence.Qualified
                || evidence.Seen(query) || cost <= 0 || cost >= ceiling)
                continue;
            // Give similarly priced contenders comparable evidence; a clear winner still advances early.
            var priority = cost * Math.Sqrt(evidence.Count);
            if (priority < bestPriority)
            {
                cheapest = index;
                bestPriority = priority;
            }
        }
        if (cheapest >= 0)
            return cheapest;

        for (var offset = 0; offset < Plans.Length; offset++)
        {
            var index = (profile.NextTrial + offset) % Plans.Length;
            if (CanTrial(profile, index, available, query, ceiling) && profile.Evidence[index].Count < ScoutPairs)
                return index;
        }

        if (++profile.SteadyAudits % 4 != 0 && incumbent >= 0 && available.Includes(profile.Selected)
            && (!profile.Evidence[incumbent].Seen(query)
                || Stopwatch.GetElapsedTime(profile.Evidence[incumbent].LastObservation, now) >= TimeSpan.FromSeconds(10)))
            return incumbent;

        // A periodic exploration after tuning lets a rejected plan recover on data drift.
        for (var offset = 0; offset < Plans.Length; offset++)
        {
            var index = (profile.NextTrial + offset) % Plans.Length;
            if (CanTrial(profile, index, available, query, ceiling))
                return index;
        }
        return -1;
    }

    private static bool CanTrial(Profile profile, int index, SearchOptionsAvailable available, ulong query, double ceiling)
    {
        if (!available.Includes(Plans[index]) || profile.Evidence[index].Seen(query))
            return false;
        if (index is < FirstWideHnsw or >= HnswEnd)
            return true;
        var lower = profile.Evidence[index - 1];
        if (lower.Count < ScoutPairs)
            return false;
        // Even a perfect next point must plausibly beat the measured trade-off of the incumbent.
        var optimistic = Math.Max(1, lower.ObservedCost.Estimate - lower.ObservedCost.Variation)
            + .25 * MarginalCost(profile, index);
        return optimistic < ceiling;
    }

    private static double CostCeiling(Profile profile, SearchOptionsAvailable available, long now)
    {
        var limit = ExactCost(profile, now) * .85;
        var current = Array.IndexOf(Plans, profile.Selected);
        if (current >= 0 && available.Includes(profile.Selected) && profile.Evidence[current].Qualified)
            limit = Math.Min(limit, AdjustedCost(profile, profile.Evidence[current], now) * .9);
        return limit;
    }

    private static double MarginalCost(Profile profile, int index)
    {
        var previous = profile.Evidence[index - 1].ObservedCost;
        var before = profile.Evidence[index - 2].ObservedCost;
        if (before.Count == 0)
            return 0;
        return (double)Math.Max(0, previous.Estimate - before.Estimate)
            * (Plans[index].Effort - Plans[index - 1].Effort)
            / (Plans[index - 1].Effort - Plans[index - 2].Effort);
    }

    private static long CostForecast(Profile profile, int index)
    {
        var measured = profile.Evidence[index].ObservedCost.Estimate;
        if (measured > 0)
            return measured;
        if (index is >= FirstWideHnsw and < HnswEnd && profile.Evidence[index - 1].ObservedCost.Count != 0)
            return Math.Max(1, profile.Evidence[index - 1].ObservedCost.Estimate + (long)MarginalCost(profile, index));
        return Math.Max(1, profile.Exact.Estimate / 3);
    }

    private static void Select(Profile profile, SearchOptionsAvailable available, long now)
    {
        var exact = ExactCost(profile, now);
        var old = profile.Selected;
        var selected = SearchPlan.Exact;
        // Require a margin against the exact path and against an existing viable plan.
        double cost = exact * .85;
        for (var i = 0; i < Plans.Length; i++)
        {
            var plan = Plans[i];
            var current = plan == old;
            var evidence = profile.Evidence[i];
            if (!available.Includes(plan) || !evidence.Qualified || evidence.Expired(now))
                continue;
            var adjusted = AdjustedCost(profile, evidence, now) * (current ? .90 : 1);
            if (adjusted < cost)
            {
                cost = adjusted;
                selected = plan;
            }
        }
        profile.Selected = selected;
    }

    private static bool Current(long previous, long now) => previous != 0
        && Stopwatch.GetElapsedTime(previous, now) <= TimeSpan.FromSeconds(30);

    private static double ExactCost(Profile profile, long now) => !Current(profile.LastExact, now)
        && profile.ExactPaired.Count != 0 ? profile.ExactPaired.Estimate : profile.ExactServing.Estimate;

    // At Top 10, one expected mismatch needs roughly twice the speed. Frequent difficult
    // queries and short responses also carry a price, independent of mean recall.
    private static double AdjustedCost(Profile profile, Evidence evidence, long now) =>
        StrategyCost(profile, evidence, now) * Math.Pow(2, evidence.LossPrice);

    private static double StrategyCost(Profile profile, Evidence evidence, long now)
    {
        var audit = evidence.ObservedCost.Estimate;
        if (profile.ExactPaired.Count != 0 && Current(profile.LastExact, now))
        {
            // Compare both shadow paths on the audit connection, then translate their ratio to the foreground baseline.
            audit = (long)(audit * ((double)profile.ExactServing.Estimate / Math.Max(1, profile.ExactPaired.Estimate)));
        }
        if (evidence.ServingCost.Count < ScoutPairs || !Current(evidence.LastServe, now))
            return audit;
        // A cheap serial canary does not authorize an expensive queue under production traffic.
        return Math.Max(audit, evidence.ServingCost.Estimate + 1.25 * evidence.ServingCost.Variation);
    }

    private static int Key(int k, bool text) => k - 1 + (text ? 100 : 0);

    private sealed class Profile
    {
        public readonly Cost Exact = new();
        public readonly Cost ExactPaired = new();
        public readonly Cost ExactServing = new();
        public readonly Evidence[] Evidence = [.. Plans.Select(static _ => new Evidence())];
        public SearchPlan Selected;
        public long LastExact;
        public int NextTrial;
        public int SteadyAudits;

        public void Invalidate(SearchAlgorithm algorithm)
        {
            for (var i = 0; i < Plans.Length; i++)
                if (Plans[i].Algorithm == algorithm)
                    Evidence[i] = new();
            if (Selected.Algorithm == algorithm)
                Selected = SearchPlan.Exact;
        }
    }

    private sealed class Cost
    {
        public long Estimate;
        public long Variation;
        public int Count;

        public void Add(long elapsed)
        {
            if (Count < EvidenceLimit)
                Count++;
            var error = Count == 1 ? 0 : Math.Abs(elapsed - Estimate);
            Variation += (error - Variation) / Math.Min(Count, 8);
            Estimate += (elapsed - Estimate) / Math.Min(Count, 8);
        }
    }

    private sealed class Evidence
    {
        public readonly Cost ObservedCost = new();
        public readonly Cost ServingCost = new();
        public long LastObservation;
        public long LastServe;
        public int Count;
        private long lastIndependent;
        private ulong[]? recent;
        private int replace;
        private readonly RecallSeries scout = new();
        private readonly RecallSeries validation = new();
        private double shortResults;
        private double largeMisses;

        public bool Qualified => Count >= PromotionPairs && scout.Count >= ScoutPairs
            && validation.Count >= ValidationPairs;

        public double LossPrice
        {
            get
            {
                var recall = scout.Count == 0 ? validation.Mean : validation.Count == 0 ? scout.Mean
                    : (scout.Mean + validation.LowerEstimate) / 2;
                return MeanMissPrice * (1 - recall) + SevereMissPrice * largeMisses + UnderfillPrice * shortResults;
            }
        }

        public bool Seen(ulong query) => recent is not null && recent.AsSpan(0, Count).Contains(query);

        public bool Expired(long now) => Count != 0 && now - lastIndependent > EvidenceLifetime;

        public void Add(ulong query, int found, int expected, int overlap, bool fallback, long elapsed, long now)
        {
            LastObservation = now;
            ObservedCost.Add(elapsed);
            var severe = found < expected || overlap * 5 < expected * 4 || fallback;
            if (Seen(query))
            {
                // Repeated probes can reveal a regression but cannot increase independent support.
                if (severe)
                    largeMisses = Math.Max(largeMisses, .0625);
                return;
            }
            lastIndependent = now;
            recent ??= new ulong[EvidenceLimit];
            recent[replace] = query;
            replace = (replace + 1) % EvidenceLimit;
            if (Count < EvidenceLimit)
                Count++;
            var window = Math.Min(Count, 16);
            var split = (query & 1) == 0 ? scout : validation;
            split.Add((double)overlap / expected);
            shortResults += ((found < expected ? 1 : 0) - shortResults) / window;
            largeMisses += ((overlap * 5 < expected * 4 ? 1 : 0) - largeMisses) / window;
        }
    }

    private sealed class RecallSeries
    {
        public int Count;
        public double Mean;
        private double squares;
        public double LowerEstimate
        {
            get
            {
                var variance = Math.Max(0, squares - Mean * Mean);
                return Mean - 1.28 * Math.Sqrt(variance / Math.Min(Count, 16));
            }
        }

        public void Add(double value)
        {
            if (Count < EvidenceLimit)
                Count++;
            var window = Math.Min(Count, 16);
            Mean += (value - Mean) / window;
            squares += (value * value - squares) / window;
        }
    }
}
