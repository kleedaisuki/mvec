using System.Diagnostics;
using Microsoft.Data.Sqlite;

namespace Mvec;

internal sealed partial class Store
{
    private AdaptiveReaderPolicy? adaptiveReaders;
    private readonly string readerDatabasePath;

    private StorageRead BeginStorageRead(int slot, SqliteConnection db, bool automatic, long queueTicks,
        SearchPlan ranking, TelemetryTrace? trace)
    {
        if (!automatic && trace is not null)
        {
            trace.Count("storage_reader_limit", fixedReaderLimit);
            trace.Count("storage_readers_active", fixedReaderLimit - querySlots.CurrentCount);
        }
        var policy = Volatile.Read(ref adaptiveReaders);
        if (policy is null)
        {
            if (!automatic)
                return default;
            policy = GetAdaptiveReaders();
        }

        var plan = automatic ? policy.Select(ranking.Name) : default;
        var requested = automatic ? plan.MappingBytes : search.MmapBytes;
        var mapped = policy.Configure(slot, db, requested, automatic, trace);
        if (!automatic)
            return default;

        if (trace is not null)
        {
            trace.StorageTier = plan.Tier;
            trace.Count("storage_mmap_bytes", mapped);
            trace.Count("storage_reader_limit", plan.Readers);
            trace.Count("storage_readers_active", plan.ActiveReaders);
        }
        return new(policy, Stopwatch.GetTimestamp(), queueTicks, mapped != 0, ranking);
    }

    private AdaptiveReaderPolicy GetAdaptiveReaders()
    {
        if (Volatile.Read(ref adaptiveReaders) is { } current)
            return current;
        var created = new AdaptiveReaderPolicy(this, queryReaders.Length, search.MmapBytes);
        var existing = Interlocked.CompareExchange(ref adaptiveReaders, created, null);
        if (existing is null)
            return created;
        created.Dispose();
        return existing;
    }

    private static void FinishStorageRead(StorageRead read, SearchReply reply, long graphTicks)
    {
        if (read.Policy is not { } policy)
            return;
        var now = Stopwatch.GetTimestamp();
        var elapsed = now - read.Started;
        var sqlite = Math.Max(0, elapsed - graphTicks);
        policy.Observe(read.Ranking, read.Mapped, elapsed * (1000.0 / Stopwatch.Frequency),
            sqlite * (1000.0 / Stopwatch.Frequency), read.QueueTicks, now, read.Ranking.Name == reply.Mode);
    }

    private void DescribeStorageTier(bool automatic, TelemetryTrace? trace)
    {
        if (automatic && trace is not null)
            trace.StorageTier = Volatile.Read(ref adaptiveReaders)?.Tier ?? 0;
    }

    private void DisposeAdaptiveReaders() => adaptiveReaders?.Dispose();

    private readonly record struct StorageRead(AdaptiveReaderPolicy? Policy, long Started, long QueueTicks, bool Mapped,
        SearchPlan Ranking);

    private sealed class AdaptiveReaderPolicy : IDisposable
    {
        private static readonly TimeSpan QuietPeriod = TimeSpan.FromSeconds(6);
        private const int MinimumMapBytes = 4 * 1024 * 1024;
        private const int MaximumMapBytes = 256 * 1024 * 1024;
        private readonly Store store;
        private readonly int baseline;
        private readonly Lock gate = new();
        private readonly Timer timer;
        private readonly int[] applied;
        private readonly int[] effective;
        private readonly bool[] managed;
        private readonly LinkedList<TaskCompletionSource> waiters = new();
        private readonly int coldReaders;
        private readonly MappingCost exact = new();
        private readonly MappingCost approximate = new();
        private readonly MappingCost graph = new();
        private readonly ReaderThroughput throughput = new();
        private long lastRank;
        private long footprintAt;
        private int mappingLimit;
        private bool timerPending;
        private bool trimRequested;
        private bool disposed;
        private bool mappingUnsupported;
        private bool readersWaiting;
        private int samples;
        private int tier;
        private int readers;
        private int activeReaders;
        private double rankMs;
        private double gapMs;
        private double queueMs;
        private SearchPlan throughputRanking;

