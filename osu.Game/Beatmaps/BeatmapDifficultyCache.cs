// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using osu.Framework.Allocation;
using osu.Framework.Audio.Track;
using osu.Framework.Bindables;
using osu.Framework.Development;
using osu.Framework.Extensions;
using osu.Framework.Graphics.Textures;
using osu.Framework.Lists;
using osu.Framework.Logging;
using osu.Framework.Platform;
using osu.Framework.Threading;
using osu.Game.Configuration;
using osu.Game.Database;
using osu.Game.Performance;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Scoring;
using osu.Game.Rulesets.UI;
using osu.Game.Scoring;
using osu.Game.Screens.Play;
using osu.Game.Skinning;
using osu.Game.Storyboards;
using osu.Game.Utils;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// A component which performs and acts as a central cache for difficulty calculations of beatmap/ruleset/mod combinations.
    /// Currently not persisted between game sessions.
    /// </summary>
    public partial class BeatmapDifficultyCache : MemoryCachingComponent<BeatmapDifficultyCache.DifficultyCacheLookup, StarDifficulty?>
    {
        // Too many simultaneous updates can lead to stutters. One thread seems to work fine for song select display purposes.
        private readonly ThreadedTaskScheduler updateScheduler = new ThreadedTaskScheduler(1, nameof(BeatmapDifficultyCache));

        /// <summary>
        /// All bindables that should be updated along with the current ruleset + mods.
        /// </summary>
        private readonly WeakList<BindableStarDifficulty> trackedBindables = new WeakList<BindableStarDifficulty>();

        /// <summary>
        /// Cancellation sources used by tracked bindables.
        /// </summary>
        private readonly List<CancellationTokenSource> linkedCancellationSources = new List<CancellationTokenSource>();

        /// <summary>
        /// Lock to be held when operating on <see cref="trackedBindables"/> or <see cref="linkedCancellationSources"/>.
        /// </summary>
        private readonly Lock bindableUpdateLock = new Lock();

        private CancellationTokenSource trackedUpdateCancellationSource = new CancellationTokenSource();

        [Resolved]
        private BeatmapManager beatmapManager { get; set; } = null!;

        [Resolved]
        private Bindable<RulesetInfo> currentRuleset { get; set; } = null!;

        [Resolved]
        private Bindable<IReadOnlyList<Mod>> currentMods { get; set; } = null!;

        [Resolved(CanBeNull = true)]
        private Storage? storage { get; set; }

        [Resolved(CanBeNull = true)]
        private RealmAccess? realmAccess { get; set; }

        [Resolved(CanBeNull = true)]
        private RulesetStore? rulesetStore { get; set; }

        [Resolved(CanBeNull = true)]
        private OsuConfigManager? config { get; set; }

        [Resolved(CanBeNull = true)]
        private ILocalUserPlayInfo? localUserPlayInfo { get; set; }

        [Resolved(CanBeNull = true)]
        private IHighPerformanceSessionManager? highPerformanceSessionManager { get; set; }

        private ModStarRatingStore? persistedStore;
        private ModStarRatingSweeper? sweeper;
        private IReadOnlyDictionary<string, int>? liveCalcVersions;
        private bool idlePrecalcPaused;
        private long lastHeavyFrameTicks;
        private Bindable<StarRatingCalculationPerformanceMode>? performanceModeBindable;
        private Bindable<int>? customThreadsBindable;

        protected virtual bool EnablePersistedStore => GetType() == typeof(BeatmapDifficultyCache) && !DebugUtils.IsNUnitRunning;
        protected virtual bool EnableIdlePrecalc => EnablePersistedStore;

        /// <summary>
        /// Invoked on the update thread when a full-library mod star rating sweep finishes.
        /// </summary>
        internal event Action<ModComboKey>? ActiveSweepCompleted;

        /// <summary>
        /// Invoked on the update thread when sweep/pre-calculation/store status changes.
        /// </summary>
        public event Action? ModStarRatingStateChanged;

        internal void NotifyActiveSweepCompletedForTests(ModComboKey key) => ActiveSweepCompleted?.Invoke(key);

        public double LastSidecarLoadMs => persistedStore?.LastLoadMs ?? 0;
        public long SidecarEstimatedMemoryBytes => persistedStore?.EstimatedMemoryBytes ?? 0;
        public (double ElapsedMs, int Computed, int Failed)? LastCompletedSweepSummary => sweeper?.LastCompletedSweepStats is { } s ? (s.ElapsedMs, s.Computed, s.Failed) : null;

        public (double ElapsedMs, int Computed, int Failed, int WorkerCount, int SaveCount, double TotalSaveMs, int YieldCount, double TotalYieldMs, double TotalDecodeMs, double TotalCalcMs)? LastCompletedSweepDetails =>
            sweeper?.LastCompletedSweepStats is { } s
                ? (s.ElapsedMs, s.Computed, s.Failed, s.WorkerCount, s.SaveCount, s.TotalSaveMs, s.YieldCount, s.TotalYieldMs, s.TotalDecodeMs, s.TotalCalcMs)
                : null;

        private ModSettingChangeTracker? modSettingChangeTracker;
        private ScheduledDelegate? debouncedModSettingsChange;

        /// <summary>
        /// Invoked on the update thread whenever a bindable from <see cref="GetBindableDifficulty"/> receives a difficulty for the current ruleset and mods.
        /// Invoked once per bindable update, so a beatmap tracked by multiple bindables is reported once for each of them.
        /// </summary>
        internal event Action<IBeatmapInfo, StarDifficulty>? TrackedDifficultyUpdated;

        /// <summary>
        /// Invoked on the update thread with beatmaps whose cached difficulties changed: a computed difficulty was stored (by any caller, bindable or
        /// <see cref="GetDifficultyAsync"/>), or the beatmap was invalidated (see <see cref="Invalidate(IBeatmapInfo, IBeatmapInfo)"/>).
        /// </summary>
        /// <remarks>
        /// Raised for every ruleset and mod combination, so receivers should look up the difficulty for their own ruleset and mods (for example with
        /// <see cref="GetExistingDifficulty"/>) rather than assume one changed. Changes are batched, and a beatmap may be reported without its value for
        /// any particular key having changed. Only raised after the change can be observed by lookups. Computations returning null or throwing before
        /// storage aren't reported; cancellation after successful computation does not guarantee that storage is prevented. Not raised by <see cref="MemoryCachingComponent{TLookup,TValue}.Clear"/>.
        /// </remarks>
        internal event Action<IReadOnlyCollection<BeatmapInfo>>? DifficultiesChanged;

        /// <summary>
        /// Beatmaps waiting for the next <see cref="DifficultiesChanged"/>. Guarded by <see cref="changedDifficultiesLock"/>.
        /// </summary>
        private readonly HashSet<BeatmapInfo> changedDifficulties = new HashSet<BeatmapInfo>();

        private readonly Lock changedDifficultiesLock = new Lock();

        private bool changedDifficultiesFlushScheduled;

        protected override void LoadComplete()
        {
            base.LoadComplete();

            currentRuleset.BindValueChanged(_ => Scheduler.AddOnce(updateTrackedBindables));

            currentMods.BindValueChanged(mods =>
            {
                // A change in bindable here doesn't guarantee that mods have actually changed.
                // However, we *do* want to make sure that the mod *references* are the same;
                // `SequenceEqual()` without a comparer would fall back to `IEquatable`.
                // Failing to ensure reference equality can cause setting change tracking to fail later.
                if (mods.OldValue.SequenceEqual(mods.NewValue, ReferenceEqualityComparer.Instance))
                    return;

                modSettingChangeTracker?.Dispose();
                invalidateEffectiveLookup();

                Scheduler.AddOnce(updateTrackedBindables);

                modSettingChangeTracker = new ModSettingChangeTracker(mods.NewValue);
                modSettingChangeTracker.SettingChanged += _ =>
                {
                    invalidateEffectiveLookup();
                    lock (bindableUpdateLock)
                    {
                        debouncedModSettingsChange?.Cancel();
                        debouncedModSettingsChange = Scheduler.AddDelayed(updateTrackedBindables, 100);
                    }
                };
            }, true);

            if (EnablePersistedStore && storage != null && realmAccess != null && rulesetStore != null)
            {
                var versions = new Dictionary<string, int>(StringComparer.Ordinal);
                var dummyBeatmap = new FlatWorkingBeatmap(new Beatmap());

                foreach (var ruleset in rulesetStore.AvailableRulesets)
                {
                    var instance = ruleset.CreateInstance();
                    if (instance != null)
                        versions[ruleset.ShortName] = instance.CreateDifficultyCalculator(dummyBeatmap).Version;
                }

                liveCalcVersions = versions;
                persistedStore = new ModStarRatingStore
                {
                    DeferSavesUntilLoaded = true,
                };

                if (config != null)
                {
                    performanceModeBindable = config.GetBindable<StarRatingCalculationPerformanceMode>(OsuSetting.ToriiStarRatingPerformanceMode);
                    customThreadsBindable = config.GetBindable<int>(OsuSetting.ToriiStarRatingCustomThreads);
                }

                // Offload binary sidecar load from the UI thread; sweeper awaits this before its first scan.
                var storeLoadTask = Task.Run(() =>
                {
                    persistedStore.Load(storage, versions);
                    invalidateEffectiveLookup();
                    Scheduler.AddOnce(notifyModStarRatingStateChanged);
                });

                sweeper = new ModStarRatingSweeper(
                    persistedStore,
                    storage,
                    realmAccess,
                    rulesetStore,
                    versions,
                    () => localUserPlayInfo?.PlayingState.Value == LocalUserPlayingState.Playing
                          || highPerformanceSessionManager?.IsSessionActive == true,
                    () => (performanceModeBindable?.Value ?? StarRatingCalculationPerformanceMode.Balanced, customThreadsBindable?.Value ?? 4),
                    () =>
                    {
                        long ticks = Volatile.Read(ref lastHeavyFrameTicks);
                        return ticks != 0 && Stopwatch.GetElapsedTime(ticks).TotalMilliseconds < 80.0;
                    },
                    storeLoadTask);

                sweeper.ActiveSweepCompleted += (key, _) =>
                {
                    invalidateEffectiveLookup();
                    Schedule(() => ActiveSweepCompleted?.Invoke(key));
                };
                sweeper.StateChanged += () => Scheduler.AddOnce(notifyModStarRatingStateChanged);

                if (idlePrecalcPaused)
                    sweeper.SetCalculationPaused(true);

                if (EnableIdlePrecalc)
                    sweeper.StartIdlePrecalc(() => currentRuleset.Value, () => config?.Get<bool>(OsuSetting.ShowConvertedBeatmaps) ?? true);
            }
        }

        protected override void Update()
        {
            base.Update();

            if (sweeper != null && Clock.ElapsedFrameTime > 33.0)
                Volatile.Write(ref lastHeavyFrameTicks, Stopwatch.GetTimestamp());
        }

        /// <summary>
        /// Notify this cache that a beatmap has been invalidated/updated.
        /// </summary>
        /// <param name="oldBeatmap">The old beatmap model.</param>
        /// <param name="newBeatmap">The updated beatmap model.</param>
        public void Invalidate(IBeatmapInfo oldBeatmap, IBeatmapInfo newBeatmap)
        {
            lock (bindableUpdateLock)
            {
                // Cached values are removed under the same lock as the invalidation is recorded on this beatmap's tracked bindables,
                // and deliveries read both under it too (see updateBindable()). A delivery therefore either still finds the stored value,
                // or finds none together with the recorded invalidation, never no value without it.
                base.Invalidate(lookup => lookup.BeatmapInfo.Equals(oldBeatmap));
                persistedStore?.Invalidate(oldBeatmap, newBeatmap);
                sweeper?.MarkInvalidated();

                bool trackedBindablesRefreshRequired = false;

                foreach (var bsd in trackedBindables.Where(bsd => bsd.BeatmapInfo.Equals(oldBeatmap)))
                {
                    bsd.BeatmapInfo = newBeatmap;
                    bsd.InvalidationRevision++;
                    trackedBindablesRefreshRequired = true;
                }

                if (trackedBindablesRefreshRequired)
                    Scheduler.AddOnce(updateTrackedBindables);
            }

            // Removing cached difficulties changes what lookups fall back to (stored star rating or approximation) until they're computed again.
            // Both models are reported (usually the same beatmap). Receivers identify the beatmap by them, and look up with their own model.
            if (newBeatmap is BeatmapInfo newBeatmapInfo)
                queueDifficultiesChanged(newBeatmapInfo);
            if (oldBeatmap is BeatmapInfo oldBeatmapInfo)
                queueDifficultiesChanged(oldBeatmapInfo);
        }

        protected override void OnValueStored(DifficultyCacheLookup lookup, StarDifficulty? value)
        {
            base.OnValueStored(lookup, value);

            if (persistedStore != null && liveCalcVersions != null && value != null)
            {
                var key = ModStarRatingKey.Build(lookup.Ruleset, lookup.OrderedMods);

                if (key.IsPersistable
                    && (!ModStarRatingKey.IsNoMod(key) || !lookup.BeatmapInfo.Ruleset.Equals(lookup.Ruleset))
                    && liveCalcVersions.TryGetValue(key.RulesetShortName, out int calcVersion))
                {
                    string contentKey = ModStarRatingKey.GetBeatmapContentKey(lookup.BeatmapInfo);
                    long epoch = persistedStore.GetInvalidationEpoch(contentKey);
                    persistedStore.TrySet(contentKey, key, calcVersion, value.Value.Stars, epoch, ModStarRatingKey.IsStandardPreset(key));
                }
            }

            // The stored value is what any lookup with the same key now finds, whichever caller computed it.
            queueDifficultiesChanged(lookup.BeatmapInfo);
        }

        /// <summary>
        /// Queues a beatmap for the next <see cref="DifficultiesChanged"/>. Thread-safe. Changes are batched into one update-thread callback.
        /// </summary>
        private void queueDifficultiesChanged(BeatmapInfo beatmap)
        {
            lock (changedDifficultiesLock)
            {
                changedDifficulties.Add(beatmap);

                if (changedDifficultiesFlushScheduled)
                    return;

                changedDifficultiesFlushScheduled = true;
            }

            Schedule(flushChangedDifficulties);
        }

        private void flushChangedDifficulties()
        {
            BeatmapInfo[] changed;

            lock (changedDifficultiesLock)
            {
                changed = changedDifficulties.ToArray();
                changedDifficulties.Clear();
                changedDifficultiesFlushScheduled = false;
            }

            if (changed.Length == 0)
                return;

            syncTrackedBindables(changed);
            DifficultiesChanged?.Invoke(changed);
        }

        /// <summary>
        /// Gives tracked bindables of changed beatmaps the difficulty now stored for the current ruleset and mods, if it differs from theirs.
        /// </summary>
        /// <remarks>
        /// A stored difficulty is what every new request for that key gets. A bindable can show another one while its own request is still pending (it shows
        /// a seed), or after a later store for the same key replaced the value it received. Without this, sorting and filtering (which read the stored value)
        /// could move a panel while it still displays the earlier number. Nothing is computed, only changed beatmaps are looked at, and nothing is stored,
        /// so this can't cause further changes. <see cref="TrackedDifficultyUpdated"/> isn't raised here, as <see cref="DifficultiesChanged"/> covers it.
        /// </remarks>
        private void syncTrackedBindables(BeatmapInfo[] changed)
        {
            var changedSet = new HashSet<BeatmapInfo>(changed);
            var updates = new List<(BindableStarDifficulty bindable, StarDifficulty difficulty)>();

            lock (bindableUpdateLock)
            {
                foreach (var b in trackedBindables)
                {
                    // Cancelled bindables belong to consumers that have moved on (e.g. pooled carousel panels now showing another beatmap).
                    if (b.CancellationToken.IsCancellationRequested || b.BeatmapInfo is not BeatmapInfo beatmapInfo || !changedSet.Contains(beatmapInfo))
                        continue;

                    var stored = GetExistingDifficulty(beatmapInfo, currentRuleset.Value, currentMods.Value);

                    if (stored != null && !stored.Value.Equals(b.Value))
                        updates.Add((b, stored.Value));
                }
            }

            foreach (var (bindable, difficulty) in updates)
                bindable.Value = difficulty;
        }

        /// <summary>
        /// Retrieves a bindable containing the star difficulty of a <see cref="BeatmapInfo"/> that follows the currently-selected ruleset and mods.
        /// </summary>
        /// <param name="beatmapInfo">The <see cref="BeatmapInfo"/> to get the difficulty of.</param>
        /// <param name="cancellationToken">An optional <see cref="CancellationToken"/> which stops updating the star difficulty for the given <see cref="BeatmapInfo"/>.</param>
        /// <param name="computationDelay">A delay in milliseconds before performing the </param>
        /// <returns>A bindable that is updated to contain the star difficulty when it becomes available. May be an approximation while in an initial calculating state.</returns>
        private EffectiveStarRatingLookup? cachedEffectiveLookup;
        private IRulesetInfo? cachedEffectiveLookupRuleset;
        private IReadOnlyList<Mod>? cachedEffectiveLookupMods;

        private void invalidateEffectiveLookup()
        {
            lock (bindableUpdateLock)
                cachedEffectiveLookup = null;
        }

        private EffectiveStarRatingLookup getCachedEffectiveLookup()
        {
            lock (bindableUpdateLock)
            {
                var ruleset = currentRuleset.Value;
                var mods = currentMods.Value;

                if (cachedEffectiveLookup != null
                    && ReferenceEquals(cachedEffectiveLookupRuleset, ruleset)
                    && ReferenceEquals(cachedEffectiveLookupMods, mods))
                {
                    return cachedEffectiveLookup;
                }

                cachedEffectiveLookup = CreateEffectiveStarRatingLookup(ruleset, mods);
                cachedEffectiveLookupRuleset = ruleset;
                cachedEffectiveLookupMods = mods;
                return cachedEffectiveLookup;
            }
        }

        public IBindable<StarDifficulty> GetBindableDifficulty(IBeatmapInfo beatmapInfo, CancellationToken cancellationToken = default, int computationDelay = 0)
        {
            double seed = beatmapInfo is BeatmapInfo local
                ? getCachedEffectiveLookup().GetEffectiveStarRating(local)
                : beatmapInfo.StarRating;

            var bindable = new BindableStarDifficulty(beatmapInfo, cancellationToken)
            {
                // Start with the mod-adjusted star rating (cached exact value or approximation) instead of zero.
                Value = new StarDifficulty(seed, 0)
            };

            lock (bindableUpdateLock)
            {
                var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(trackedUpdateCancellationSource.Token, cancellationToken);
                linkedCancellationSources.Add(linkedSource);

                updateBindable(bindable, currentRuleset.Value, currentMods.Value, linkedSource, computationDelay);

                trackedBindables.Add(bindable);
            }

            return bindable;
        }

        /// <summary>
        /// Retrieves the difficulty of a <see cref="IBeatmapInfo"/>.
        /// </summary>
        /// <param name="beatmapInfo">The <see cref="IBeatmapInfo"/> to get the difficulty of.</param>
        /// <param name="rulesetInfo">The <see cref="IRulesetInfo"/> to get the difficulty with.</param>
        /// <param name="mods">The <see cref="Mod"/>s to get the difficulty with.</param>
        /// <param name="cancellationToken">An optional <see cref="CancellationToken"/> which stops computing the star difficulty.</param>
        /// <param name="computationDelay">In the case a cached lookup was not possible, a value in milliseconds of to wait until performing potentially intensive lookup.</param>
        /// <returns>
        /// The requested <see cref="StarDifficulty"/>, if non-<see langword="null"/>.
        /// A <see langword="null"/> return value indicates that the difficulty process failed or was interrupted early,
        /// and as such there is no usable star difficulty value to be returned.
        /// </returns>
        public virtual Task<StarDifficulty?> GetDifficultyAsync(IBeatmapInfo beatmapInfo, IRulesetInfo? rulesetInfo = null, IEnumerable<Mod>? mods = null,
                                                                CancellationToken cancellationToken = default, int computationDelay = 0)
        {
            // In the case that the user hasn't given us a ruleset, use the beatmap's default ruleset.
            rulesetInfo ??= beatmapInfo.Ruleset;

            var localBeatmapInfo = beatmapInfo as BeatmapInfo;
            var localRulesetInfo = rulesetInfo as RulesetInfo;

            // Difficulty can only be computed if the beatmap and ruleset are locally available.
            if (localBeatmapInfo == null || localRulesetInfo == null)
            {
                // If not, fall back to the existing star difficulty (e.g. from an online source).
                return Task.FromResult<StarDifficulty?>(new StarDifficulty(beatmapInfo.StarRating, (beatmapInfo as IBeatmapOnlineInfo)?.MaxCombo ?? 0));
            }

            return GetAsync(new DifficultyCacheLookup(localBeatmapInfo, localRulesetInfo, mods), cancellationToken, computationDelay);
        }

        /// <summary>
        /// Retrieves the currently cached difficulty if available without performing an asynchronous computation.
        /// </summary>
        /// <param name="beatmapInfo">The beatmap to check.</param>
        /// <param name="rulesetInfo">The ruleset to check with.</param>
        /// <param name="mods">The mods to check with.</param>
        /// <returns>The cached <see cref="StarDifficulty"/> if available; otherwise <c>null</c>.</returns>
        public StarDifficulty? GetExistingDifficulty(IBeatmapInfo beatmapInfo, IRulesetInfo? rulesetInfo = null, IEnumerable<Mod>? mods = null)
        {
            rulesetInfo ??= beatmapInfo.Ruleset;

            if (beatmapInfo is not BeatmapInfo localBeatmapInfo || rulesetInfo is not RulesetInfo localRulesetInfo)
                return null;

            var lookup = new DifficultyCacheLookup(localBeatmapInfo, localRulesetInfo, mods);
            return CheckExists(lookup, out var existing) ? existing : null;
        }

        /// <summary>
        /// Retrieves the effective star rating for a beatmap, considering active mods and cached difficulties.
        /// An exact difficulty already cached for exactly this ruleset and these mods is preferred, with or without difficulty-altering mods.
        /// If none is cached, falls back to a fast approximation for difficulty-altering mods, or the stored star rating otherwise.
        /// </summary>
        /// <param name="beatmapInfo">The beatmap.</param>
        /// <param name="rulesetInfo">The ruleset.</param>
        /// <param name="mods">The mods.</param>
        /// <returns>The effective star rating.</returns>
        public double GetEffectiveStarRating(BeatmapInfo beatmapInfo, IRulesetInfo? rulesetInfo = null, IEnumerable<Mod>? mods = null)
        {
            // Panels display the exact difficulty once it's computed, even without difficulty-altering mods (where it can differ from the stored star rating).
            // Using the same cached value keeps sorting, filtering and grouping consistent with what is displayed. Nothing is computed here.
            var existing = GetExistingDifficulty(beatmapInfo, rulesetInfo, mods);
            if (existing != null)
                return existing.Value.Stars;

            if (TryGetPersistedStarRating(beatmapInfo, rulesetInfo, mods, out double persistedStars))
                return persistedStars;

            if ((mods == null || !ModUtils.FlattenMods(mods).Any(StarRatingApproximator.ModAffectsDifficulty))
                && (rulesetInfo == null || beatmapInfo.Ruleset.Equals(rulesetInfo)))
            {
                return beatmapInfo.StarRating;
            }

            return StarRatingApproximator.Approximate(beatmapInfo, rulesetInfo, mods);
        }

        internal bool TryGetPersistedStarRating(BeatmapInfo beatmapInfo, IRulesetInfo? rulesetInfo, IEnumerable<Mod>? mods, out double stars)
        {
            if (persistedStore == null || liveCalcVersions == null)
            {
                stars = 0;
                return false;
            }

            var targetRuleset = rulesetInfo ?? beatmapInfo.Ruleset;
            var key = ModStarRatingKey.Build(targetRuleset, mods);

            if (!liveCalcVersions.TryGetValue(key.RulesetShortName, out int calcVersion))
            {
                stars = 0;
                return false;
            }

            return persistedStore.TryGet(ModStarRatingKey.GetBeatmapContentKey(beatmapInfo), key, calcVersion, out stars);
        }

        public bool HasExactStarRating(BeatmapInfo beatmapInfo, IRulesetInfo? rulesetInfo, IEnumerable<Mod>? mods)
            => GetExistingDifficulty(beatmapInfo, rulesetInfo, mods) != null || TryGetPersistedStarRating(beatmapInfo, rulesetInfo, mods, out _);

        public virtual bool IsActiveSweepRunningFor(IRulesetInfo? ruleset, IEnumerable<Mod>? mods)
            => sweeper?.IsActiveSweepRunningFor(ruleset as RulesetInfo, mods) ?? false;

        public bool IsComboComplete(IRulesetInfo? ruleset, IEnumerable<Mod>? mods, bool allowConverted)
            => sweeper?.IsComboComplete(ruleset as RulesetInfo, mods, allowConverted) ?? false;

        internal void RequestFullLibrarySweep(IRulesetInfo? ruleset, IReadOnlyList<Mod>? mods, bool allowConverted, IReadOnlyList<Guid>? priorityBeatmapIds = null)
        {
            if (sweeper != null && ruleset is RulesetInfo localRuleset)
                sweeper.StartActiveSweep(localRuleset, mods, allowConverted, priorityBeatmapIds);
        }

        public bool IsIdlePrecalcPaused => sweeper?.IsIdlePrecalcPaused ?? idlePrecalcPaused;
        public bool IsCalculationPaused => IsIdlePrecalcPaused;

        public void SetIdlePrecalcPaused(bool paused)
        {
            idlePrecalcPaused = paused;
            sweeper?.SetIdlePrecalcPaused(paused);
            Scheduler.AddOnce(notifyModStarRatingStateChanged);
        }

        public void SetCalculationPaused(bool paused)
        {
            idlePrecalcPaused = paused;
            sweeper?.SetCalculationPaused(paused);
            Scheduler.AddOnce(notifyModStarRatingStateChanged);
        }

        public ModStarRatingStatusSnapshot GetModStarRatingStatus(
            IRulesetInfo? ruleset,
            IReadOnlyList<Mod>? mods,
            bool allowConverted,
            bool sortUsesEffectiveStars)
        {
            if (sweeper != null)
                return sweeper.GetStatusSnapshot(ruleset as RulesetInfo, mods, allowConverted, sortUsesEffectiveStars, liveCalcVersions);

            if (ruleset == null)
                return ModStarRatingStatusSnapshot.Empty;

            var key = ModStarRatingKey.Build(ruleset, mods);
            string rulesetDisplay = ModStarRatingKey.FormatRulesetDisplayName(key.RulesetShortName);
            bool supportsConverts = ModStarRatingKey.RulesetHasConverts(key.RulesetShortName);
            bool effectiveAllowConverted = allowConverted && supportsConverts;
            string displayLabel = ModStarRatingKey.FormatDisplayLabel(key);
            var state = !key.IsPersistable
                ? ModStarRatingState.LiveOnly
                : (ModStarRatingKey.IsNoMod(key) && !effectiveAllowConverted ? ModStarRatingState.ExactNative : ModStarRatingState.Unavailable);

            return new ModStarRatingStatusSnapshot(
                key.RulesetShortName,
                rulesetDisplay,
                supportsConverts,
                key.CanonicalMods,
                displayLabel,
                effectiveAllowConverted,
                sortUsesEffectiveStars,
                state,
                0,
                0,
                0,
                IdlePrecalcState.Disabled,
                null,
                null,
                0,
                0,
                null,
                idlePrecalcPaused);
        }

        public ModStarRatingStoreSummary GetModStarRatingStoreSummary()
            => persistedStore?.GetSummary(
                   liveCalcVersions,
                   sweeper != null ? (rs, _) => sweeper.GetKnownEligibleCount(rs) : null,
                   sweeper != null ? (rs, mods) => sweeper.IsComboMarkedComplete(rs, mods) : null)
               ?? ModStarRatingStoreSummary.Empty;

        public void RequestManualSweep(IRulesetInfo? ruleset, IReadOnlyList<Mod>? mods, bool allowConverted)
        {
            if (sweeper != null && ruleset is RulesetInfo localRuleset)
            {
                idlePrecalcPaused = false;
                sweeper.StartActiveSweep(localRuleset, mods, allowConverted, forceResume: true);
            }
        }

        public void SavePersistedStore()
        {
            if (storage != null)
                persistedStore?.Save(storage);
        }

        public void ClearAllIncludingPersisted(bool deleteDiskFile = false)
        {
            sweeper?.CancelActiveSweepAndReset();
            base.Clear();
            persistedStore?.Clear(deleteDiskFile, storage);
            invalidateEffectiveLookup();
            Scheduler.AddOnce(notifyModStarRatingStateChanged);
        }

        private void notifyModStarRatingStateChanged() => ModStarRatingStateChanged?.Invoke();

        /// <summary>
        /// Creates a lookup which returns the same values as <see cref="GetEffectiveStarRating"/> for many beatmaps with the same ruleset and mods.
        /// The mods are ordered, copied and checked for difficulty adjustments once, rather than for every beatmap.
        /// </summary>
        /// <param name="rulesetInfo">The ruleset.</param>
        /// <param name="mods">The mods. Their settings must not change while the lookup is in use.</param>
        internal EffectiveStarRatingLookup CreateEffectiveStarRatingLookup(IRulesetInfo? rulesetInfo, IEnumerable<Mod>? mods)
            => new EffectiveStarRatingLookup(this, rulesetInfo, mods);

        private double getEffectiveStarRating(IBeatmapInfo beatmapInfo) => beatmapInfo is BeatmapInfo localBeatmapInfo
            ? GetEffectiveStarRating(localBeatmapInfo, currentRuleset.Value, currentMods.Value)
            : beatmapInfo.StarRating;

        protected override Task<StarDifficulty?> ComputeValueAsync(DifficultyCacheLookup lookup, CancellationToken cancellationToken = default)
        {
            return Task.Factory.StartNew(() =>
            {
                if (CheckExists(lookup, out var existing))
                    return existing;

                return computeDifficulty(lookup, cancellationToken);
            }, cancellationToken, TaskCreationOptions.HideScheduler | TaskCreationOptions.RunContinuationsAsynchronously, updateScheduler);
        }

        protected override bool CacheNullValues => false;

        public Task<List<TimedDifficultyAttributes>> GetTimedDifficultyAttributesAsync(IWorkingBeatmap beatmap, Ruleset ruleset, Mod[] mods, CancellationToken cancellationToken = default)
        {
            return Task.Factory.StartNew(() => ruleset.CreateDifficultyCalculator(beatmap).CalculateTimed(mods, cancellationToken),
                cancellationToken,
                TaskCreationOptions.HideScheduler | TaskCreationOptions.RunContinuationsAsynchronously,
                updateScheduler);
        }

        /// <summary>
        /// Updates all tracked <see cref="BindableStarDifficulty"/> using the current ruleset and mods.
        /// </summary>
        private void updateTrackedBindables()
        {
            lock (bindableUpdateLock)
            {
                cancelTrackedBindableUpdate();

                var effectiveLookup = CreateEffectiveStarRatingLookup(currentRuleset.Value, currentMods.Value);
                cachedEffectiveLookup = effectiveLookup;
                cachedEffectiveLookupRuleset = currentRuleset.Value;
                cachedEffectiveLookupMods = currentMods.Value;

                foreach (var b in trackedBindables)
                {
                    // Cancelled bindables belong to consumers that have moved on (e.g. pooled carousel panels now showing another beatmap).
                    if (!b.CancellationToken.IsCancellationRequested)
                    {
                        double seed = b.BeatmapInfo is BeatmapInfo local
                            ? effectiveLookup.GetEffectiveStarRating(local)
                            : b.BeatmapInfo.StarRating;

                        // Only seed when the star rating actually changes, so non-difficulty mod changes (e.g. NF) don't drop the attributes.
                        if (seed != b.Value.Stars)
                            b.Value = new StarDifficulty(seed, b.Value.MaxCombo);
                    }

                    var linkedSource = CancellationTokenSource.CreateLinkedTokenSource(trackedUpdateCancellationSource.Token, b.CancellationToken);
                    linkedCancellationSources.Add(linkedSource);

                    updateBindable(b, currentRuleset.Value, currentMods.Value, linkedSource);
                }
            }
        }

        /// <summary>
        /// Cancels the existing update of all tracked <see cref="BindableStarDifficulty"/> via <see cref="updateTrackedBindables"/>.
        /// </summary>
        private void cancelTrackedBindableUpdate()
        {
            lock (bindableUpdateLock)
            {
                debouncedModSettingsChange?.Cancel();
                debouncedModSettingsChange = null;

                trackedUpdateCancellationSource.Cancel();
                trackedUpdateCancellationSource = new CancellationTokenSource();

                foreach (var c in linkedCancellationSources)
                    c.Dispose();

                linkedCancellationSources.Clear();
            }
        }

        /// <summary>
        /// Updates the value of a <see cref="BindableStarDifficulty"/> with a given ruleset + mods.
        /// </summary>
        /// <param name="bindable">The <see cref="BindableStarDifficulty"/> to update.</param>
        /// <param name="rulesetInfo">The <see cref="IRulesetInfo"/> to update with.</param>
        /// <param name="mods">The <see cref="Mod"/>s to update with.</param>
        /// <param name="linkedCancellationTokenSource">
        /// A cancellation token source that may be used to cancel this update.
        /// This token will be cancelled in one of two scenarios:
        /// <list type="bullet">
        /// <item>The owner of the bindable has requested the cancellation.</item>
        /// <item>An <see cref="Invalidate"/> call has been issued, and as such ongoing calculations must be aborted to avoid stale values being potentially written to bindables.</item>
        /// </list>
        /// </param>
        /// <param name="computationDelay">In the case a cached lookup was not possible, a value in milliseconds of to wait until performing potentially intensive lookup.</param>
        /// <remarks>Must be called with <see cref="bindableUpdateLock"/> held (as both callers do), so the invalidation revision is read consistently.</remarks>
        private void updateBindable(BindableStarDifficulty bindable, IRulesetInfo? rulesetInfo, IEnumerable<Mod>? mods, CancellationTokenSource linkedCancellationTokenSource, int computationDelay = 0)
        {
            // The bindable's beatmap may be replaced by Invalidate() before this completes, so report the beatmap this computation was for.
            var beatmapInfo = bindable.BeatmapInfo;
            var requestedRuleset = rulesetInfo ?? beatmapInfo.Ruleset;
            var requestedMods = DifficultyCacheLookup.OrderMods(mods);

            // Whether this bindable's beatmap is invalidated after this request starts is detected by this changing (see Invalidate()).
            int requestRevision = bindable.InvalidationRevision;

            // GetDifficultyAsync will fall back to existing data from IBeatmapInfo if not locally available
            // (contrary to GetAsync)
            GetDifficultyAsync(beatmapInfo, requestedRuleset, requestedMods, linkedCancellationTokenSource.Token, computationDelay)
                .ContinueWith(task =>
                    {
                        // We're on a threadpool thread, but we should exit back to the update thread so consumers can safely handle value-changed events.
                        Schedule(() =>
                        {
                            if (!linkedCancellationTokenSource.IsCancellationRequested)
                            {
                                StarDifficulty? starDifficulty = task.GetResultSafely();
                                var selectedRuleset = currentRuleset.Value ?? bindable.BeatmapInfo.Ruleset;
                                var selectedMods = DifficultyCacheLookup.OrderMods(currentMods.Value);

                                // A setting can change before its debounced cancellation runs. Never deliver the old key then.
                                bool requestIsCurrent = bindable.BeatmapInfo.Equals(beatmapInfo)
                                                        && requestedRuleset.Equals(selectedRuleset)
                                                        && requestedMods.SequenceEqual(selectedMods);

                                if (requestIsCurrent)
                                {
                                    if (beatmapInfo is BeatmapInfo localBeatmap && requestedRuleset is RulesetInfo localRuleset)
                                    {
                                        StarDifficulty? published;
                                        bool invalidatedSinceRequest;

                                        // Read together, under the lock Invalidate() removes values and records invalidations under.
                                        lock (bindableUpdateLock)
                                        {
                                            published = GetExistingDifficulty(localBeatmap, localRuleset, requestedMods);
                                            invalidatedSinceRequest = bindable.InvalidationRevision != requestRevision;
                                        }

                                        // A later same-key store can win while this delivery waits. Agree with the actual current publication,
                                        // including its attributes, not the captured task result. This does not promise cache freshness.
                                        if (published != null)
                                            starDifficulty = published;
                                        // A value removed by an invalidation of this beatmap must not be resurrected by a delayed successful completion.
                                        // The effective fallback is delivered instead, until the refresh which that invalidation scheduled delivers a new value.
                                        else if (starDifficulty != null && invalidatedSinceRequest)
                                            starDifficulty = new StarDifficulty(getEffectiveStarRating(bindable.BeatmapInfo), bindable.Value.MaxCombo);

                                        // Otherwise, a non-null result which nothing has removed is delivered as returned. That includes results of
                                        // GetDifficultyAsync() overrides which don't store them. A failed/null computation keeps the existing seed, as before.
                                    }

                                    if (starDifficulty != null)
                                    {
                                        bindable.Value = starDifficulty.Value;
                                        TrackedDifficultyUpdated?.Invoke(beatmapInfo, starDifficulty.Value);
                                    }
                                }
                            }

                            // Once the linked cancellation token source is of no remaining use to anybody, clean it up.
                            lock (bindableUpdateLock)
                            {
                                linkedCancellationSources.Remove(linkedCancellationTokenSource);
                                linkedCancellationTokenSource.Dispose();
                            }
                        });
                    },
                    // This continuation MUST run even if the antecedent `GetDifficultyAsync()` call was canceled in order to clean up `linkedCancellationTokenSource`.
                    // Due to this, `ContinueWith()` CANNOT accept `linkedCancellationTokenSource.Token` here, because if it did, then in an event of a cancellation,
                    // the continuation would never be scheduled for execution.
                    CancellationToken.None);
        }

        /// <summary>
        /// Computes the difficulty defined by a <see cref="DifficultyCacheLookup"/> key, and stores it to the timed cache.
        /// </summary>
        /// <param name="key">The <see cref="DifficultyCacheLookup"/> that defines the computation parameters.</param>
        /// <param name="cancellationToken">The cancellation token.</param>
        /// <returns>The <see cref="StarDifficulty"/>.</returns>
        private StarDifficulty? computeDifficulty(in DifficultyCacheLookup key, CancellationToken cancellationToken = default)
        {
            // In the case that the user hasn't given us a ruleset, use the beatmap's default ruleset.
            var beatmapInfo = key.BeatmapInfo;
            var rulesetInfo = key.Ruleset;

            try
            {
                var ruleset = rulesetInfo.CreateInstance();
                Debug.Assert(ruleset != null);

                PlayableCachedWorkingBeatmap workingBeatmap = new PlayableCachedWorkingBeatmap(beatmapManager.GetWorkingBeatmap(key.BeatmapInfo));
                IBeatmap playableBeatmap = workingBeatmap.GetPlayableBeatmap(ruleset.RulesetInfo, key.OrderedMods, cancellationToken);

                var difficulty = ruleset.CreateDifficultyCalculator(workingBeatmap).Calculate(key.OrderedMods, cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();

                var performanceCalculator = ruleset.CreatePerformanceCalculator();
                if (performanceCalculator == null)
                    return new StarDifficulty(difficulty, new PerformanceAttributes());

                ScoreProcessor scoreProcessor = ruleset.CreateScoreProcessor();
                scoreProcessor.Mods.Value = key.OrderedMods;
                scoreProcessor.ApplyBeatmap(playableBeatmap);
                cancellationToken.ThrowIfCancellationRequested();

                ScoreInfo perfectScore = new ScoreInfo(key.BeatmapInfo, ruleset.RulesetInfo)
                {
                    Passed = true,
                    Accuracy = 1,
                    Mods = key.OrderedMods,
                    MaxCombo = scoreProcessor.MaximumCombo,
                    Combo = scoreProcessor.MaximumCombo,
                    TotalScore = scoreProcessor.MaximumTotalScore,
                    Statistics = scoreProcessor.MaximumStatistics,
                    MaximumStatistics = scoreProcessor.MaximumStatistics
                };

                var performance = performanceCalculator.Calculate(perfectScore, difficulty);
                cancellationToken.ThrowIfCancellationRequested();

                return new StarDifficulty(difficulty, performance);
            }
            catch (OperationCanceledException)
            {
                // no need to log, cancellations are expected as part of normal operation.
                return null;
            }
            catch (BeatmapInvalidForRulesetException invalidForRuleset)
            {
                if (rulesetInfo.Equals(beatmapInfo.Ruleset))
                    Logger.Error(invalidForRuleset, $"Failed to convert {beatmapInfo.OnlineID} to the beatmap's default ruleset ({beatmapInfo.Ruleset}).");

                return null;
            }
            catch (Exception unknownException)
            {
                Logger.Error(unknownException, "Failed to calculate beatmap difficulty");

                return null;
            }
        }

        protected override void Dispose(bool isDisposing)
        {
            base.Dispose(isDisposing);

            modSettingChangeTracker?.Dispose();

            cancelTrackedBindableUpdate();
            sweeper?.Dispose();
            if (storage != null)
                persistedStore?.Save(storage);
            updateScheduler.Dispose();
        }

        public readonly struct DifficultyCacheLookup : IEquatable<DifficultyCacheLookup>
        {
            public readonly BeatmapInfo BeatmapInfo;
            public readonly RulesetInfo Ruleset;
            public readonly Mod[] OrderedMods;

            public DifficultyCacheLookup(BeatmapInfo beatmapInfo, RulesetInfo? ruleset, IEnumerable<Mod>? mods)
                : this(beatmapInfo, ruleset, OrderMods(mods))
            {
            }

            /// <param name="beatmapInfo">The beatmap.</param>
            /// <param name="ruleset">The ruleset.</param>
            /// <param name="orderedMods">Mods returned by <see cref="OrderMods"/>. Used as-is, without ordering or copying.</param>
            private DifficultyCacheLookup(BeatmapInfo beatmapInfo, RulesetInfo? ruleset, Mod[] orderedMods)
            {
                BeatmapInfo = beatmapInfo;
                // In the case that the user hasn't given us a ruleset, use the beatmap's default ruleset.
                Ruleset = ruleset ?? BeatmapInfo.Ruleset;
                OrderedMods = orderedMods;
            }

            /// <summary>
            /// Creates a lookup from mods which were already prepared by <see cref="OrderMods"/>, so many lookups can share one array.
            /// </summary>
            internal static DifficultyCacheLookup FromOrderedMods(BeatmapInfo beatmapInfo, RulesetInfo? ruleset, Mod[] orderedMods)
                => new DifficultyCacheLookup(beatmapInfo, ruleset, orderedMods);

            /// <summary>
            /// Orders and copies mods into the form stored in <see cref="OrderedMods"/>.
            /// </summary>
            internal static Mod[] OrderMods(IEnumerable<Mod>? mods)
                => mods?.OrderBy(m => m.Acronym).Select(mod => mod.DeepClone()).ToArray() ?? Array.Empty<Mod>();

            public bool Equals(DifficultyCacheLookup other)
                => BeatmapInfo.Equals(other.BeatmapInfo)
                   && Ruleset.Equals(other.Ruleset)
                   && OrderedMods.SequenceEqual(other.OrderedMods);

            public override int GetHashCode()
            {
                var hashCode = new HashCode();

                hashCode.Add(BeatmapInfo.ID);
                hashCode.Add(Ruleset.ShortName);

                foreach (var mod in OrderedMods)
                    hashCode.Add(mod);

                return hashCode.ToHashCode();
            }
        }

        /// <summary>
        /// Returns the same values as <see cref="GetEffectiveStarRating"/> for a fixed ruleset and set of mods.
        /// </summary>
        internal sealed class EffectiveStarRatingLookup
        {
            private readonly BeatmapDifficultyCache cache;
            private readonly IRulesetInfo? rulesetInfo;
            private readonly Mod[] orderedMods;
            private readonly Mod[] flattenedMods;
            private readonly double rate;
            private readonly bool modsAffectDifficulty;
            private readonly ModStarRatingStore? persistedStore;
            private readonly ModStarRatingStore.ComboTable? persistedTable;

            public EffectiveStarRatingLookup(BeatmapDifficultyCache cache, IRulesetInfo? rulesetInfo, IEnumerable<Mod>? mods)
            {
                this.cache = cache;
                this.rulesetInfo = rulesetInfo;

                if (mods != null)
                {
                    flattenedMods = ModUtils.FlattenMods(mods).ToArray();
                    modsAffectDifficulty = flattenedMods.Any(StarRatingApproximator.ModAffectsDifficulty);
                    rate = ModUtils.CalculateRateWithMods(mods);
                }
                else
                {
                    flattenedMods = Array.Empty<Mod>();
                    modsAffectDifficulty = false;
                    rate = 1.0;
                }

                // Also needed without difficulty-altering mods, as exact cached difficulties are preferred then too.
                orderedMods = DifficultyCacheLookup.OrderMods(mods);

                if (cache.persistedStore != null && cache.liveCalcVersions != null && rulesetInfo != null)
                {
                    var key = ModStarRatingKey.Build(rulesetInfo, mods);
                    if (cache.liveCalcVersions.TryGetValue(key.RulesetShortName, out int calcVersion))
                    {
                        persistedStore = cache.persistedStore;
                        persistedTable = persistedStore.TryGetTable(key, calcVersion);
                    }
                }
            }

            public double GetEffectiveStarRating(BeatmapInfo beatmapInfo)
            {
                // same as GetExistingDifficulty, but sharing one ordered copy of the mods across all lookups
                if ((rulesetInfo ?? beatmapInfo.Ruleset) is RulesetInfo localRulesetInfo
                    && cache.CheckExists(DifficultyCacheLookup.FromOrderedMods(beatmapInfo, localRulesetInfo, orderedMods), out var existing)
                    && existing != null)
                    return existing.Value.Stars;

                if (persistedStore != null)
                {
                    if (persistedTable != null && persistedStore.TryGetFromTable(persistedTable, ModStarRatingKey.GetBeatmapContentKey(beatmapInfo), out double persistedStars))
                        return persistedStars;

                    if (rulesetInfo == null && cache.TryGetPersistedStarRating(beatmapInfo, null, orderedMods, out double fallbackPersisted))
                        return fallbackPersisted;
                }

                if (!modsAffectDifficulty && (rulesetInfo == null || beatmapInfo.Ruleset.Equals(rulesetInfo)))
                    return beatmapInfo.StarRating;

                return StarRatingApproximator.Approximate(beatmapInfo, rulesetInfo, rate, flattenedMods);
            }
        }

        private class BindableStarDifficulty : Bindable<StarDifficulty>
        {
            public IBeatmapInfo BeatmapInfo;
            public readonly CancellationToken CancellationToken;

            /// <summary>
            /// Incremented each time <see cref="BeatmapInfo"/> is invalidated (see <see cref="BeatmapDifficultyCache.Invalidate(IBeatmapInfo, IBeatmapInfo)"/>).
            /// Only accessed with <see cref="BeatmapDifficultyCache.bindableUpdateLock"/> held.
            /// </summary>
            public int InvalidationRevision;

            public BindableStarDifficulty(IBeatmapInfo beatmapInfo, CancellationToken cancellationToken)
            {
                BeatmapInfo = beatmapInfo;
                CancellationToken = cancellationToken;
            }
        }

        /// <summary>
        /// A working beatmap that caches its playable representation.
        /// This is intended as single-use for when it is guaranteed that the playable beatmap can be reused.
        /// </summary>
        private class PlayableCachedWorkingBeatmap : IWorkingBeatmap
        {
            private readonly IWorkingBeatmap working;
            private IBeatmap? playable;

            public PlayableCachedWorkingBeatmap(IWorkingBeatmap working)
            {
                this.working = working;
            }

            public IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods)
                => playable ??= working.GetPlayableBeatmap(ruleset, mods);

            public IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods, CancellationToken cancellationToken)
                => playable ??= working.GetPlayableBeatmap(ruleset, mods, cancellationToken);

            IBeatmapInfo IWorkingBeatmap.BeatmapInfo => working.BeatmapInfo;
            bool IWorkingBeatmap.BeatmapLoaded => working.BeatmapLoaded;
            bool IWorkingBeatmap.TrackLoaded => working.TrackLoaded;
            IBeatmap IWorkingBeatmap.Beatmap => working.Beatmap;
            Texture IWorkingBeatmap.GetBackground() => working.GetBackground();
            Texture IWorkingBeatmap.GetPanelBackground() => working.GetPanelBackground();
            Waveform IWorkingBeatmap.Waveform => working.Waveform;
            Storyboard IWorkingBeatmap.Storyboard => working.Storyboard;
            ISkin IWorkingBeatmap.Skin => working.Skin;
            Track IWorkingBeatmap.Track => working.Track;
            Track IWorkingBeatmap.LoadTrack() => working.LoadTrack();
            Stream IWorkingBeatmap.GetStream(string storagePath) => working.GetStream(storagePath);
            void IWorkingBeatmap.BeginAsyncLoad() => working.BeginAsyncLoad();
            void IWorkingBeatmap.CancelAsyncLoad() => working.CancelAsyncLoad();
            void IWorkingBeatmap.PrepareTrackForPreview(bool looping, double? offsetFromPreviewPoint) => working.PrepareTrackForPreview(looping, offsetFromPreviewPoint);
        }
    }
}
