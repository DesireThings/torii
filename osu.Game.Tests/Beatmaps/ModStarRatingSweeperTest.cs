// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Extensions;
using osu.Framework.Platform;
using osu.Framework.Testing;
using osu.Game.Beatmaps;
using osu.Game.Database;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Catch;
using osu.Game.Rulesets.Catch.Mods;
using osu.Game.Rulesets.Mania;
using osu.Game.Rulesets.Mania.Mods;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Taiko;
using osu.Game.Rulesets.Taiko.Mods;
using osu.Game.Tests.Beatmaps.IO;
using osu.Game.Tests.Visual;

namespace osu.Game.Tests.Beatmaps
{
    [HeadlessTest]
    public partial class ModStarRatingSweeperTest : OsuTestScene
    {
        [Resolved]
        private BeatmapManager beatmapManager { get; set; } = null!;

        [Resolved]
        private RealmAccess realm { get; set; } = null!;

        [Resolved]
        private RulesetStore rulesetStore { get; set; } = null!;

        [Resolved]
        private Storage storage { get; set; } = null!;

        private BeatmapSetInfo importedSet = null!;

        [BackgroundDependencyLoader]
        private void load(OsuGameBase osu)
        {
            importedSet = BeatmapImportHelper.LoadOszIntoOsu(osu, virtualTrack: true).GetResultSafely();
        }

        [Test]
        public void TestSyncDecodedWorkingBeatmapParityAcrossRulesetsAndMods()
        {
            AddStep("verify parity across all rulesets and mods", () =>
            {
                var osuBeatmap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                var working = beatmapManager.GetWorkingBeatmap(osuBeatmap, refetch: true);

                string? relPath = realm.Run(r =>
                {
                    var live = r.Find<BeatmapInfo>(osuBeatmap.ID);
                    return live?.Path != null ? live.BeatmapSet?.GetPathForFile(live.Path) : null;
                });
                Assert.That(relPath, Is.Not.Null.And.Not.Empty);

                var cases = new (Ruleset Ruleset, Mod[] Mods)[]
                {
                    (new OsuRuleset(), Array.Empty<Mod>()),
                    (new OsuRuleset(), new Mod[] { new OsuModDoubleTime() }),
                    (new OsuRuleset(), new Mod[] { new OsuModHardRock() }),
                    (new OsuRuleset(), new Mod[] { new OsuModHidden() }),
                    (new OsuRuleset(), new Mod[] { new OsuModHalfTime() }),
                    (new OsuRuleset(), new Mod[] { new OsuModEasy() }),
                    (new OsuRuleset(), new Mod[] { new OsuModDoubleTime(), new OsuModHardRock() }),
                    (new OsuRuleset(), new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } } }),
                    (new TaikoRuleset(), new Mod[] { new TaikoModDoubleTime() }),
                    (new CatchRuleset(), new Mod[] { new CatchModHardRock() }),
                    (new ManiaRuleset(), new Mod[] { new ManiaModDoubleTime(), new ManiaModKey4() }),
                };