        public AdaptiveReaderPolicy(Store store, int slots, int baseline)
        {
            this.store = store;
            this.baseline = baseline;
            coldReaders = Math.Clamp(store.search.ReaderParallelism, 1, Math.Min(2, store.automaticReaderLimit));
            readers = coldReaders;
            applied = new int[slots];
            effective = new int[slots];
            managed = new bool[slots];
            Array.Fill(applied, baseline);
            Array.Fill(effective, baseline);
            timer = new Timer(static state => ((AdaptiveReaderPolicy)state!).Reap(), this,
                Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);
        }

        public int Tier => Volatile.Read(ref tier);

        public ValueTask EnterAsync(CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            lock (gate)
            {
                if (activeReaders < EffectiveReaders && waiters.Count == 0)
                {
                    activeReaders++;
                    return ValueTask.CompletedTask;
                }
                var waiter = waiters.AddLast(new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously));
                Volatile.Write(ref readersWaiting, true);
                Admit();
                return WaitAsync(waiter, ct);
            }
        }

        private async ValueTask WaitAsync(LinkedListNode<TaskCompletionSource> waiter, CancellationToken ct)
        {
            try { await waiter.Value.Task.WaitAsync(ct); }
            catch (OperationCanceledException)
            {
                lock (gate)
                {
                    if (waiter.List is not null)
                        waiters.Remove(waiter);
                    else
                        activeReaders--;
                    Admit();
                }
                throw;
            }
        }

        public void Leave()
        {
            lock (gate)
            {
                activeReaders--;
                Admit();
            }
        }

        public void FixedLaneReleased()
        {
            if (Volatile.Read(ref readersWaiting))
                lock (gate) Admit();
        }

        // Fixed requests keep their old semaphore and have priority on their share of CPU.
        // Reserve a single auto lane at full fixed load so mixed traffic still makes progress.
        private int EffectiveReaders =>
            Math.Min(readers, Math.Max(1, store.automaticReaderLimit - (store.fixedReaderLimit - store.querySlots.CurrentCount)));

        private void Admit()
        {
            var limit = EffectiveReaders;
            while (activeReaders < limit && waiters.First is { } waiter)
            {
                waiters.RemoveFirst();
                activeReaders++;
                waiter.Value.SetResult();
            }
            if (readersWaiting && waiters.Count == 0)
                Volatile.Write(ref readersWaiting, false);
        }

        public (int Tier, int MappingBytes, int Readers, int ActiveReaders) Select(string algorithm)
        {
            lock (gate)
            {
                var now = Stopwatch.GetTimestamp();
                if (tier == 0)
                    return (0, 0, EffectiveReaders, activeReaders);
                if (Volatile.Read(ref mappingUnsupported))
                    return (1, 0, EffectiveReaders, activeReaders);

                if (footprintAt == 0 || Stopwatch.GetElapsedTime(footprintAt, now) >= TimeSpan.FromSeconds(3))
                {
                    mappingLimit = ChooseWindow();
                    footprintAt = now;
                }
                if (mappingLimit == 0)
                    return (1, 0, EffectiveReaders, activeReaders);

                var model = MappingFor(algorithm);
                return (1, model.Select() ? mappingLimit : 0, EffectiveReaders, activeReaders);
            }
        }

        // Called with this connection leased, before SearchSnapshot opens its WAL transaction.
        public int Configure(int slot, SqliteConnection db, int bytes, bool automatic, TelemetryTrace? trace)
        {
            if (applied[slot] == bytes && (bytes != 0 || effective[slot] == 0))
            {
                managed[slot] = automatic;
                return effective[slot];
            }
            try
            {
                effective[slot] = ApplyMapping(db, bytes);
                applied[slot] = bytes;
                managed[slot] = automatic || (bytes == 0 && effective[slot] != 0);
                if (automatic && bytes != 0 && effective[slot] == 0)
                    Volatile.Write(ref mappingUnsupported, true);
            }
            catch (SqliteException)
            {
                trace?.Count("storage_mmap_failures", 1);
                // A failed hint must not reject the search. Keep the last known setting.
                managed[slot] |= automatic;
                if (automatic && bytes != 0)
                    Volatile.Write(ref mappingUnsupported, true);
            }
            return effective[slot];
        }

