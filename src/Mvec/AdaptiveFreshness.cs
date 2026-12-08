using System.Diagnostics;

namespace Mvec;

// Owned by the Indexer admission lock. Estimates never affect explicit policies.
internal sealed class AdaptiveFreshness
{
    private long lastArrival;
    private double arrivalMs = 100;
    private double incrementalMs = 12;
    private double reconcileMs = 40;
    private double pathsPerPass = 1;
    private int incrementalSamples;
    private int reconcileSamples;

    public bool SelectSnapshot(long now, bool initialized, long oldest, int pending, bool scanning,
        long runningSince, bool followingPass, TelemetryTrace? trace)
    {
        var gap = lastArrival == 0 ? double.MaxValue : Stopwatch.GetElapsedTime(lastArrival, now).TotalMilliseconds;
        lastArrival = now;
        if (gap > 4_000)
            arrivalMs = 100;
        else
            arrivalMs = Estimate(arrivalMs, Math.Max(0.1, gap), 0.30);
        if (!initialized || oldest == 0)
            return false;

        var expected = scanning ? reconcileMs
            : incrementalMs * Math.Clamp(pending / pathsPerPass, 0.75, 4);
        var remaining = expected;
        if (runningSince != 0)
        {
            var elapsed = Stopwatch.GetElapsedTime(runningSince, now).TotalMilliseconds;
            remaining = Math.Max(expected - elapsed, Math.Min(elapsed * 0.5, expected));
            if (followingPass)
                remaining += expected;
        }

        // Compare expected blocked arrivals with the observed publication lag.
        // Long provider calls cannot indefinitely hide an already observed edit.
        var lag = Stopwatch.GetElapsedTime(oldest, now).TotalMilliseconds;
        var lagBudget = Math.Clamp(2 * expected + 4 * arrivalMs, 100, 1_500);
        trace?.Count("storage_pending_age_us", (long)(lag * 1_000));
        trace?.Count("storage_refresh_estimate_us", (long)(remaining * 1_000));
        trace?.Count("storage_lag_budget_us", (long)(lagBudget * 1_000));
        return lag <= lagBudget && remaining >= 1 && remaining >= 0.75 * arrivalMs;
    }

    public void Observe(bool scanning, int paths, long started, long now)
    {
        var elapsed = Math.Clamp(Stopwatch.GetElapsedTime(started, now).TotalMilliseconds, 0.1, 5_000);
        if (scanning)
        {
            reconcileMs = Estimate(reconcileMs, elapsed, reconcileSamples == 0 ? 1 : 0.25);
            reconcileSamples++;
        }
        else if (paths != 0)
        {
            var weight = incrementalSamples == 0 ? 1 : 0.25;
            incrementalMs = Estimate(incrementalMs, elapsed, weight);
            pathsPerPass = Estimate(pathsPerPass, paths, weight);
            incrementalSamples++;
        }
    }

    private static double Estimate(double previous, double sample, double weight) =>
        previous + (sample - previous) * weight;
}