                foreach (var (ruleset, mods) in cases)
                {
                    double expected = ruleset.CreateDifficultyCalculator(working).Calculate(mods).StarRating;

                    using var stream = storage.GetStream(Path.Combine(@"files", relPath!));
                    Assert.That(stream, Is.Not.Null);

                    var syncWorking = SyncDecodedWorkingBeatmap.DecodeFromStream(stream!, osuBeatmap, ruleset);
                    Assert.That(syncWorking, Is.Not.Null);

                    double actual = ruleset.CreateDifficultyCalculator(syncWorking!).Calculate(mods).StarRating;
                    Assert.That(actual, Is.EqualTo(expected).Within(1e-9), $"Parity mismatch for {ruleset.RulesetInfo.ShortName} with {string.Join('+', mods.Select(m => m.Acronym))}");
                }
            });
        }

        [Test]
        public void TestSafeguard1ActiveRulesetAndConvertScoping()
        {
            ModStarRatingStore store = null!;
            ModStarRatingSweeper sweeper = null!;
            ManualResetEventSlim doneEvent = null!;
            ModStarRatingSweeper.SweepStats? stats = null;
            BeatmapInfo osuMap = null!;
            BeatmapInfo? taikoMap = null;

            AddStep("sweep taiko with allowConverted=false", () =>
            {
                store = new ModStarRatingStore();
                osuMap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                taikoMap = importedSet.Beatmaps.FirstOrDefault(b => b.Ruleset.ShortName == "taiko");

                var calcVersions = rulesetStore.AvailableRulesets.ToDictionary(
                    r => r.ShortName,
                    r => r.CreateInstance().CreateDifficultyCalculator(beatmapManager.GetWorkingBeatmap(osuMap)).Version);

                sweeper = new ModStarRatingSweeper(store, storage, realm, rulesetStore, calcVersions);
                doneEvent = new ManualResetEventSlim(false);
                sweeper.ActiveSweepCompleted += (_, s) =>
                {
                    stats = s;
                    doneEvent.Set();
                };

                var taiko = rulesetStore.GetRuleset("taiko")!;
                sweeper.StartActiveSweep(taiko, new Mod[] { new TaikoModDoubleTime() }, allowConverted: false);
            });

            AddUntilStep("taiko non-convert sweep finishes", () => !sweeper.IsActiveSweepRunningFor(rulesetStore.GetRuleset("taiko")!, new Mod[] { new TaikoModDoubleTime() }));

            AddAssert("only native taiko maps populated when allowConverted=false", () =>
            {
                var taikoDtKey = ModStarRatingKey.Build(new TaikoRuleset().RulesetInfo, new Mod[] { new TaikoModDoubleTime() });
                var osuDtKey = ModStarRatingKey.Build(new OsuRuleset().RulesetInfo, new Mod[] { new OsuModDoubleTime() });

                if (taikoMap != null)
                    Assert.That(store.TryGet(ModStarRatingKey.GetBeatmapContentKey(taikoMap), taikoDtKey, 20260621, out _), Is.True);

                Assert.That(store.TryGet(ModStarRatingKey.GetBeatmapContentKey(osuMap), taikoDtKey, 20260621, out _), Is.False);
                Assert.That(store.TryGet(ModStarRatingKey.GetBeatmapContentKey(osuMap), osuDtKey, 20260621, out _), Is.False);
                return true;
            });

            AddStep("sweep taiko DT with allowConverted=true", () =>
            {
                stats = null;
                doneEvent.Reset();
                var taiko = rulesetStore.GetRuleset("taiko")!;
                sweeper.StartActiveSweep(taiko, new Mod[] { new TaikoModDoubleTime() }, allowConverted: true);
            });

            AddUntilStep("taiko convert sweep completes", () => doneEvent.IsSet);

            AddAssert("osu beatmap converted into taiko DT table while osu DT stays empty", () =>
            {
                var taikoDtKey = ModStarRatingKey.Build(new TaikoRuleset().RulesetInfo, new Mod[] { new TaikoModDoubleTime() });
                var osuDtKey = ModStarRatingKey.Build(new OsuRuleset().RulesetInfo, new Mod[] { new OsuModDoubleTime() });

                Assert.That(stats, Is.Not.Null);
                Assert.That(stats!.Value.Computed, Is.GreaterThan(0));
                Assert.That(store.TryGet(ModStarRatingKey.GetBeatmapContentKey(osuMap), taikoDtKey, 20260621, out _), Is.True);
                Assert.That(store.TryGet(ModStarRatingKey.GetBeatmapContentKey(osuMap), osuDtKey, 20260621, out _), Is.False);

                sweeper.Dispose();
                return true;
            });
        }

        [Test]
        public void TestSafeguard2InvalidationAndCancellation()
        {
            ModStarRatingStore store = null!;
            ModStarRatingSweeper sweeper = null!;
            ManualResetEventSlim hrDone = null!;

            AddStep("start DT sweep then immediately supersede with HR sweep", () =>
            {
                store = new ModStarRatingStore();
                var osuMap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                var calcVersions = rulesetStore.AvailableRulesets.ToDictionary(
                    r => r.ShortName,
                    r => r.CreateInstance().CreateDifficultyCalculator(beatmapManager.GetWorkingBeatmap(osuMap)).Version);

                sweeper = new ModStarRatingSweeper(store, storage, realm, rulesetStore, calcVersions);
                hrDone = new ManualResetEventSlim(false);
                sweeper.ActiveSweepCompleted += (key, _) =>
                {
                    if (key.CanonicalMods == "HR")
                        hrDone.Set();
                };

                var osu = rulesetStore.GetRuleset("osu")!;
                sweeper.StartActiveSweep(osu, new Mod[] { new OsuModDoubleTime() }, allowConverted: false);
                sweeper.StartActiveSweep(osu, new Mod[] { new OsuModHardRock() }, allowConverted: false);
            });

            AddUntilStep("HR sweep completes", () => hrDone.IsSet);

            AddAssert("HR populated and invalidate clears + prevents stale TrySet", () =>
            {
                var osuMap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                string contentKey = ModStarRatingKey.GetBeatmapContentKey(osuMap);
                var hrKey = ModStarRatingKey.Build(new OsuRuleset().RulesetInfo, new Mod[] { new OsuModHardRock() });

                Assert.That(store.TryGet(contentKey, hrKey, 20260621, out _), Is.True);

                long oldEpoch = store.GetInvalidationEpoch(contentKey);
                store.Invalidate(osuMap, osuMap);
                sweeper.MarkInvalidated();

                Assert.That(store.TryGet(contentKey, hrKey, 20260621, out _), Is.False);
                Assert.That(store.TrySet(contentKey, hrKey, 20260621, 99.0, oldEpoch, isStandardPreset: true), Is.False);
                Assert.That(store.TryGet(contentKey, hrKey, 20260621, out _), Is.False);

                sweeper.Dispose();
                return true;
            });
        }

        [Test]
        public void TestStatusSnapshotTransitionsAndPauseReset()
        {
            ModStarRatingStore store = null!;
            ModStarRatingSweeper sweeper = null!;
            Dictionary<string, int> calcVersions = null!;
            ManualResetEventSlim dtDone = null!;
            int stateChanges = 0;

            AddStep("create sweeper and verify initial snapshot states", () =>
            {
                store = new ModStarRatingStore();
                var osuMap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                calcVersions = rulesetStore.AvailableRulesets.ToDictionary(
                    r => r.ShortName,
                    r => r.CreateInstance().CreateDifficultyCalculator(beatmapManager.GetWorkingBeatmap(osuMap)).Version);

                sweeper = new ModStarRatingSweeper(store, storage, realm, rulesetStore, calcVersions);
                sweeper.StateChanged += () => Interlocked.Increment(ref stateChanges);

                var osu = rulesetStore.GetRuleset("osu")!;

                var nomodSnap = sweeper.GetStatusSnapshot(osu, Array.Empty<Mod>(), allowConverted: false, sortUsesEffectiveStars: true, calcVersions);
                Assert.That(nomodSnap.State, Is.EqualTo(ModStarRatingState.ExactNative));
                Assert.That(nomodSnap.DisplayModLabel, Is.EqualTo("No Mods"));
                Assert.That(nomodSnap.RulesetDisplayName, Is.EqualTo("Torii"));

                // Video bug #1 fix: Torii NoMod with allowConverted=true must still be ExactNative (not 0/0 ExactCached).
                var nomodConvertsSnap = sweeper.GetStatusSnapshot(osu, Array.Empty<Mod>(), allowConverted: true, sortUsesEffectiveStars: true, calcVersions);
                Assert.That(nomodConvertsSnap.State, Is.EqualTo(ModStarRatingState.ExactNative));

                var randomSnap = sweeper.GetStatusSnapshot(osu, new Mod[] { new OsuModRandom() }, allowConverted: false, sortUsesEffectiveStars: true, calcVersions);
                Assert.That(randomSnap.State, Is.EqualTo(ModStarRatingState.LiveOnly));

                var dtBefore = sweeper.GetStatusSnapshot(osu, new Mod[] { new OsuModDoubleTime() }, allowConverted: false, sortUsesEffectiveStars: true, calcVersions);
                Assert.That(dtBefore.State, Is.EqualTo(ModStarRatingState.NotStarted));

                sweeper.SetCalculationPaused(true);
                var pausedSnap = sweeper.GetStatusSnapshot(osu, Array.Empty<Mod>(), allowConverted: false, sortUsesEffectiveStars: true, calcVersions);
                Assert.That(pausedSnap.IsIdlePausedByUser, Is.True);
                Assert.That(pausedSnap.IdleState, Is.EqualTo(IdlePrecalcState.PausedByUser));

                dtDone = new ManualResetEventSlim(false);
                sweeper.ActiveSweepCompleted += (key, _) =>
                {
                    if (key.CanonicalMods == "DT")
                        dtDone.Set();
                };
                sweeper.StartActiveSweep(osu, new Mod[] { new OsuModDoubleTime() }, allowConverted: false, forceResume: true);
            });

            AddUntilStep("DT sweep completes", () => dtDone.IsSet);

            AddAssert("DT snapshot is ExactCached and CancelActiveSweepAndReset resets to SavedUnverified", () =>
            {
                var osu = rulesetStore.GetRuleset("osu")!;
                var dtSnap = sweeper.GetStatusSnapshot(osu, new Mod[] { new OsuModDoubleTime() }, allowConverted: false, sortUsesEffectiveStars: true, calcVersions);
                Assert.That(dtSnap.State, Is.EqualTo(ModStarRatingState.ExactCached));
                Assert.That(dtSnap.CurrentTotal, Is.GreaterThan(0));
                Assert.That(dtSnap.CurrentDone, Is.EqualTo(dtSnap.CurrentTotal));
                Assert.That(Volatile.Read(ref stateChanges), Is.GreaterThan(0));

                sweeper.CancelActiveSweepAndReset();
                var afterReset = sweeper.GetStatusSnapshot(osu, new Mod[] { new OsuModDoubleTime() }, allowConverted: false, sortUsesEffectiveStars: true, calcVersions);
                Assert.That(afterReset.State, Is.EqualTo(ModStarRatingState.SavedUnverified));
                Assert.That(afterReset.SavedCountForCombo, Is.EqualTo(dtSnap.CurrentTotal));

                sweeper.Dispose();
                return true;
            });
        }

        [Test]
        public void TestMultiComboDecodeSharingBitIdenticalParityAndThreadBudgets()
        {
            AddStep("verify bit-identical parity when sharing one decoded working beatmap across multiple combos", () =>
            {
                var osuBeatmap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                var working = beatmapManager.GetWorkingBeatmap(osuBeatmap, refetch: true);

                string? relPath = realm.Run(r =>
                {
                    var live = r.Find<BeatmapInfo>(osuBeatmap.ID);
                    return live?.Path != null ? live.BeatmapSet?.GetPathForFile(live.Path) : null;
                });
                Assert.That(relPath, Is.Not.Null.And.Not.Empty);

                var osu = new OsuRuleset();
                var modCombos = new Mod[][]
                {
                    new Mod[] { new OsuModDoubleTime() },
                    new Mod[] { new OsuModHardRock() },
                    new Mod[] { new OsuModHidden() },
                    new Mod[] { new OsuModHalfTime() },
                    new Mod[] { new OsuModEasy() },
                    new Mod[] { new OsuModDoubleTime(), new OsuModHardRock() },
                    new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } } },
                };

                using var stream = storage.GetStream(Path.Combine(@"files", relPath!));
                Assert.That(stream, Is.Not.Null);

                var sharedWorking = SyncDecodedWorkingBeatmap.DecodeFromStream(stream!, osuBeatmap, osu);
                Assert.That(sharedWorking, Is.Not.Null);
                var sharedCalc = osu.CreateDifficultyCalculator(sharedWorking!);

                foreach (var mods in modCombos)
                {
                    double expected = osu.CreateDifficultyCalculator(working).Calculate(mods).StarRating;
                    double sharedActual = sharedCalc.Calculate(mods).StarRating;
                    Assert.That(sharedActual, Is.EqualTo(expected), $"Bitwise mismatch for {string.Join('+', mods.Select(m => m.Acronym))}");
                }
            });

            AddAssert("thread budgets gate Standard on Satori + CPU/RAM tiers, honour Custom, and labels avoid osu/fastest", () =>
            {
                const long gib = 1024L * 1024L * 1024L;

                // Stock runtimes (including ServerGC when isSatori == false) always stay at 1 worker in Standard mode.
                var stock = ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: false, 32 * gib);
                Assert.That(stock.ActiveWorkers, Is.EqualTo(1));
                Assert.That(stock.BackgroundWorkers, Is.EqualTo(1));
                Assert.That(stock.GentleSleep, Is.False);

                // Satori CPU formula clamp(min(C/2, C-4), 1, 8) on 32 GiB.
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 2, isSatori: true, 32 * gib).ActiveWorkers, Is.EqualTo(1));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 4, isSatori: true, 32 * gib).ActiveWorkers, Is.EqualTo(1));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 6, isSatori: true, 32 * gib).ActiveWorkers, Is.EqualTo(2));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 8, isSatori: true, 32 * gib).ActiveWorkers, Is.EqualTo(4));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 12, isSatori: true, 32 * gib).ActiveWorkers, Is.EqualTo(6));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 16, isSatori: true, 32 * gib).ActiveWorkers, Is.EqualTo(8));
                var satori20 = ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: true, 32 * gib);
                Assert.That(satori20.ActiveWorkers, Is.EqualTo(8));
                Assert.That(satori20.BackgroundWorkers, Is.EqualTo(4));

                // Satori RAM tiers at 7 / 11 / 15 GiB on 20 cores.
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: true, (long)(6.9 * gib)).ActiveWorkers, Is.EqualTo(2));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: true, 7 * gib).ActiveWorkers, Is.EqualTo(4));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: true, (long)(10.9 * gib)).ActiveWorkers, Is.EqualTo(4));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: true, 11 * gib).ActiveWorkers, Is.EqualTo(6));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: true, (long)(14.9 * gib)).ActiveWorkers, Is.EqualTo(6));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: true, 15 * gib).ActiveWorkers, Is.EqualTo(8));
                Assert.That(ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced, 4, 20, isSatori: true, (long)(15.8 * gib)).ActiveWorkers, Is.EqualTo(8));

                var custom = ModStarRatingSweeper.ComputeThreadBudgets(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Custom, 7, 20, isSatori: false, 32 * gib);
                Assert.That(custom.ActiveWorkers, Is.EqualTo(7));
                Assert.That(custom.BackgroundWorkers, Is.EqualTo(3));
                Assert.That(custom.GentleSleep, Is.False);

                foreach (var value in Enum.GetValues<osu.Game.Configuration.StarRatingCalculationPerformanceMode>())
                {
                    var field = typeof(osu.Game.Configuration.StarRatingCalculationPerformanceMode).GetField(value.ToString())!;
                    var desc = ((System.ComponentModel.DescriptionAttribute)Attribute.GetCustomAttribute(field, typeof(System.ComponentModel.DescriptionAttribute))!).Description;
                    Assert.That(desc, Does.Not.Contain("osu").IgnoreCase);
                    Assert.That(desc, Does.Not.Contain("fastest").IgnoreCase);
                }

                return true;
            });
        }

        [Test]
        public void TestContinuousQueueResumesInterruptedComboAndGlobalPauseStopsAll()
        {
            ModStarRatingStore store = null!;
            ModStarRatingSweeper sweeper = null!;
            Dictionary<string, int> calcVersions = null!;
            RulesetInfo osu = null!;

            AddStep("interrupt RX with DT and verify background loop finishes RX too", () =>
            {
                store = new ModStarRatingStore();
                osu = rulesetStore.GetRuleset("osu")!;
                var osuMap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                calcVersions = rulesetStore.AvailableRulesets.ToDictionary(
                    r => r.ShortName,
                    r => r.CreateInstance().CreateDifficultyCalculator(beatmapManager.GetWorkingBeatmap(osuMap)).Version);

                sweeper = new ModStarRatingSweeper(store, storage, realm, rulesetStore, calcVersions);
                sweeper.StartIdlePrecalc(() => osu, () => true);

                // Start RX then immediately switch to DT (interrupting RX).
                sweeper.StartActiveSweep(osu, new Mod[] { new OsuModRelax() }, allowConverted: false);
                sweeper.StartActiveSweep(osu, new Mod[] { new OsuModDoubleTime() }, allowConverted: false);
            });

            AddUntilStep("both DT and interrupted RX complete via Tier 1 + Tier 2", () =>
                sweeper.IsComboComplete(osu, new Mod[] { new OsuModDoubleTime() }, allowConverted: false)
                && sweeper.IsComboComplete(osu, new Mod[] { new OsuModRelax() }, allowConverted: false));

            AddStep("global pause stops new active sweep and reports Paused", () =>
            {
                sweeper.SetCalculationPaused(true);
                sweeper.StartActiveSweep(osu, new Mod[] { new OsuModFlashlight() }, allowConverted: false);

                var flSnap = sweeper.GetStatusSnapshot(osu, new Mod[] { new OsuModFlashlight() }, allowConverted: false, sortUsesEffectiveStars: true, calcVersions);
                Assert.That(flSnap.State, Is.EqualTo(ModStarRatingState.Paused));
                Assert.That(flSnap.IsIdlePausedByUser, Is.True);
                Assert.That(sweeper.IsActiveSweepRunningFor(osu, new Mod[] { new OsuModFlashlight() }), Is.False);
                sweeper.Dispose();
            });
        }

        [Test]
        public void TestMultiWorkerGameplayPauseStopsWorkersPromptly()
        {
            ModStarRatingStore store = null!;
            ModStarRatingSweeper sweeper = null!;
            Dictionary<string, int> calcVersions = null!;
            RulesetInfo osu = null!;
            BeatmapInfo osuMap = null!;
            Mod[] dtMods = null!;
            bool gameplayPaused = true;

            AddStep("start 4-worker active sweep while gameplay is paused", () =>
            {
                store = new ModStarRatingStore();
                osu = rulesetStore.GetRuleset("osu")!;
                osuMap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                dtMods = new Mod[] { new OsuModDoubleTime() };
                calcVersions = rulesetStore.AvailableRulesets.ToDictionary(
                    r => r.ShortName,
                    r => r.CreateInstance().CreateDifficultyCalculator(beatmapManager.GetWorkingBeatmap(osuMap)).Version);

                sweeper = new ModStarRatingSweeper(
                    store,
                    storage,
                    realm,
                    rulesetStore,
                    calcVersions,
                    isGameplayPaused: () => Volatile.Read(ref gameplayPaused),
                    getPerformanceConfig: () => (global::osu.Game.Configuration.StarRatingCalculationPerformanceMode.Custom, 4));

                sweeper.StartActiveSweep(osu, dtMods, allowConverted: false);
            });

            AddWaitStep("wait while paused", 3);

            AddAssert("multi-worker sweep made no progress while gameplay paused", () =>
                !sweeper.IsComboComplete(osu, dtMods, allowConverted: false)
                && !store.TryGet(ModStarRatingKey.GetBeatmapContentKey(osuMap), ModStarRatingKey.Build(osu, dtMods), calcVersions["osu"], out _));

            AddStep("resume from gameplay pause", () => Volatile.Write(ref gameplayPaused, false));

            AddUntilStep("multi-worker sweep completes after unpause", () =>
                sweeper.IsComboComplete(osu, dtMods, allowConverted: false)
                && store.TryGet(ModStarRatingKey.GetBeatmapContentKey(osuMap), ModStarRatingKey.Build(osu, dtMods), calcVersions["osu"], out _));

            AddStep("dispose sweeper", () => sweeper.Dispose());
        }
    }
}
