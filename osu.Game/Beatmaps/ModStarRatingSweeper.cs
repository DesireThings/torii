// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.UI;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Computes mod-adjusted star ratings across the local library on dedicated background threads,
    /// feeding <see cref="ModStarRatingStore"/> with a unified priority queue (Tier 1 active combo,
    /// Tier 2 interrupted combos, Tier 3 active-mode standard presets) and multi-combo decode sharing.
    /// </summary>
    internal sealed class ModStarRatingSweeper : IDisposable
    {
        private const int max_decode_batch = 3;

        public readonly record struct SweepStats(
            ModComboKey Key,
            int TotalEligible,
            int AlreadyCached,
            int Computed,
            int Failed,
            double ElapsedMs,
            bool AllowConverted,
            int WorkerCount = 0,
            int SaveCount = 0,
            double TotalSaveMs = 0,
            int YieldCount = 0,
            double TotalYieldMs = 0,
            double TotalDecodeMs = 0,
            double TotalCalcMs = 0);

        private readonly record struct SweepJob(
            Guid Id,
            string ContentKey,
            string RelPath,
            SyncDecodedWorkingBeatmap.BeatmapSweepMeta Meta);

        private readonly record struct BatchSweepJob(
            string ContentKey,
            string RelPath,
            SyncDecodedWorkingBeatmap.BeatmapSweepMeta Meta,
            int ComboMask);

        private readonly record struct QueuedCombo(
            RulesetInfo Ruleset,
            Mod[] ClonedMods,
            ModComboKey Key,
            bool AllowConverted);

        private readonly ModStarRatingStore store;
        private readonly Storage storage;
        private readonly RealmAccess realmAccess;
        private readonly RulesetStore rulesetStore;
        private readonly Func<bool> isGameplayPaused;
        private readonly Func<(StarRatingCalculationPerformanceMode Mode, int CustomThreads)> getPerformanceConfig;
        private readonly Func<bool> isHeavyFrameRecent;
        private readonly Task? initialStoreLoadTask;
        private readonly IReadOnlyDictionary<string, int> calcVersions;

        private readonly Lock activeLock = new Lock();
        private readonly HashSet<(string Ruleset, string Mods, bool AllowConverted)> completedCombos = new HashSet<(string, string, bool)>();
        private readonly Dictionary<(string Ruleset, string Mods, bool AllowConverted), int> completedTotals = new Dictionary<(string, string, bool), int>();
        private readonly Dictionary<string, int> knownEligibleByRuleset = new Dictionary<string, int>(StringComparer.Ordinal);
        private readonly List<QueuedCombo> deferredCombos = new List<QueuedCombo>();

        private CancellationTokenSource? activeCts;
        private long activeSweepTokenId;
        private ModComboKey? activeKey;
        private RulesetInfo? activeRuleset;
        private Mod[]? activeClonedMods;
        private bool activeAllowConverted;
        private QueuedCombo? pausedActiveRequest;
        private bool activeRunning;
        private bool activeScanning;
        private int activeDone;
        private int activeTotal;
        private int activeAlreadyCached;
        private int activeTotalEligible;

        private readonly Lock idleLock = new Lock();
        private readonly CancellationTokenSource disposeCts = new CancellationTokenSource();
        private readonly AutoResetEvent wakeBackgroundEvent = new AutoResetEvent(false);
        private Thread? idleThread;
        private bool idleStarted;
        private volatile bool globalPaused;
        private volatile bool idleOnlyPaused;
        private IdlePrecalcState idleState = IdlePrecalcState.Disabled;
        private ModComboKey? idleKey;
        private string? idleBatchLabel;
        private string? idleQueuedNextLabel;
        private string? lastLoggedBudgetKey;
        private int idleDone;
        private int idleAlreadyCached;
        private int idleTotalEligible;
        private int asyncSaveInFlight;
        private volatile bool disposed;

        public event Action<ModComboKey, SweepStats>? ActiveSweepCompleted;
        public event Action? StateChanged;

        public SweepStats? LastCompletedSweepStats { get; private set; }
        public bool IsIdlePrecalcPaused => globalPaused || idleOnlyPaused;

        public ModStarRatingSweeper(
            ModStarRatingStore store,
            Storage storage,
            RealmAccess realmAccess,
            RulesetStore rulesetStore,
            IReadOnlyDictionary<string, int> calcVersions,
            Func<bool>? isGameplayPaused = null,
            Func<(StarRatingCalculationPerformanceMode Mode, int CustomThreads)>? getPerformanceConfig = null,
            Func<bool>? isHeavyFrameRecent = null,
            Task? initialStoreLoadTask = null)
        {
            this.store = store;
            this.storage = storage;
            this.realmAccess = realmAccess;
            this.rulesetStore = rulesetStore;
            this.calcVersions = calcVersions;
            this.isGameplayPaused = isGameplayPaused ?? (() => false);
            this.getPerformanceConfig = getPerformanceConfig ?? (() => (StarRatingCalculationPerformanceMode.Balanced, 4));
            this.isHeavyFrameRecent = isHeavyFrameRecent ?? (() => false);
            this.initialStoreLoadTask = initialStoreLoadTask;
        }

        public static (int ActiveWorkers, int BackgroundWorkers, bool GentleSleep) ComputeThreadBudgets(
            StarRatingCalculationPerformanceMode mode,
            int customThreads,
            int processorCount)
        {
            return ComputeThreadBudgets(
                mode,
                customThreads,
                processorCount,
                SweepRuntimeInfo.Current.IsSatori,
                GC.GetGCMemoryInfo().TotalAvailableMemoryBytes);
        }

        public static (int ActiveWorkers, int BackgroundWorkers, bool GentleSleep) ComputeThreadBudgets(
            StarRatingCalculationPerformanceMode mode,
            int customThreads,
            int processorCount,
            bool isSatori,
            long totalAvailableMemoryBytes)
        {
            int cores = Math.Max(1, processorCount);

            if (mode == StarRatingCalculationPerformanceMode.Custom)
            {
                return (
                    Math.Clamp(customThreads, 1, cores),
                    Math.Clamp(customThreads / 2, 1, Math.Max(1, cores / 2)),
                    false);
            }

            if (!isSatori)
                return (1, 1, false);

            int cpuWorkers = Math.Clamp(Math.Min(cores / 2, cores - 4), 1, 8);
            int ramCap = computeRamWorkerCap(totalAvailableMemoryBytes);
            int active = Math.Min(cpuWorkers, ramCap);
            int background = Math.Clamp(active / 2, 1, 4);

            return (active, background, false);
        }

        private static int computeRamWorkerCap(long totalAvailableMemoryBytes)
        {
            const long gib = 1024L * 1024L * 1024L;

            if (totalAvailableMemoryBytes < 7 * gib)
                return 2;

            if (totalAvailableMemoryBytes < 11 * gib)
                return 4;

            if (totalAvailableMemoryBytes < 15 * gib)
                return 6;

            return 8;
        }

        private (int ActiveWorkers, int BackgroundWorkers, bool GentleSleep) getThreadBudgets()
        {
            var (mode, customThreads) = getPerformanceConfig();
            var runtime = SweepRuntimeInfo.Current;
            long totalRamBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            var budget = ComputeThreadBudgets(mode, customThreads, Environment.ProcessorCount, runtime.IsSatori, totalRamBytes);

            string logKey = $"{runtime.Kind}:{mode}:{customThreads}:{Environment.ProcessorCount}:{budget.ActiveWorkers}:{budget.BackgroundWorkers}";
            if (!string.Equals(Interlocked.Exchange(ref lastLoggedBudgetKey, logKey), logKey, StringComparison.Ordinal))
            {
                Logger.Log(
                    $"[ModStarRatingSweeper] Runtime={runtime.Kind} (IsSatori={runtime.IsSatori}, IsServerGC={runtime.IsServerGC}, DetectMs={runtime.DetectMs:F1}), "
                    + $"Mode={mode}, Cores={Environment.ProcessorCount}, TotalRamGiB={totalRamBytes / (1024.0 * 1024.0 * 1024.0):F2} -> "
                    + $"ActiveWorkers={budget.ActiveWorkers}, BackgroundWorkers={budget.BackgroundWorkers}");
            }

            return budget;
        }

        public bool IsActiveSweepRunningFor(RulesetInfo? ruleset, IEnumerable<Mod>? mods)
        {
            if (ruleset == null)
                return false;

            var key = ModStarRatingKey.Build(ruleset, mods);
            lock (activeLock)
                return activeRunning && activeKey == key;
        }

        public bool IsComboComplete(RulesetInfo? ruleset, IEnumerable<Mod>? mods, bool allowConverted)
        {
            if (ruleset == null)
                return false;

            var key = ModStarRatingKey.Build(ruleset, mods);
            if (!key.IsPersistable)
                return false;

            bool effectiveAllowConverted = allowConverted && ModStarRatingKey.RulesetHasConverts(key.RulesetShortName);
            if (ModStarRatingKey.IsNoMod(key) && !effectiveAllowConverted)
                return true;

            lock (activeLock)
                return completedCombos.Contains((key.RulesetShortName, key.CanonicalMods, effectiveAllowConverted));
        }

        public (int Done, int Total) ActiveSweepProgress
        {
            get
            {
                lock (activeLock)
                    return (activeDone, activeTotal);
            }
        }

        public int GetKnownEligibleCount(string rulesetShortName)
        {
            lock (activeLock)
                return knownEligibleByRuleset.GetValueOrDefault(rulesetShortName, 0);
        }

        public bool IsComboMarkedComplete(string rulesetShortName, string canonicalMods)
        {
            lock (activeLock)
            {
                return completedCombos.Contains((rulesetShortName, canonicalMods, false))
                       || completedCombos.Contains((rulesetShortName, canonicalMods, true));
            }
        }

        public void MarkInvalidated()
        {
            lock (activeLock)
            {
                completedCombos.Clear();
                completedTotals.Clear();
            }

            wakeBackgroundEvent.Set();
            StateChanged?.Invoke();
        }

        public void CancelActiveSweepAndReset()
        {
            lock (activeLock)
            {
                activeCts?.Cancel();
                activeCts?.Dispose();
                activeCts = null;
                activeSweepTokenId++;
                activeRunning = false;
                activeScanning = false;
                activeKey = null;
                activeRuleset = null;
                activeClonedMods = null;
                pausedActiveRequest = null;
                activeDone = 0;
                activeTotal = 0;
                activeAlreadyCached = 0;
                activeTotalEligible = 0;
                deferredCombos.Clear();
                completedCombos.Clear();
                completedTotals.Clear();
            }

            lock (idleLock)
            {
                idleKey = null;
                idleBatchLabel = null;
                idleQueuedNextLabel = null;
                idleDone = 0;
                idleAlreadyCached = 0;
                idleTotalEligible = 0;
                if (idleStarted)
                    idleState = IsIdlePrecalcPaused ? IdlePrecalcState.PausedByUser : IdlePrecalcState.Idle;
            }

            StateChanged?.Invoke();
        }

        public void SetIdlePrecalcPaused(bool paused)
        {
            if (idleOnlyPaused == paused)
                return;

            idleOnlyPaused = paused;

            lock (idleLock)
            {
                if (idleStarted)
                    idleState = IsIdlePrecalcPaused ? IdlePrecalcState.PausedByUser : IdlePrecalcState.Idle;
            }

            if (!IsIdlePrecalcPaused)
                wakeBackgroundEvent.Set();

            StateChanged?.Invoke();
        }

        public void SetCalculationPaused(bool paused)
        {
            QueuedCombo? requestToResume = null;
            bool wasChanged = globalPaused != paused;
            globalPaused = paused;
            if (!paused)
                idleOnlyPaused = false;

            if (paused)
            {
                lock (activeLock)
                {
                    if (activeRunning && activeKey != null && activeRuleset != null && activeClonedMods != null)
                    {
                        var interrupted = new QueuedCombo(activeRuleset, activeClonedMods, activeKey.Value, activeAllowConverted);
                        pausedActiveRequest = interrupted;
                        enqueueDeferredLocked(interrupted);
                    }

                    activeCts?.Cancel();
                    activeCts?.Dispose();
                    activeCts = null;
                    activeSweepTokenId++;
                    activeRunning = false;
                    activeScanning = false;
                    activeKey = null;
                    activeRuleset = null;
                    activeClonedMods = null;
                }

                lock (idleLock)
                {
                    if (idleStarted)
                        idleState = IdlePrecalcState.PausedByUser;
                    idleKey = null;
                    idleBatchLabel = null;
                    idleQueuedNextLabel = null;
                    idleDone = 0;
                }

                Task.Run(() => store.Save(storage));
            }
            else
            {
                lock (activeLock)
                {
                    requestToResume = pausedActiveRequest;
                    pausedActiveRequest = null;
                }

                lock (idleLock)
                {
                    if (idleStarted)
                        idleState = IdlePrecalcState.Idle;
                }

                wakeBackgroundEvent.Set();
            }

            if (wasChanged || paused)
                StateChanged?.Invoke();

            if (!paused && requestToResume is { } req)
                StartActiveSweep(req.Ruleset, req.ClonedMods, req.AllowConverted, forceResume: false);
        }

        public void StartActiveSweep(
            RulesetInfo rulesetInfo,
            IReadOnlyList<Mod>? mods,
            bool allowConverted,
            IReadOnlyList<Guid>? priorityBeatmapIds = null,
            bool forceResume = false)
        {
            if (disposed)
                return;

            if (forceResume && globalPaused)
            {
                globalPaused = false;
                idleOnlyPaused = false;
            }

            var key = ModStarRatingKey.Build(rulesetInfo, mods);
            if (!key.IsPersistable)
            {
                cancelPreviousActiveIfDifferentLocked(null);
                return;
            }

            bool effectiveAllowConverted = allowConverted && ModStarRatingKey.RulesetHasConverts(key.RulesetShortName);
            if (ModStarRatingKey.IsNoMod(key) && !effectiveAllowConverted)
            {
                cancelPreviousActiveIfDifferentLocked(null);
                return;
            }

            Mod[] clonedMods = (mods ?? Array.Empty<Mod>()).Select(m => m.DeepClone()).ToArray();
            var detachedRuleset = rulesetInfo.Detach();

            if (globalPaused)
            {
                lock (activeLock)
                {
                    if (!completedCombos.Contains((key.RulesetShortName, key.CanonicalMods, effectiveAllowConverted)))
                    {
                        var req = new QueuedCombo(detachedRuleset, clonedMods, key, effectiveAllowConverted);
                        pausedActiveRequest = req;
                        enqueueDeferredLocked(req);
                    }
                }

                StateChanged?.Invoke();
                return;
            }

            CancellationTokenSource linkedCts;
            long tokenId;
            bool hasWarmEntries = calcVersions.TryGetValue(key.RulesetShortName, out int warmVer)
                                  && store.TryGetTable(key, warmVer)?.EntryCount > 0;

            lock (activeLock)
            {
                if (completedCombos.Contains((key.RulesetShortName, key.CanonicalMods, effectiveAllowConverted)))
                {
                    cancelPreviousActiveLocked();
                    wakeBackgroundEvent.Set();
                    goto notifyAndReturn;
                }

                if (activeRunning && activeKey == key)
                    return;

                cancelPreviousActiveLocked();

                activeCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
                linkedCts = activeCts;
                tokenId = ++activeSweepTokenId;
                activeKey = key;
                activeRuleset = detachedRuleset;
                activeClonedMods = clonedMods;
                activeAllowConverted = effectiveAllowConverted;
                pausedActiveRequest = null;
                activeRunning = true;
                activeScanning = !hasWarmEntries;
                activeDone = 0;
                activeTotal = 0;
                activeAlreadyCached = 0;
                activeTotalEligible = 0;

                // Remove from deferred queue while it runs in Tier 1.
                deferredCombos.RemoveAll(q => q.Key == key && q.AllowConverted == effectiveAllowConverted);
            }

            if (!hasWarmEntries)
                StateChanged?.Invoke();

            var coordinator = new Thread(() => runActiveSweep(detachedRuleset, clonedMods, key, effectiveAllowConverted, priorityBeatmapIds, linkedCts.Token, tokenId))
            {
                Name = $@"{nameof(ModStarRatingSweeper)}-Active",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal,
            };
            coordinator.Start();
            return;

        notifyAndReturn:
            StateChanged?.Invoke();
        }

        private void cancelPreviousActiveIfDifferentLocked(ModComboKey? newKey)
        {
            bool changed = false;

            lock (activeLock)
            {
                if (activeRunning && activeKey != newKey)
                {
                    cancelPreviousActiveLocked();
                    changed = true;
                }
            }

            if (changed)
            {
                wakeBackgroundEvent.Set();
                StateChanged?.Invoke();
            }
        }

        private void cancelPreviousActiveLocked()
        {
            if (activeRunning && activeKey != null && activeRuleset != null && activeClonedMods != null)
            {
                // Push interrupted combo to Tier 2 so the continuous loop finishes it later.
                if (!completedCombos.Contains((activeKey.Value.RulesetShortName, activeKey.Value.CanonicalMods, activeAllowConverted)))
                    enqueueDeferredLocked(new QueuedCombo(activeRuleset, activeClonedMods, activeKey.Value, activeAllowConverted));
            }

            activeCts?.Cancel();
            activeCts?.Dispose();
            activeCts = null;
            activeSweepTokenId++;
            activeRunning = false;
            activeScanning = false;
            activeKey = null;
            activeRuleset = null;
            activeClonedMods = null;
        }

        private void enqueueDeferredLocked(QueuedCombo combo)
        {
            deferredCombos.RemoveAll(q => q.Key == combo.Key && q.AllowConverted == combo.AllowConverted);
            deferredCombos.Insert(0, combo);

            if (deferredCombos.Count > 16)
                deferredCombos.RemoveAt(deferredCombos.Count - 1);
        }

        public void StartIdlePrecalc(Func<RulesetInfo?> getCurrentRuleset, Func<bool> getAllowConverted)
        {
            if (disposed || idleThread != null)
                return;

            lock (idleLock)
            {
                idleStarted = true;
                idleState = IsIdlePrecalcPaused ? IdlePrecalcState.PausedByUser : IdlePrecalcState.Idle;
            }

            idleThread = new Thread(() => runIdleLoop(getCurrentRuleset, getAllowConverted))
            {
                Name = $@"{nameof(ModStarRatingSweeper)}-Background",
                IsBackground = true,
                Priority = ThreadPriority.Lowest,
            };
            idleThread.Start();
            StateChanged?.Invoke();
        }

        private void waitForInitialStoreLoad(CancellationToken ct)
        {
            if (initialStoreLoadTask == null || initialStoreLoadTask.IsCompleted)
                return;

            try
            {
                initialStoreLoadTask.Wait(ct);
            }
            catch (OperationCanceledException)
            {
            }
        }

        private void runActiveSweep(
            RulesetInfo rulesetInfo,
            Mod[] mods,
            ModComboKey key,
            bool allowConverted,
            IReadOnlyList<Guid>? priorityBeatmapIds,
            CancellationToken ct,
            long tokenId)
        {
            long startTicks = Stopwatch.GetTimestamp();

            try
            {
                waitForInitialStoreLoad(ct);

                // Let the initial carousel approximation sort present without worker contention.
                if (ct.WaitHandle.WaitOne(150))
                    return;

                if (!calcVersions.TryGetValue(key.RulesetShortName, out int calcVersion))
                    return;

                var (missingJobs, totalEligible, alreadyCached) = collectMissingJobs(rulesetInfo, key, calcVersion, allowConverted, priorityBeatmapIds, ct);
                if (ct.IsCancellationRequested)
                    return;

                if (missingJobs.Count == 0)
                {
                    lock (activeLock)
                    {
                        var completedTuple = (key.RulesetShortName, key.CanonicalMods, allowConverted);
                        completedCombos.Add(completedTuple);
                        completedTotals[completedTuple] = totalEligible;

                        if (activeSweepTokenId == tokenId)
                        {
                            activeRunning = false;
                            activeScanning = false;
                            activeAlreadyCached = alreadyCached;
                            activeTotalEligible = totalEligible;
                        }
                    }

                    wakeBackgroundEvent.Set();
                    StateChanged?.Invoke();
                    return;
                }

                lock (activeLock)
                {
                    if (activeSweepTokenId == tokenId)
                    {
                        activeScanning = false;
                        activeTotal = missingJobs.Count;
                        activeAlreadyCached = alreadyCached;
                        activeTotalEligible = totalEligible;
                    }
                }

                StateChanged?.Invoke();

                var (workers, _, gentleSleep) = getThreadBudgets();
                var execResult = executeParallelJobs(missingJobs, rulesetInfo, mods, key, calcVersion, isStandardPreset: ModStarRatingKey.IsStandardPreset(key), workers, ThreadPriority.BelowNormal, gentleSleep, ct, tokenId);

                if (ct.IsCancellationRequested)
                    return;

                long saveT0 = Stopwatch.GetTimestamp();
                store.Save(storage);
                double finalSaveMs = Stopwatch.GetElapsedTime(saveT0).TotalMilliseconds;

                double elapsedMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
                var stats = new SweepStats(
                    key,
                    totalEligible,
                    alreadyCached,
                    execResult.Computed,
                    execResult.Failed,
                    elapsedMs,
                    allowConverted,
                    workers,
                    execResult.SaveCount + 1,
                    execResult.TotalSaveMs + finalSaveMs,
                    execResult.YieldCount,
                    execResult.TotalYieldMs,
                    execResult.TotalDecodeMs,
                    execResult.TotalCalcMs);
                LastCompletedSweepStats = stats;

                lock (activeLock)
                {
                    var completedTuple = (key.RulesetShortName, key.CanonicalMods, allowConverted);
                    completedCombos.Add(completedTuple);
                    completedTotals[completedTuple] = totalEligible;

                    if (activeSweepTokenId == tokenId)
                    {
                        activeRunning = false;
                        activeScanning = false;
                        activeKey = null;
                        activeRuleset = null;
                        activeClonedMods = null;
                    }
                }

                wakeBackgroundEvent.Set();
                StateChanged?.Invoke();
                ActiveSweepCompleted?.Invoke(key, stats);
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Logger.Log($"[ModStarRatingSweeper] Active sweep failed for {key}: {e.Message}");
            }
            finally
            {
                bool changed = false;

                lock (activeLock)
                {
                    if (activeSweepTokenId == tokenId && activeRunning)
                    {
                        activeRunning = false;
                        activeScanning = false;
                        changed = true;
                    }
                }

                if (changed)
                {
                    wakeBackgroundEvent.Set();
                    StateChanged?.Invoke();
                }
            }
        }

        private void runIdleLoop(Func<RulesetInfo?> getCurrentRuleset, Func<bool> getAllowConverted)
        {
            try
            {
                waitForInitialStoreLoad(disposeCts.Token);

                // Let startup and initial Song Select settle before any background work begins.
                if (disposeCts.Token.WaitHandle.WaitOne(5000))
                    return;

                while (!disposeCts.IsCancellationRequested)
                {
                    var pauseReason = getIdlePauseReason();
                    if (pauseReason != IdlePrecalcState.Idle)
                    {
                        setIdleState(pauseReason);
                        WaitHandle.WaitAny(new WaitHandle[] { disposeCts.Token.WaitHandle, wakeBackgroundEvent }, 500);
                        continue;
                    }

                    var rulesetInfo = getCurrentRuleset();
                    if (rulesetInfo == null)
                    {
                        setIdleState(IdlePrecalcState.Idle);
                        WaitHandle.WaitAny(new WaitHandle[] { disposeCts.Token.WaitHandle, wakeBackgroundEvent }, 1000);
                        continue;
                    }

                    var detachedRuleset = rulesetInfo.Detach();
                    var rulesetInstance = detachedRuleset.CreateInstance();
                    if (rulesetInstance == null)
                        return;

                    bool allowConverted = getAllowConverted() && ModStarRatingKey.RulesetHasConverts(detachedRuleset.ShortName);
                    bool didAnyWork = false;

                    // Option A: Continuous queue for the active game mode only.
                    // Tier 2: previously interrupted/deferred combos for this ruleset.
                    // Tier 3: standard presets (plus NoMod converts if mode supports converts).
                    var queue = buildBackgroundQueueForRuleset(detachedRuleset, rulesetInstance, allowConverted);

                    int cursor = 0;
                    while (cursor < queue.Count && !disposeCts.IsCancellationRequested)
                    {
                        var loopPauseReason = getIdlePauseReason();
                        if (loopPauseReason != IdlePrecalcState.Idle)
                        {
                            setIdleState(loopPauseReason);
                            break;
                        }

                        var current = getCurrentRuleset();
                        if (current != null && !string.Equals(current.ShortName, detachedRuleset.ShortName, StringComparison.Ordinal))
                            break;

                        // Refresh queue in case a new deferred combo arrived.
                        var batch = new List<QueuedCombo>(max_decode_batch);
                        while (cursor < queue.Count && batch.Count < max_decode_batch)
                        {
                            var cand = queue[cursor++];
                            if (IsComboMarkedCompleteFor(cand.Key, cand.AllowConverted))
                                continue;

                            batch.Add(cand);
                        }

                        if (batch.Count == 0)
                            continue;

                        if (!calcVersions.TryGetValue(detachedRuleset.ShortName, out int calcVersion))
                            continue;

                        var (batchJobs, totalEligible, primaryAlreadyCached, completedInScan) =
                            collectBatchMissingJobs(detachedRuleset, batch, calcVersion, allowConverted, disposeCts.Token);

                        if (disposeCts.IsCancellationRequested)
                            return;

                        if (completedInScan.Count > 0)
                        {
                            lock (activeLock)
                            {
                                foreach (var doneCombo in completedInScan)
                                {
                                    var completedTuple = (doneCombo.Key.RulesetShortName, doneCombo.Key.CanonicalMods, doneCombo.AllowConverted);
                                    completedCombos.Add(completedTuple);
                                    completedTotals[completedTuple] = totalEligible;
                                    deferredCombos.RemoveAll(q => q.Key == doneCombo.Key && q.AllowConverted == doneCombo.AllowConverted);
                                }
                            }
                        }

                        var activeBatchCombos = batch.Where(c => !completedInScan.Contains(c)).ToList();
                        if (activeBatchCombos.Count == 0 || batchJobs.Count == 0)
                            continue;

                        didAnyWork = true;
                        string batchLabel = string.Join(@", ", activeBatchCombos.Select(c => ModStarRatingKey.FormatDisplayLabel(c.Key)));
                        string? queuedNext = cursor < queue.Count ? ModStarRatingKey.FormatDisplayLabel(queue[cursor].Key) : null;

                        setIdleState(
                            IdlePrecalcState.Running,
                            activeBatchCombos[0].Key,
                            batchLabel,
                            queuedNext,
                            primaryAlreadyCached,
                            totalEligible);

                        var (_, bgWorkers, gentleSleep) = getThreadBudgets();
                        using var batchCts = CancellationTokenSource.CreateLinkedTokenSource(disposeCts.Token);
                        bool aborted = false;

                        executeBatchParallelJobs(
                            batchJobs,
                            detachedRuleset,
                            activeBatchCombos,
                            calcVersion,
                            bgWorkers,
                            ThreadPriority.Lowest,
                            gentleSleep,
                            batchCts.Token,
                            abortCheck: () =>
                            {
                                bool shouldAbort = IsIdlePrecalcPaused || isActiveRunning() || (getCurrentRuleset()?.ShortName != detachedRuleset.ShortName);
                                if (shouldAbort)
                                    aborted = true;
                                return shouldAbort;
                            });

                        store.Save(storage);

                        if (!aborted && !disposeCts.IsCancellationRequested && !isGameplayPaused())
                        {
                            lock (activeLock)
                            {
                                foreach (var doneCombo in activeBatchCombos)
                                {
                                    var completedTuple = (doneCombo.Key.RulesetShortName, doneCombo.Key.CanonicalMods, doneCombo.AllowConverted);
                                    completedCombos.Add(completedTuple);
                                    completedTotals[completedTuple] = totalEligible;
                                    deferredCombos.RemoveAll(q => q.Key == doneCombo.Key && q.AllowConverted == doneCombo.AllowConverted);
                                }
                            }
                        }
                    }

                    var endPauseReason = getIdlePauseReason();
                    setIdleState(endPauseReason);

                    // Once the active mode's queue is complete, sleep at 0% CPU until woken by a new event.
                    WaitHandle.WaitAny(new WaitHandle[] { disposeCts.Token.WaitHandle, wakeBackgroundEvent }, didAnyWork ? 500 : 5000);
                }
            }
            catch (OperationCanceledException)
            {
            }
            catch (Exception e)
            {
                Logger.Log($"[ModStarRatingSweeper] Background calculation loop stopped: {e.Message}");
            }
        }

        private bool IsComboMarkedCompleteFor(ModComboKey key, bool allowConverted)
        {
            lock (activeLock)
                return completedCombos.Contains((key.RulesetShortName, key.CanonicalMods, allowConverted));
        }

        private List<QueuedCombo> buildBackgroundQueueForRuleset(RulesetInfo detachedRuleset, Ruleset rulesetInstance, bool allowConverted)
        {
            var queue = new List<QueuedCombo>();
            var seen = new HashSet<(string Ruleset, string Mods, bool AllowConverted)>();

            lock (activeLock)
            {
                foreach (var q in deferredCombos)
                {
                    if (!string.Equals(q.Key.RulesetShortName, detachedRuleset.ShortName, StringComparison.Ordinal))
                        continue;

                    var tuple = (q.Key.RulesetShortName, q.Key.CanonicalMods, q.AllowConverted);
                    if (completedCombos.Contains(tuple) || !seen.Add(tuple))
                        continue;

                    queue.Add(q);
                }
            }

            var presetCandidates = new List<Mod[]>();
            if (allowConverted)
                presetCandidates.Add(Array.Empty<Mod>());
            presetCandidates.AddRange(ModStarRatingKey.GetStandardPresets(rulesetInstance));

            foreach (var presetMods in presetCandidates)
            {
                var key = ModStarRatingKey.Build(detachedRuleset, presetMods);
                var tuple = (key.RulesetShortName, key.CanonicalMods, allowConverted);

                bool alreadyComplete;
                lock (activeLock)
                    alreadyComplete = completedCombos.Contains(tuple);

                if (alreadyComplete || !seen.Add(tuple))
                    continue;

                queue.Add(new QueuedCombo(detachedRuleset, presetMods, key, allowConverted));
            }

            return queue;
        }

        private IdlePrecalcState getIdlePauseReason()
        {
            if (IsIdlePrecalcPaused)
                return IdlePrecalcState.PausedByUser;
            if (isActiveRunning())
                return IdlePrecalcState.PausedByActiveSweep;
            if (isGameplayPaused())
                return IdlePrecalcState.PausedByGameplay;
            return IdlePrecalcState.Idle;
        }

        private void setIdleState(
            IdlePrecalcState state,
            ModComboKey? key = null,
            string? batchLabel = null,
            string? queuedNextLabel = null,
            int alreadyCached = 0,
            int totalEligible = 0)
        {
            bool changed;

            lock (idleLock)
            {
                changed = idleState != state
                          || idleKey != key
                          || !string.Equals(idleBatchLabel, batchLabel, StringComparison.Ordinal)
                          || !string.Equals(idleQueuedNextLabel, queuedNextLabel, StringComparison.Ordinal);

                idleState = state;
                idleKey = key;
                idleBatchLabel = batchLabel;
                idleQueuedNextLabel = queuedNextLabel;
                idleAlreadyCached = alreadyCached;
                idleTotalEligible = totalEligible;

                if (state != IdlePrecalcState.Running)
                    Interlocked.Exchange(ref idleDone, 0);
                else
                    Interlocked.Exchange(ref idleDone, 0);
            }

            if (changed)
                StateChanged?.Invoke();
        }

        public ModStarRatingStatusSnapshot GetStatusSnapshot(
            RulesetInfo? ruleset,
            IReadOnlyList<Mod>? mods,
            bool allowConverted,
            bool sortUsesEffectiveStars,
            IReadOnlyDictionary<string, int>? liveCalcVersions)
        {
            if (ruleset == null)
                return ModStarRatingStatusSnapshot.Empty;

            var key = ModStarRatingKey.Build(ruleset, mods);
            string rulesetDisplay = ModStarRatingKey.FormatRulesetDisplayName(key.RulesetShortName);
            bool supportsConverts = ModStarRatingKey.RulesetHasConverts(key.RulesetShortName);
            bool effectiveAllowConverted = allowConverted && supportsConverts;
            string displayLabel = ModStarRatingKey.FormatDisplayLabel(key);

            ModStarRatingState state;
            int currentDone = 0;
            int currentTotal = 0;
            int savedCountForCombo = 0;

            if (!key.IsPersistable)
            {
                state = ModStarRatingState.LiveOnly;
            }
            else if (ModStarRatingKey.IsNoMod(key) && !effectiveAllowConverted)
            {
                state = ModStarRatingState.ExactNative;
            }
            else
            {
                lock (activeLock)
                {
                    if (activeRunning && activeKey == key)
                    {
                        if (activeScanning)
                        {
                            state = ModStarRatingState.Scanning;
                        }
                        else
                        {
                            state = ModStarRatingState.ActiveSweep;
                            currentTotal = activeTotalEligible;
                            currentDone = Math.Min(activeTotalEligible, activeAlreadyCached + Volatile.Read(ref activeDone));
                        }
                    }
                    else if (completedCombos.Contains((key.RulesetShortName, key.CanonicalMods, effectiveAllowConverted)))
                    {
                        state = ModStarRatingState.ExactCached;
                        if (completedTotals.TryGetValue((key.RulesetShortName, key.CanonicalMods, effectiveAllowConverted), out int total))
                            currentDone = currentTotal = total;
                    }
                    else if (globalPaused)
                    {
                        state = ModStarRatingState.Paused;
                    }
                    else
                    {
                        state = ModStarRatingState.NotStarted;
                    }
                }

                if (state is ModStarRatingState.NotStarted or ModStarRatingState.Paused
                    && liveCalcVersions != null
                    && liveCalcVersions.TryGetValue(key.RulesetShortName, out int calcVersion))
                {
                    var table = store.TryGetTable(key, calcVersion);
                    if (table != null && table.EntryCount > 0)
                    {
                        savedCountForCombo = table.EntryCount;
                        currentDone = table.EntryCount;
                        currentTotal = GetKnownEligibleCount(key.RulesetShortName);
                        if (state == ModStarRatingState.NotStarted)
                            state = ModStarRatingState.SavedUnverified;
                    }
                }
                else if (state == ModStarRatingState.ExactCached && currentTotal == 0
                         && liveCalcVersions != null
                         && liveCalcVersions.TryGetValue(key.RulesetShortName, out int exactCalcVersion))
                {
                    var table = store.TryGetTable(key, exactCalcVersion);
                    if (table != null)
                        currentDone = currentTotal = table.EntryCount;
                }
            }

            IdlePrecalcState snapIdleState;
            string? snapIdleRuleset = null;
            string? snapIdleLabel = null;
            string? snapQueuedNext = null;
            int snapIdleDone = 0;
            int snapIdleTotal = 0;

            lock (idleLock)
            {
                snapIdleState = !idleStarted
                    ? (IsIdlePrecalcPaused ? IdlePrecalcState.PausedByUser : IdlePrecalcState.Disabled)
                    : (IsIdlePrecalcPaused ? IdlePrecalcState.PausedByUser : idleState);

                if (idleState == IdlePrecalcState.Running && idleKey != null)
                {
                    snapIdleRuleset = idleKey.Value.RulesetShortName;
                    snapIdleLabel = idleBatchLabel ?? ModStarRatingKey.FormatDisplayLabel(idleKey.Value);
                    snapQueuedNext = idleQueuedNextLabel;
                    snapIdleTotal = idleTotalEligible;
                    snapIdleDone = Math.Min(idleTotalEligible, idleAlreadyCached + Volatile.Read(ref idleDone));
                }
            }

            return new ModStarRatingStatusSnapshot(
                key.RulesetShortName,
                rulesetDisplay,
                supportsConverts,
                key.CanonicalMods,
                displayLabel,
                effectiveAllowConverted,
                sortUsesEffectiveStars,
                state,
                currentDone,
                currentTotal,
                savedCountForCombo,
                snapIdleState,
                snapIdleRuleset,
                snapIdleLabel,
                snapIdleDone,
                snapIdleTotal,
                snapQueuedNext,
                IsIdlePrecalcPaused);
        }

        private bool isActiveRunning()
        {
            lock (activeLock)
                return activeRunning;
        }

        private (List<SweepJob> Missing, int TotalEligible, int AlreadyCached) collectMissingJobs(
            RulesetInfo rulesetInfo,
            ModComboKey key,
            int calcVersion,
            bool allowConverted,
            IReadOnlyList<Guid>? priorityBeatmapIds,
            CancellationToken ct)
        {
            bool isNoMod = ModStarRatingKey.IsNoMod(key);
            var existingTable = store.TryGetTable(key, calcVersion);

            var jobs = new List<SweepJob>();
            int totalEligible = 0;
            int alreadyCached = 0;

            var detachedRulesets = new Dictionary<string, RulesetInfo>(StringComparer.Ordinal);

            realmAccess.Run(r =>
            {
                foreach (var b in r.All<BeatmapInfo>())
                {
                    if (ct.IsCancellationRequested)
                        break;

                    if (b.Hidden || b.BeatmapSet == null || b.BeatmapSet.DeletePending)
                        continue;

                    if (!b.AllowGameplayWithRuleset(rulesetInfo, allowConverted))
                        continue;

                    if (isNoMod && string.Equals(b.Ruleset.ShortName, key.RulesetShortName, StringComparison.Ordinal))
                        continue;

                    string? relPath = b.Path != null ? b.BeatmapSet.GetPathForFile(b.Path) : null;
                    if (string.IsNullOrEmpty(relPath))
                        continue;

                    totalEligible++;

                    string contentKey = ModStarRatingKey.GetBeatmapContentKey(b);
                    if (existingTable != null && store.TryGetFromTable(existingTable, contentKey, out _))
                    {
                        alreadyCached++;
                        continue;
                    }

                    string rsShort = b.Ruleset.ShortName;
                    if (!detachedRulesets.TryGetValue(rsShort, out var detachedRs))
                    {
                        detachedRs = b.Ruleset.Detach();
                        detachedRulesets[rsShort] = detachedRs;
                    }

                    var meta = new SyncDecodedWorkingBeatmap.BeatmapSweepMeta(
                        b.ID,
                        b.OnlineID,
                        b.StarRating,
                        detachedRs,
                        b.Hash,
                        b.MD5Hash);

                    jobs.Add(new SweepJob(b.ID, contentKey, relPath, meta));
                }
            });

            lock (activeLock)
                knownEligibleByRuleset[key.RulesetShortName] = totalEligible;

            if (priorityBeatmapIds != null && priorityBeatmapIds.Count > 0 && jobs.Count > 1)
            {
                var priorityOrder = new Dictionary<Guid, int>(priorityBeatmapIds.Count);
                for (int i = 0; i < priorityBeatmapIds.Count; i++)
                    priorityOrder.TryAdd(priorityBeatmapIds[i], i);

                jobs.Sort((a, b) =>
                {
                    int pa = priorityOrder.TryGetValue(a.Id, out int ia) ? ia : int.MaxValue;
                    int pb = priorityOrder.TryGetValue(b.Id, out int ib) ? ib : int.MaxValue;
                    return pa.CompareTo(pb);
                });
            }

            return (jobs, totalEligible, alreadyCached);
        }

        private (List<BatchSweepJob> Jobs, int TotalEligible, int PrimaryAlreadyCached, HashSet<QueuedCombo> AlreadyComplete) collectBatchMissingJobs(
            RulesetInfo rulesetInfo,
            IReadOnlyList<QueuedCombo> batch,
            int calcVersion,
            bool allowConverted,
            CancellationToken ct)
        {
            var tables = new ModStarRatingStore.ComboTable?[batch.Count];
            var isNoModFlags = new bool[batch.Count];
            var missingCounts = new int[batch.Count];

            for (int i = 0; i < batch.Count; i++)
            {
                tables[i] = store.TryGetTable(batch[i].Key, calcVersion);
                isNoModFlags[i] = ModStarRatingKey.IsNoMod(batch[i].Key);
            }

            var jobs = new List<BatchSweepJob>();
            int totalEligible = 0;
            int primaryAlreadyCached = 0;
            var detachedRulesets = new Dictionary<string, RulesetInfo>(StringComparer.Ordinal);

            realmAccess.Run(r =>
            {
                foreach (var b in r.All<BeatmapInfo>())
                {
                    if (ct.IsCancellationRequested)
                        break;

                    if (b.Hidden || b.BeatmapSet == null || b.BeatmapSet.DeletePending)
                        continue;

                    if (!b.AllowGameplayWithRuleset(rulesetInfo, allowConverted))
                        continue;

                    string? relPath = b.Path != null ? b.BeatmapSet.GetPathForFile(b.Path) : null;
                    if (string.IsNullOrEmpty(relPath))
                        continue;

                    totalEligible++;
                    string contentKey = ModStarRatingKey.GetBeatmapContentKey(b);
                    bool sameRuleset = string.Equals(b.Ruleset.ShortName, rulesetInfo.ShortName, StringComparison.Ordinal);

                    int mask = 0;

                    for (int i = 0; i < batch.Count; i++)
                    {
                        if (isNoModFlags[i] && sameRuleset)
                            continue;

                        if (tables[i] != null && store.TryGetFromTable(tables[i]!, contentKey, out _))
                        {
                            if (i == 0)
                                primaryAlreadyCached++;
                            continue;
                        }

                        mask |= 1 << i;
                        missingCounts[i]++;
                    }

                    if (mask == 0)
                        continue;

                    string rsShort = b.Ruleset.ShortName;
                    if (!detachedRulesets.TryGetValue(rsShort, out var detachedRs))
                    {
                        detachedRs = b.Ruleset.Detach();
                        detachedRulesets[rsShort] = detachedRs;
                    }

                    var meta = new SyncDecodedWorkingBeatmap.BeatmapSweepMeta(
                        b.ID,
                        b.OnlineID,
                        b.StarRating,
                        detachedRs,
                        b.Hash,
                        b.MD5Hash);

                    jobs.Add(new BatchSweepJob(contentKey, relPath, meta, mask));
                }
            });

            lock (activeLock)
                knownEligibleByRuleset[rulesetInfo.ShortName] = totalEligible;

            var completed = new HashSet<QueuedCombo>();
            for (int i = 0; i < batch.Count; i++)
            {
                if (missingCounts[i] == 0)
                    completed.Add(batch[i]);
            }

            return (jobs, totalEligible, primaryAlreadyCached, completed);
        }

        private readonly record struct ParallelExecResult(
            int Computed,
            int Failed,
            int SaveCount,
            double TotalSaveMs,
            int YieldCount,
            double TotalYieldMs,
            double TotalDecodeMs,
            double TotalCalcMs);

        private ParallelExecResult executeParallelJobs(
            List<SweepJob> jobs,
            RulesetInfo rulesetInfo,
            Mod[] mods,
            ModComboKey key,
            int calcVersion,
            bool isStandardPreset,
            int workerCount,
            ThreadPriority priority,
            bool gentleSleep,
            CancellationToken ct,
            long tokenId)
        {
            int nextIndex = -1;
            int computed = 0;
            int failed = 0;
            int saveCount = 0;
            long totalSaveTicks = 0;
            int yieldCount = 0;
            long totalYieldTicks = 0;
            long totalDecodeTicks = 0;
            long totalCalcTicks = 0;
            var threads = new Thread[workerCount];

            for (int w = 0; w < workerCount; w++)
            {
                var workerMods = mods.Select(m => m.DeepClone()).ToArray();
                var workerRuleset = rulesetInfo.CreateInstance();

                threads[w] = new Thread(() =>
                {
                    if (workerRuleset == null)
                        return;

                    while (!ct.IsCancellationRequested)
                    {
                        if (!waitWhileGameplayPaused(ct, null))
                            return;

                        int idx = Interlocked.Increment(ref nextIndex);
                        if (idx >= jobs.Count)
                            return;

                        var job = jobs[idx];
                        jobs[idx] = default;

                        try
                        {
                            long epoch = store.GetInvalidationEpoch(job.ContentKey);

                            long decT0 = Stopwatch.GetTimestamp();
                            using var stream = storage.GetStream(Path.Combine(@"files", job.RelPath));
                            if (stream == null)
                            {
                                Interlocked.Increment(ref failed);
                                continue;
                            }

                            var working = SyncDecodedWorkingBeatmap.DecodeFromStream(stream, job.Meta, workerRuleset);
                            if (working == null)
                            {
                                Interlocked.Increment(ref failed);
                                continue;
                            }
                            Interlocked.Add(ref totalDecodeTicks, Stopwatch.GetElapsedTime(decT0).Ticks);

                            long calcT0 = Stopwatch.GetTimestamp();
                            double stars = workerRuleset.CreateDifficultyCalculator(working).Calculate(workerMods, ct).StarRating;
                            Interlocked.Add(ref totalCalcTicks, Stopwatch.GetElapsedTime(calcT0).Ticks);

                            store.TrySet(job.ContentKey, key, calcVersion, stars, epoch, isStandardPreset);

                            int c = Interlocked.Increment(ref computed);
                            if (activeSweepTokenId == tokenId)
                                Interlocked.Increment(ref activeDone);

                            if (c % 5000 == 0)
                                triggerAsyncSave();

                            long yldT0 = Stopwatch.GetTimestamp();
                            if (paceWorker(c, gentleSleep))
                            {
                                Interlocked.Add(ref totalYieldTicks, Stopwatch.GetElapsedTime(yldT0).Ticks);
                                Interlocked.Increment(ref yieldCount);
                            }
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch (BeatmapInvalidForRulesetException)
                        {
                            Interlocked.Increment(ref failed);
                        }
                        catch
                        {
                            Interlocked.Increment(ref failed);
                        }
                    }
                })
                {
                    Name = $@"{nameof(ModStarRatingSweeper)}-Active-{w}",
                    IsBackground = true,
                    Priority = priority,
                };
                threads[w].Start();
            }

            foreach (var t in threads)
                t.Join();

            return new ParallelExecResult(
                computed,
                failed,
                saveCount,
                TimeSpan.FromTicks(totalSaveTicks).TotalMilliseconds,
                yieldCount,
                TimeSpan.FromTicks(totalYieldTicks).TotalMilliseconds,
                TimeSpan.FromTicks(totalDecodeTicks).TotalMilliseconds,
                TimeSpan.FromTicks(totalCalcTicks).TotalMilliseconds);
        }

        private void executeBatchParallelJobs(
            List<BatchSweepJob> jobs,
            RulesetInfo rulesetInfo,
            IReadOnlyList<QueuedCombo> batchCombos,
            int calcVersion,
            int workerCount,
            ThreadPriority priority,
            bool gentleSleep,
            CancellationToken ct,
            Func<bool> abortCheck)
        {
            int nextIndex = -1;
            int totalCalcs = 0;
            var threads = new Thread[workerCount];

            for (int w = 0; w < workerCount; w++)
            {
                var workerModsPerCombo = batchCombos.Select(c => c.ClonedMods.Select(m => m.DeepClone()).ToArray()).ToArray();
                var workerKeys = batchCombos.Select(c => c.Key).ToArray();
                var isPresetFlags = batchCombos.Select(c => !ModStarRatingKey.IsNoMod(c.Key) && ModStarRatingKey.IsStandardPreset(c.Key)).ToArray();
                var workerRuleset = rulesetInfo.CreateInstance();

                threads[w] = new Thread(() =>
                {
                    if (workerRuleset == null)
                        return;

                    while (!ct.IsCancellationRequested)
                    {
                        if (abortCheck())
                            return;

                        if (!waitWhileGameplayPaused(ct, abortCheck))
                            return;

                        int idx = Interlocked.Increment(ref nextIndex);
                        if (idx >= jobs.Count)
                            return;

                        var job = jobs[idx];
                        jobs[idx] = default;

                        try
                        {
                            long epoch = store.GetInvalidationEpoch(job.ContentKey);

                            using var stream = storage.GetStream(Path.Combine(@"files", job.RelPath));
                            if (stream == null)
                                continue;

                            var working = SyncDecodedWorkingBeatmap.DecodeFromStream(stream, job.Meta, workerRuleset);
                            if (working == null)
                                continue;

                            var calculator = workerRuleset.CreateDifficultyCalculator(working);

                            for (int c = 0; c < batchCombos.Count; c++)
                            {
                                if ((job.ComboMask & (1 << c)) == 0)
                                    continue;

                                if (ct.IsCancellationRequested || abortCheck())
                                    return;

                                double stars = calculator.Calculate(workerModsPerCombo[c], ct).StarRating;
                                store.TrySet(job.ContentKey, workerKeys[c], calcVersion, stars, epoch, isPresetFlags[c]);

                                if (c == 0)
                                    Interlocked.Increment(ref idleDone);

                                int count = Interlocked.Increment(ref totalCalcs);
                                if (count % 5000 == 0)
                                    triggerAsyncSave();
                            }

                            paceWorker(totalCalcs, gentleSleep);
                        }
                        catch (OperationCanceledException)
                        {
                            return;
                        }
                        catch (BeatmapInvalidForRulesetException)
                        {
                        }
                        catch
                        {
                        }
                    }
                })
                {
                    Name = $@"{nameof(ModStarRatingSweeper)}-Bg-{w}",
                    IsBackground = true,
                    Priority = priority,
                };
                threads[w].Start();
            }

            foreach (var t in threads)
                t.Join();
        }

        private bool waitWhileGameplayPaused(CancellationToken ct, Func<bool>? abortCheck)
        {
            while (isGameplayPaused() && !ct.IsCancellationRequested)
            {
                if (abortCheck?.Invoke() == true)
                    return false;

                if (ct.WaitHandle.WaitOne(250))
                    return false;
            }

            return !ct.IsCancellationRequested;
        }

        private void triggerAsyncSave()
        {
            if (disposed || Interlocked.CompareExchange(ref asyncSaveInFlight, 1, 0) != 0)
                return;

            Task.Run(() =>
            {
                try
                {
                    store.Save(storage);
                }
                finally
                {
                    Volatile.Write(ref asyncSaveInFlight, 0);
                }
            });
        }

        private bool paceWorker(int count, bool gentleSleep)
        {
            if (isHeavyFrameRecent() && (count & 1) == 0)
            {
                Thread.Sleep(1);
                return true;
            }

            if (gentleSleep && (count & 3) == 0)
            {
                Thread.Sleep(1);
                return true;
            }

            return false;
        }

        public void Dispose()
        {
            if (disposed)
                return;

            disposed = true;
            disposeCts.Cancel();
            wakeBackgroundEvent.Set();

            lock (activeLock)
            {
                activeCts?.Cancel();
                activeCts?.Dispose();
                activeCts = null;
                activeRunning = false;
                activeScanning = false;
            }

            try
            {
                idleThread?.Join(TimeSpan.FromSeconds(2));
            }
            catch
            {
            }

            wakeBackgroundEvent.Dispose();
            disposeCts.Dispose();
        }
    }
}
