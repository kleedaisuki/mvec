using System.Diagnostics;

namespace Mvec;

// Owned by the Indexer admission lock. Estimates never affect explicit policies.
internal sealed class AdaptiveFreshness
{
    private long lastArrival;
    private double arrivalMs = 100;
    private double incrementalMs = 12;
    private double reconcileMs = 40;
    private double incrementalJitterMs = 8;
    private double reconcileJitterMs = 20;
    private double pathsPerPass = 1;
    private int incrementalSamples;
    private int reconcileSamples;
    private long nextDebtProbe;

    internal readonly record struct Work(long Since, bool Reconcile, int Paths, long Started = 0);

    public TimeSpan? WaitBudget(long now, bool initialized, Work active, Work queued, TelemetryTrace? trace)
    {
        var gap = lastArrival == 0 ? double.MaxValue : Stopwatch.GetElapsedTime(lastArrival, now).TotalMilliseconds;
        lastArrival = now;
        if (gap > 4_000)
            arrivalMs = 100;
        else
            arrivalMs = Estimate(arrivalMs, Math.Max(0.1, gap), 0.30);
        if (!initialized || (active.Since == 0 && queued.Since == 0))
            return null;

        var (activeMs, activeJitter) = EstimateWork(active, now);
        var (queuedMs, queuedJitter) = EstimateWork(queued, now);
        var remaining = activeMs + queuedMs;
        var jitter = activeJitter + queuedJitter;
        var first = active.Since == 0 ? queued.Since : queued.Since == 0 ? active.Since : Math.Min(active.Since, queued.Since);
        var lag = Stopwatch.GetElapsedTime(first, now).TotalMilliseconds;
        var cap = Math.Clamp(3 + 0.25 * arrivalMs, 3, 18);
        var debt = Math.Clamp(2 * (remaining + jitter) + 4 * arrivalMs, 100, 1_500);
        // A likely quick publication is worth a short wait. Probe overdue work even when its
        // estimate misses the window, without making every concurrent reader pay for the probe.
        var budget = Math.Clamp(remaining + jitter, 2, cap);
        if (remaining - jitter > cap)
        {
            if (lag < debt || now < nextDebtProbe)
                budget = 0;
            else
                nextDebtProbe = now + (long)(4 * cap * Stopwatch.Frequency / 1_000);
        }

        trace?.Count("storage_pending_age_us", (long)(lag * 1_000));
        trace?.Count("storage_refresh_estimate_us", (long)(remaining * 1_000));
        trace?.Count("storage_lag_budget_us", (long)(debt * 1_000));
        trace?.Count("storage_refresh_budget_us", (long)(budget * 1_000));
        return TimeSpan.FromMilliseconds(budget);
    }

    private (double Remaining, double Jitter) EstimateWork(Work work, long now)
    {
        if (work.Since == 0)
            return default;
        var scale = work.Reconcile ? 1 : Math.Clamp(work.Paths / pathsPerPass, 0.75, 4);
        var mean = scale * (work.Reconcile ? reconcileMs : incrementalMs);
        var jitter = scale * (work.Reconcile ? reconcileJitterMs : incrementalJitterMs);
        var elapsed = work.Started == 0 ? 0 : Stopwatch.GetElapsedTime(work.Started, now).TotalMilliseconds;
        var remaining = elapsed <= mean + jitter ? Math.Max(0, mean - elapsed) : Math.Min(mean, (elapsed - mean) * 0.5);
        return (remaining, jitter);
    }

    public void Observe(bool scanning, int paths, long started, long now)
    {
        var elapsed = Math.Clamp(Stopwatch.GetElapsedTime(started, now).TotalMilliseconds, 0.1, 5_000);
        if (scanning)
        {
            reconcileJitterMs = ObserveJitter(reconcileJitterMs, reconcileMs, elapsed, reconcileSamples);
            reconcileMs = Estimate(reconcileMs, elapsed, reconcileSamples == 0 ? 1 : 0.25);
            reconcileSamples++;
        }
        else if (paths != 0)
        {
            incrementalJitterMs = ObserveJitter(incrementalJitterMs, incrementalMs, elapsed, incrementalSamples);
            var weight = incrementalSamples == 0 ? 1 : 0.25;
            incrementalMs = Estimate(incrementalMs, elapsed, weight);
            pathsPerPass = Estimate(pathsPerPass, paths, weight);
            incrementalSamples++;
        }
    }

    private static double ObserveJitter(double previous, double mean, double sample, int samples) =>
        samples == 0 ? sample * 0.25 : Estimate(previous, Math.Abs(mean - sample), 0.25);

    private static double Estimate(double previous, double sample, double weight) =>
        previous + (sample - previous) * weight;
}