        public void Observe(SearchPlan ranking, bool mapped, double elapsedMs, double sqliteMs, long queueTicks, long now,
            bool matchingRank)
        {
            lock (gate)
            {
                if (disposed)
                    return;
                var gap = lastRank == 0 ? 100 : Math.Max(0.1, Stopwatch.GetElapsedTime(lastRank, now).TotalMilliseconds);
                gapMs = Mean(gapMs, gap);
                rankMs = Mean(rankMs, Math.Min(elapsedMs, 1000));
                queueMs = Mean(queueMs, queueTicks * (1000.0 / Stopwatch.Frequency));
                lastRank = now;
                samples++;
                if (tier != 0 && matchingRank)
                    MappingFor(ranking.Name).Observe(mapped, sqliteMs);

                // Compare useful local work with the arrival rate, not with remote query latency.
                // Queue pressure may promote even when mapped I/O is unprofitable.
                var duty = rankMs / gapMs;
                if (tier == 0 && samples >= 6 && (duty >= 0.1 || (duty >= 0.02 && queueMs >= 0.25)))
                    Volatile.Write(ref tier, 1);
                else if (tier != 0 && duty < 0.02 && queueMs < 0.1)
                {
                    Volatile.Write(ref tier, 0);
                    ResetReaderBudget();
                    ScheduleTrim();
                }
                if (tier != 0 && matchingRank)
                {
                    var saturated = activeReaders >= readers && (waiters.Count != 0 || queueTicks > Stopwatch.Frequency / 20_000);
                    var selected = readers;
                    if (throughputRanking != ranking)
                    {
                        throughputRanking = ranking;
                        selected = throughput.Restart(readers);
                    }
                    if (selected == readers)
                        selected = throughput.Observe(readers, coldReaders, store.automaticReaderLimit, activeReaders,
                            saturated && EffectiveReaders == readers, elapsedMs);
                    if (readers != selected)
                    {
                        readers = selected;
                        Admit();
                    }
                }

                if (!timerPending)
                {
                    timerPending = true;
                    timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
                }
            }
        }

        private MappingCost MappingFor(string algorithm) => algorithm switch
        {
            "ann" => approximate,
            "hnsw" => graph,
            _ => exact,
        };

        private int ChooseWindow()
        {
            try
            {
                var dbBytes = new FileInfo(store.readerDatabasePath).Length;
                if (dbBytes < MinimumMapBytes)
                    return 0;
                var budget = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes / 128;
                var window = Math.Min(MaximumMapBytes, Math.Min(dbBytes, budget));
                // Use a near-fit manual hint; a size that excludes most of the trial working set is not useful.
                if (baseline >= 0.75 * window && baseline < window)
                    window = baseline;
                return window >= MinimumMapBytes ? (int)window : 0;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                return 0;
            }
        }

        private void Reap()
        {
            lock (gate)
            {
                if (disposed)
                    return;
                if (activeReaders != 0)
                {
                    timer.Change(QuietPeriod, Timeout.InfiniteTimeSpan);
                    return;
                }
                var remaining = QuietPeriod - Stopwatch.GetElapsedTime(lastRank);
                if (remaining > TimeSpan.Zero && (!trimRequested || tier != 0))
                {
                    timer.Change(remaining, Timeout.InfiniteTimeSpan);
                    return;
                }
                Volatile.Write(ref tier, 0);
                ResetReaderBudget();
                if (remaining <= TimeSpan.Zero)
                {
                    lastRank = 0;
                    rankMs = gapMs = queueMs = 0;
                    samples = 0;
                }
                trimRequested = false;
                timerPending = false;
            }

            var retry = false;
            lock (store.poolGate)
            {
                for (var slot = 0; slot < applied.Length; slot++)
                {
                    if (!managed[slot] || Tier != 0)
                        continue;
                    if ((store.leasedSlots & (1UL << slot)) != 0)
                    {
                        retry = true;
                        continue;
                    }
                    if (slot != 0)
                    {
                        store.queryReaders[slot]?.Dispose();
                        store.queryReaders[slot] = null;
                        managed[slot] = false;
                        applied[slot] = effective[slot] = baseline;
                    }
                    else if (Monitor.TryEnter(store.readGate))
                    {
                        try { retry |= Configure(slot, store.reader, 0, false, null) != 0; }
                        finally { Monitor.Exit(store.readGate); }
                    }
                    else
                        retry = true;
                }
            }
            if (retry)
                lock (gate)
                {
                    if (disposed || tier != 0)
                        return;
                    // Someone may be serving a status call rather than a rank, so do not
                    // rely on another Observe call to schedule the cleanup of this lease.
                    ScheduleTrim();
                }
        }

        private void ScheduleTrim()
        {
            trimRequested = true;
            timerPending = true;
            timer.Change(TimeSpan.FromMilliseconds(100), Timeout.InfiniteTimeSpan);
        }

        private void ResetReaderBudget()
        {
            readers = coldReaders;
            throughputRanking = default;
            throughput.Reset();
        }

        public void Dispose()
        {
            lock (gate)
                disposed = true;
            timer.DisposeAsync().AsTask().GetAwaiter().GetResult();
        }

        private static double Mean(double old, double sample) => old == 0 ? sample : old + (sample - old) * 0.22;

        private sealed class ReaderThroughput
        {
            private double serviceMs;
            private double referenceRate;
            private int referenceReaders;
            private int samples;
            private int underused;
            private int cooldown;

            public int Observe(int limit, int floor, int maximum, int active, bool saturated, double elapsedMs)
            {
                if (!saturated)
                {
                    // A burst may go quiet before enough samples accrue to compare the trial.
                    // Never let its partial service samples carry across a long idle period.
                    if (active <= limit / 2)
                    {
                        if (++underused >= 24)
                        {
                            Reset();
                            return Math.Max(floor, Math.Max(active, limit / 2));
                        }
                    }
                    else
                        underused = 0;
                    return limit;
                }
                underused = 0;
                if (cooldown > 0)
                {
                    cooldown--;
                    return limit;
                }

                serviceMs += Math.Clamp(elapsedMs, 0.01, 1_000);
                if (++samples < 12)
                    return limit;
                var rate = limit * samples / serviceMs;
                samples = 0;
                serviceMs = 0;
                if (referenceReaders != 0)
                {
                    var previous = referenceReaders;
                    referenceReaders = 0;
                    if (rate < 1.08 * referenceRate)
                    {
                        cooldown = 48;
                        return previous;
                    }
                    cooldown = 12;
                    return limit;
                }
                if (limit == maximum)
                    return limit;
                referenceReaders = limit;
                referenceRate = rate;
                return Math.Min(maximum, limit < 4 ? limit * 2 : limit + limit / 2);
            }

            public void Reset()
            {
                serviceMs = referenceRate = 0;
                referenceReaders = samples = underused = cooldown = 0;
            }

            public int Restart(int readers)
            {
                var previous = referenceReaders;
                Reset();
                return previous != 0 ? previous : readers;
            }
        }

        private sealed class MappingCost
        {
            private double plainMs;
            private double mappedMs;
            private int plainSamples;
            private int mappedSamples;
            private int decisions;
            private bool preferMap;

            public bool Select()
            {
                var block = decisions++ / 4;
                if (plainSamples < 6 || mappedSamples < 6)
                    return (block & 1) != 0;
                // Sample the alternative in a small block to detect changing working sets.
                return (block & 15) == 15 ? !preferMap : preferMap;
            }

            public void Observe(bool mapped, double elapsedMs)
            {
                if (mapped)
                {
                    mappedSamples++;
                    mappedMs = Mean(mappedMs, elapsedMs);
                }
                else
                {
                    plainSamples++;
                    plainMs = Mean(plainMs, elapsedMs);
                }
                if (plainSamples >= 6 && mappedSamples >= 6)
                    preferMap = preferMap ? mappedMs <= 1.03 * plainMs
                        : mappedMs <= 0.90 * plainMs && plainMs - mappedMs >= 0.02;
            }
        }
    }
}
