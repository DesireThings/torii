// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Logging;
using osu.Framework.Testing;
using osu.Framework.Threading;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Drawables;
using osu.Game.Collections;
using osu.Game.Graphics.Carousel;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Scoring;
using osu.Game.Screens.Select;
using osu.Game.Screens.Select.Filter;
using osu.Game.Tests.Resources;
using osu.Game.Utils;
using osuTK;
using osuTK.Input;

namespace osu.Game.Tests.Visual.SongSelect
{
    /// <summary>
    /// Covers re-sorting the carousel when exact mod-adjusted star ratings arrive after it was sorted using approximations.
    /// </summary>
    [TestFixture]
    public partial class TestSceneBeatmapCarouselExactStarRatingResort : BeatmapCarouselTestScene
    {
        private readonly TestBeatmapDifficultyCache difficultyCache = new TestBeatmapDifficultyCache();

        private readonly HashSet<BeatmapInfo> addedBeatmaps = new HashSet<BeatmapInfo>();
        private readonly HashSet<IBeatmapInfo> reportedBeatmaps = new HashSet<IBeatmapInfo>();

        private int filterCountBeforeArrivals;

        protected override IReadOnlyDependencyContainer CreateChildDependencies(IReadOnlyDependencyContainer parent)
        {
            var dependencies = new DependencyContainer(base.CreateChildDependencies(parent));
            dependencies.CacheAs<BeatmapDifficultyCache>(difficultyCache);
            return dependencies;
        }

        /// <summary>
        /// How many difficulty notifications (of either kind) the cache has raised. A carousel's correction timers are only scheduled from these, from presentations,
        /// and from a due timer deferring itself, so gate cases use this to show none were scheduled from notifications while they observe the carousel's scheduler.
        /// </summary>
        private int difficultyNotifications;

        public TestSceneBeatmapCarouselExactStarRatingResort()
        {
            difficultyCache.TrackedDifficultyUpdated += (beatmap, _) =>
            {
                reportedBeatmaps.Add(beatmap);
                Interlocked.Increment(ref difficultyNotifications);
            };
            difficultyCache.DifficultiesChanged += _ => Interlocked.Increment(ref difficultyNotifications);
        }

        [SetUpSteps]
        public void SetUpSteps()
        {
            // A previous case may have stopped before its own cleanup.
            AddStep("clean up previous case", cleanUpCaseState);
            AddStep("record logged errors", () =>
            {
                loggedErrors.Clear();
                loggedCarouselMessages.Clear();
                Logger.NewEntry += onLogEntry;
            });

            AddStep("select double time", () =>
            {
                difficultyCache.SimulateActiveSweep = false;
                SelectedMods.Value = new Mod[] { new OsuModDoubleTime() };
            });
            AddStep("exact star rating is 3 above base", () => difficultyCache.ComputeDifficulty = lookup => new StarDifficulty(lookup.BeatmapInfo.StarRating + 3, 0));
            AddStep("reset tracked beatmaps", () =>
            {
                addedBeatmaps.Clear();
                reportedBeatmaps.Clear();
                criteriaKeyStars.Clear();
            });

            RemoveAllBeatmaps();
            createCarousel();
        }

        [TearDownSteps]
        public void TearDownSteps() => AddStep("clean up case", cleanUpCaseState);

        [Test]
        public void TestExactStarRatingsResortCarouselOnce()
        {
            // Double time approximations put 4.0 (≈ 5.21) before 5.0 (≈ 6.85), but the exact star ratings are the other way around.
            AddStep("set exact star ratings", () => difficultyCache.ComputeDifficulty = lookup => new StarDifficulty(lookup.BeatmapInfo.StarRating == 4.0 ? 9.0 : 6.0, 0));

            addBeatmaps(4.0, 5.0);
            sortByDifficultyWithDoubleTime();
            checkOrder(4.0, 5.0);

            AddUntilStep("re-sorted by exact star ratings", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 5.0, 4.0 }));
            AddAssert("re-sorted once", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));

            waitForResortDebounce();
            AddAssert("not re-sorted again", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));
        }

        [Test]
        public void TestNoResortWhenExactCorrectionsKeepCardOrder()
        {
            addBeatmaps(4.0, 5.0);
            sortByDifficultyWithDoubleTime();
            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            checkOrder(4.0, 5.0);
            AddAssert("no full filter for unchanged order", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));
        }

        [Test]
        public void TestNoResortWhenDisplayedStarRatingMatchesSortedStarRating()
        {
            // Differs from the approximation used for sorting, but not at the precision star ratings are displayed at.
            AddStep("set exact star ratings", () => difficultyCache.ComputeDifficulty = lookup =>
                new StarDifficulty(StarRatingApproximator.Approximate(lookup.BeatmapInfo, lookup.Ruleset, lookup.OrderedMods).FloorToDecimalDigits(2) + 0.001, 0));

            addBeatmaps(4.0, 5.0);
            sortByDifficultyWithDoubleTime();

            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            AddAssert("not re-sorted", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));
        }

        [Test]
        public void TestNoResortWithoutDifficultyMods()
        {
            // Without difficulty mods, sorting always uses the stored star ratings, so re-sorting wouldn't change anything.
            AddStep("select no mods", () => SelectedMods.Value = Array.Empty<Mod>());

            addBeatmaps(4.0, 5.0);
            ApplyToFilterAndWaitForFilter("sort by difficulty", c =>
            {
                c.Sort = SortMode.Difficulty;
                c.Mods = Array.Empty<Mod>();
            });
            AddStep("store filter count", () => filterCountBeforeArrivals = Carousel.FilterCount);

            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            AddAssert("not re-sorted", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));
        }

        [Test]
        public void TestResortDeferredWhileScrolling()
        {
            AddStep("exact stars reverse order", () => difficultyCache.ComputeDifficulty = lookup => new StarDifficulty(50 - lookup.BeatmapInfo.StarRating, 0));
            ScheduledDelegate? scrolling = null;

            addBeatmaps(Enumerable.Range(0, 30).Select(i => 1 + i * 0.2).ToArray());
            sortByDifficultyWithDoubleTime();

            AddStep("start scrolling", () => scrolling = Scheduler.AddDelayed(() => Scroll.ScrollTo(Scroll.Current > 10 ? 0 : 20, false), 50, true));

            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            AddAssert("not re-sorted while scrolling", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));

            AddStep("stop scrolling", () => scrolling?.Cancel());
            AddUntilStep("re-sorted after scrolling stops", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));
        }

        [Test]
        public void TestResortDeferredWhileDragging()
        {
            AddStep("exact stars reverse order", () => difficultyCache.ComputeDifficulty = lookup => new StarDifficulty(50 - lookup.BeatmapInfo.StarRating, 0));
            addBeatmaps(Enumerable.Range(0, 30).Select(i => 1 + i * 0.2).ToArray());
            sortByDifficultyWithDoubleTime();

            AddStep("start dragging", () =>
            {
                InputManager.MoveMouseTo(Carousel);
                InputManager.PressButton(MouseButton.Left);
                InputManager.MoveMouseTo(Carousel, new Vector2(0, -50));
            });

            // The scroll position stops changing while the drag is held still, so only the drag itself defers the re-sort.
            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            AddAssert("not re-sorted while dragging", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));

            AddStep("stop dragging", () => InputManager.ReleaseButton(MouseButton.Left));
            AddUntilStep("re-sorted after dragging stops", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));
        }

        [Test]
        public void TestDifferentModCalculationsDoNotResort()
        {
            // Exact star ratings are computed for the selected mods, which differ from the ones the carousel sorts with,
            // so sorting can never use them and they keep differing from the sorted star ratings.
            addBeatmaps(4.0, 5.0);
            ApplyToFilterAndWaitForFilter("sort by difficulty with slower double time", c =>
            {
                c.Sort = SortMode.Difficulty;
                c.Mods = new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.4 } } };
            });
            AddStep("store filter count", () => filterCountBeforeArrivals = Carousel.FilterCount);

            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            AddAssert("unusable corrections do not re-sort", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));

            // A new instance of the same mods makes the difficulty cache recompute and report the same star ratings again,
            // like panels requesting them again after being scrolled out of view and back.
            AddStep("report star ratings again", () =>
            {
                reportedBeatmaps.Clear();
                SelectedMods.Value = new Mod[] { new OsuModDoubleTime() };
            });

            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            AddAssert("not re-sorted again", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));
        }

        [Test]
        public void TestReorderingCorrectionAfterAbsorbedCorrectionResorts()
        {
            // Both corrections keep the approximated order (4.0 approx. 5.21 before 5.0 approx. 6.85) whichever arrives first, so they are absorbed without a full filter.
            AddStep("set order-keeping exact star ratings", () => difficultyCache.ComputeDifficulty = lookup => new StarDifficulty(lookup.BeatmapInfo.StarRating == 4.0 ? 5.5 : 6.5, 0));

            addBeatmaps(4.0, 5.0);
            sortByDifficultyWithDoubleTime();
            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            checkOrder(4.0, 5.0);
            AddAssert("first corrections absorbed without a full filter", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));

            // A second correction for the same beatmap under unchanged criteria now moves it past the other one.
            AddStep("recalculate first beatmap above the second", () =>
            {
                reportedBeatmaps.Clear();
                difficultyCache.ComputeDifficulty = lookup => new StarDifficulty(lookup.BeatmapInfo.StarRating == 4.0 ? 9.0 : 6.5, 0);

                var beatmap = addedBeatmaps.Single(b => b.StarRating == 4.0);
                difficultyCache.Invalidate(beatmap, beatmap);
            });

            waitForTrackedDifficultyUpdates();
            AddUntilStep("re-sorted by second correction", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 5.0, 4.0 }));
            AddAssert("re-sorted once", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));
        }

        [Test]
        public void TestForeignKeyCorrectionsDoNotResortWhenGrouped()
        {
            // Grouping always needs the full filter, so corrections can't be absorbed. The criteria's key (double time 1.4) differs from the selected
            // double time the panels compute, and each beatmap is looked up again with the criteria's own key, so these star ratings never differ
            // from the ones the filter used and cause no correction re-sort at all.
            int filterCountAfterSelection = 0;

            addBeatmaps(4.0, 5.0);
            ApplyToFilterAndWaitForFilter("group by artist and sort by difficulty with slower double time", c =>
            {
                c.Sort = SortMode.Difficulty;
                c.Group = GroupMode.Artist;
                c.Mods = new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.4 } } };
            });

            // A real user always has a beatmap selected, which expands its group so that its beatmaps get panels
            // and request exact star ratings. Without a selection, grouping keeps every beatmap hidden and nothing requests them.
            SelectNextSet();
            WaitForExpandedGroup(0);
            AddStep("store filter count after selection", () => filterCountAfterSelection = Carousel.FilterCount);

            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            AddAssert("no correction re-sort", () => Carousel.FilterCount, () => Is.EqualTo(filterCountAfterSelection));

            // A new instance of the same mods makes the difficulty cache report the same foreign-key star ratings again.
            AddStep("report star ratings again", () =>
            {
                reportedBeatmaps.Clear();
                SelectedMods.Value = new Mod[] { new OsuModDoubleTime() };
            });

            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            AddAssert("still no correction re-sort", () => Carousel.FilterCount, () => Is.EqualTo(filterCountAfterSelection));
        }

        [Test]
        public void TestSameKeyGroupedRepeatedCorrectionsEachRegroup()
        {
            // The corrections are stored for the criteria's own key (default double time), so every real correction applies, also repeatedly for one beatmap.
            // Panels request hard rock instead, so only these stores change what the carousel groups by.
            BeatmapInfo corrected = null!;

            AddStep("select hard rock for panels", () => SelectedMods.Value = new Mod[] { new OsuModHardRock() });
            useCriteriaKeyStars();
            addBeatmaps(4.0, 5.0);
            ApplyToFilterAndWaitForFilter("group by difficulty and sort by difficulty with double time", c =>
            {
                c.Sort = SortMode.Difficulty;
                c.Group = GroupMode.Difficulty;
                c.Mods = new Mod[] { new OsuModDoubleTime() };
            });
            AddStep("store filter count", () =>
            {
                filterCountBeforeArrivals = Carousel.FilterCount;
                corrected = addedBeatmaps.Single(b => b.StarRating == 4.0);
            });
            AddAssert("grouped by approximation", () => starGroupOf(corrected), () => Is.EqualTo((int)StarRatingApproximator.Approximate(corrected, null, new Mod[] { new OsuModDoubleTime() })));

            AddStep("store exact star rating in a higher group", () => storeCriteriaKeyStars(corrected, 9.5));
            AddUntilStep("moved to the 9 star group", () => starGroupOf(corrected), () => Is.EqualTo(9));
            waitForResortDebounce();
            AddAssert("regrouped once", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));

            AddStep("store a second exact star rating in a lower group", () => storeCriteriaKeyStars(corrected, 3.2));
            AddUntilStep("moved to the 3 star group", () => starGroupOf(corrected), () => Is.EqualTo(3));
            waitForResortDebounce();
            AddAssert("regrouped again", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 2));
        }

        [Test]
        public void TestNoModExactStarRatingsReverseOrder()
        {
            AddStep("select no mods", () => SelectedMods.Value = Array.Empty<Mod>());
            AddStep("exact no-mod star ratings reverse order", () => difficultyCache.ComputeDifficulty = lookup => new StarDifficulty(10 - lookup.BeatmapInfo.StarRating, 0));

            addBeatmaps(4.0, 5.0);
            ApplyToFilterAndWaitForFilter("sort by difficulty without mods", c =>
            {
                c.Sort = SortMode.Difficulty;
                c.Mods = Array.Empty<Mod>();
            });
            AddStep("store filter count", () => filterCountBeforeArrivals = Carousel.FilterCount);
            checkOrder(4.0, 5.0);

            AddUntilStep("re-sorted by exact no-mod star ratings", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 5.0, 4.0 }));
            waitForResortDebounce();
            AddAssert("re-sorted once", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));
        }

        [Test]
        public void TestDirectStoreForVisibleBeatmapResortsOnceAndPanelAgrees()
        {
            BeatmapInfo stored = null!;
            var reported = new List<BeatmapInfo>();

            addBeatmaps(4.0, 5.0);
            sortByDifficultyWithDoubleTime();
            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();
            checkOrder(4.0, 5.0);

            AddStep("record difficulty notifications", () =>
            {
                filterCountBeforeArrivals = Carousel.FilterCount;
                difficultyCache.DifficultiesChanged += testDifficultiesChangedHandler = changed => reported.AddRange(changed);
            });

            AddStep("store a reversing exact star rating directly", () =>
            {
                stored = addedBeatmaps.Single(b => b.StarRating == 4.0);
                difficultyCache.ComputeDifficulty = lookup => new StarDifficulty(lookup.BeatmapInfo.Equals(stored) ? 9.5 : lookup.BeatmapInfo.StarRating + 3, 0);
                difficultyCache.Invalidate(stored, stored);

                // Before the panel's own recomputation can complete, another caller stores the value for the same key.
                var task = difficultyCache.GetDifficultyAsync(stored, stored.Ruleset, new Mod[] { new OsuModDoubleTime() });
                Assert.That(task.IsCompletedSuccessfully, Is.True);
            });

            AddUntilStep("re-sorted by the stored value", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 5.0, 4.0 }));
            waitForResortDebounce();
            AddAssert("re-sorted once", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));
            AddAssert("store reported through the cache's notification", () => reported, () => Does.Contain(stored));
            AddUntilStep("panel shows the stored value", () => panelStarsOf(stored), () => Is.EqualTo(9.5));
        }

        [Test]
        public void TestStarRangeEntryAndExitAtRawBoundary()
        {
            BeatmapInfo candidate = null!;

            AddStep("select hard rock for panels", () => SelectedMods.Value = new Mod[] { new OsuModHardRock() });
            useCriteriaKeyStars();
            addBeatmaps(3.0, 5.0);
            ApplyToFilterAndWaitForFilter("sort by difficulty with double time, up to 6.005 stars", c =>
            {
                c.Sort = SortMode.Difficulty;
                c.Mods = new Mod[] { new OsuModDoubleTime() };
                c.UserStarDifficulty.Max = 6.005;
            });
            AddStep("store filter count", () =>
            {
                filterCountBeforeArrivals = Carousel.FilterCount;
                candidate = addedBeatmaps.Single(b => b.StarRating == 5.0);
            });
            AddAssert("approximation excludes the candidate", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 3.0 }));

            // 6.004 and 6.006 are both displayed as 6.00, but the user's star range compares unrounded star ratings.
            AddStep("store exact star rating just inside the range", () => storeCriteriaKeyStars(candidate, 6.004));
            AddUntilStep("candidate entered", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 3.0, 5.0 }));
            waitForResortDebounce();
            AddAssert("one filter", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));

            AddStep("store exact star rating just outside the range", () => storeCriteriaKeyStars(candidate, 6.006));
            AddUntilStep("candidate left", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 3.0 }));
            waitForResortDebounce();
            AddAssert("one more filter", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 2));
        }

        [Test]
        public void TestIndependentNumericRejectionDoesNotQueueStarCorrections()
        {
            BeatmapInfo candidate = null!;
            bool storeReported = false;

            AddStep("select hard rock for panels", () => SelectedMods.Value = new Mod[] { new OsuModHardRock() });
            useCriteriaKeyStars();
            AddStep("add maps with independent approach rate rejection", () =>
            {
                var sets = new[] { 3.0, 5.0 }.Select(stars =>
                {
                    var set = TestResources.CreateTestBeatmapSetInfo(1);
                    var beatmap = set.Beatmaps[0];
                    beatmap.StarRating = stars;
                    beatmap.Difficulty.ApproachRate = stars == 5.0 ? 9 : 4;
                    addedBeatmaps.Add(beatmap);
                    return set;
                }).ToArray();
                candidate = addedBeatmaps.Single(b => b.StarRating == 5.0);
                BeatmapSets.AddRange(sets);
            });
            ApplyToFilterAndWaitForFilter("filter by approach rate and raw stars", c =>
            {
                c.Sort = SortMode.Difficulty;
                c.Group = GroupMode.None;
                c.Mods = new Mod[] { new OsuModDoubleTime() };
                c.ApproachRate.Max = 5;
                c.UserStarDifficulty.Max = 6.005;
            });
            waitForResortDebounce();
            AddAssert("candidate excluded", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 3.0 }));
            AddStep("watch the actual publication", () =>
            {
                filterCountBeforeArrivals = Carousel.FilterCount;
                difficultyCache.DifficultiesChanged += testDifficultiesChangedHandler = changed => storeReported |= changed.Contains(candidate);
            });
            AddStep("publish in-range stars for independently rejected map", () => storeCriteriaKeyStars(candidate, 6.004));
            AddUntilStep("publication reported", () => storeReported);
            waitForResortDebounce();
            AddAssert("independent rejection starts no correction filter", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));
            AddAssert("membership unchanged", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 3.0 }));

            ApplyToFilterAndWaitForFilter("allow the candidate's approach rate", c => c.ApproachRate.Max = 10);
            AddAssert("new operation uses current cached stars", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 3.0, 5.0 }));
            waitForResortDebounce();
            AddStep("record count after external filter", () => filterCountBeforeArrivals = Carousel.FilterCount);
            AddStep("publish stars just outside raw boundary", () => storeCriteriaKeyStars(candidate, 6.006));
            AddUntilStep("star-only correction removes candidate", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 3.0 }));
            waitForResortDebounce();
            AddAssert("one required correction filter", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));
        }

        [Test]
        public void TestInvalidationFallbackThenHeldRecomputation()
        {
            BeatmapInfo invalidated = null!;
            TaskCompletionSource<StarDifficulty?> heldRecomputation = null!;
            Task<StarDifficulty?> recomputation = null!;

            AddStep("select hard rock for panels", () => SelectedMods.Value = new Mod[] { new OsuModHardRock() });
            useCriteriaKeyStars();
            addBeatmaps(4.0, 5.0);
            sortByDifficultyWithDoubleTime();

            AddStep("store exact star rating above the other beatmap", () =>
            {
                invalidated = addedBeatmaps.Single(b => b.StarRating == 4.0);
                storeCriteriaKeyStars(invalidated, 9.0);
            });
            AddUntilStep("sorted by the cached exact value", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 5.0, 4.0 }));
            waitForResortDebounce();
            AddAssert("one re-sort", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 1));

            AddStep("hold its recomputation, then invalidate it", () =>
            {
                heldRecomputation = new TaskCompletionSource<StarDifficulty?>(TaskCreationOptions.RunContinuationsAsynchronously);
                difficultyCache.ComputeDifficultyAsync = (lookup, _) => isCriteriaKey(lookup) && lookup.BeatmapInfo.Equals(invalidated) ? heldRecomputation.Task : null;
                difficultyCache.Invalidate(invalidated, invalidated);
            });
            AddUntilStep("re-sorted by the fallback", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 4.0, 5.0 }));
            waitForResortDebounce();
            AddAssert("one fallback re-sort", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 2));

            AddStep("start the held recomputation", () =>
            {
                recomputation = difficultyCache.GetDifficultyAsync(invalidated, invalidated.Ruleset, new Mod[] { new OsuModDoubleTime() });
                Assert.That(recomputation.IsCompleted, Is.False);
            });
            AddStep("release the recomputation", () => heldRecomputation.SetResult(new StarDifficulty(9.0, 0)));
            AddUntilStep("recomputation stored", () => recomputation.IsCompleted);
            AddUntilStep("re-sorted by the recomputed exact value", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(new[] { 5.0, 4.0 }));
            waitForResortDebounce();
            AddAssert("one more re-sort", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 3));
        }

        [Test]
        public void TestContinuousArrivalsDoNotPostponeFirstBatch()
        {
            const int arrival_count = 8;
            const double arrival_interval = 300;

            BeatmapInfo[] arrivingBeatmaps = null!;
            int stored = 0;
            int storedAtFirstFilter = 0;
            double firstArrivalTime = 0;
            double firstFilterTime = 0;

            AddStep("select hard rock for panels", () => SelectedMods.Value = new Mod[] { new OsuModHardRock() });
            useCriteriaKeyStars();
            addBeatmaps(1, 2, 3, 4, 5, 6, 7, 8);
            sortByDifficultyWithDoubleTime();
            waitForTrackedDifficultyUpdates();
            waitForResortDebounce();

            AddStep("start continuous reversing arrivals", () =>
            {
                arrivingBeatmaps = addedBeatmaps.OrderBy(b => b.StarRating).ToArray();
                filterCountBeforeArrivals = Carousel.FilterCount;
                firstArrivalTime = Time.Current;

                storeNext();
                continuousArrivals = Scheduler.AddDelayed(storeNext, arrival_interval, true);

                void storeNext()
                {
                    if (stored == arrival_count)
                    {
                        continuousArrivals?.Cancel();
                        return;
                    }

                    var beatmap = arrivingBeatmaps[stored++];
                    storeCriteriaKeyStars(beatmap, 50 - beatmap.StarRating);
                }
            });

            AddUntilStep("first batch started", () =>
            {
                if (Carousel.FilterCount == filterCountBeforeArrivals)
                    return false;

                firstFilterTime = Time.Current;
                storedAtFirstFilter = stored;
                return true;
            });

            AddAssert("started while arrivals continued", () => storedAtFirstFilter, () => Is.LessThan(arrival_count));
            AddAssert("not postponed by later arrivals", () => firstFilterTime - firstArrivalTime, () => Is.LessThan(BeatmapCarousel.STAR_RATING_RESORT_DEBOUNCE * 2));

            AddUntilStep("arrivals finished", () => stored, () => Is.EqualTo(arrival_count));
            AddUntilStep("all corrections applied", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(arrivingBeatmaps.Select(b => b.StarRating).Reverse()));
            waitForResortDebounce();
            AddAssert("batched rather than one filter per arrival", () => Carousel.FilterCount - filterCountBeforeArrivals, () => Is.LessThan(arrival_count));
        }

        [Test]
        public void TestDisposedCarouselUnsubscribes()
        {
            BeatmapCarousel previousCarousel = null!;

            AddStep("store carousel", () => previousCarousel = Carousel);
            AddAssert("carousel subscribed", () => trackedDifficultyUpdatedTargets().Contains(previousCarousel));

            // Replacing the carousel disposes the previous one asynchronously.
            createCarousel();

            AddUntilStep("previous carousel unsubscribed", () => trackedDifficultyUpdatedTargets().Contains(previousCarousel), () => Is.False);
            AddAssert("new carousel subscribed", () => trackedDifficultyUpdatedTargets().Contains(Carousel));
        }

        #region Non-difficulty mod setting changes through the filter control (K1)

        private FilterControl? filterControl;

        /// <summary>
        /// The criteria the filter control reported since counting started, in order. Each was applied to the carousel when reported.
        /// </summary>
        private readonly List<FilterCriteria> filterControlCriteria = new List<FilterCriteria>();

        /// <summary>
        /// Exact star ratings for double time with classic, per beatmap and classic's <see cref="OsuModClassic.NoSliderHeadAccuracy"/> setting.
        /// Every other lookup gets its approximation at display precision, so only these can change what the carousel displays.
        /// </summary>
        private readonly ConcurrentDictionary<(BeatmapInfo beatmap, bool noSliderHeadAccuracy), double> classicKeyStars = new ConcurrentDictionary<(BeatmapInfo, bool), double>();

        [Test]
        public void TestNonDifficultyModSettingChangedBackAfterDebounce()
        {
            var classic = new OsuModClassic();
            BeatmapInfo target = null!;

            prepareFilterControl(classic);
            AddStep("pick a beatmap", () => target = addedBeatmaps.OrderBy(b => b.StarRating).First());

            AddStep("change a classic setting", () => classic.NoSliderHeadAccuracy.Value = false);
            AddUntilStep("criteria changed after the debounce", () => filterControlCriteria.Count, () => Is.EqualTo(1));
            AddAssert("with the intermediate key", () => classicSettingOf(filterControlCriteria[0]), () => Is.False);
            waitForFilterControlCriteriaApplied();

            AddStep("change it back", () => classic.NoSliderHeadAccuracy.Value = true);
            AddUntilStep("criteria changed again after the debounce", () => filterControlCriteria.Count, () => Is.EqualTo(2));
            AddAssert("with the original key", () => classicSettingOf(filterControlCriteria[1]), () => Is.True);
            waitForFilterControlCriteriaApplied();

            waitForResortDebounce();
            AddAssert("only the two criteria changes filtered", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + 2));

            checkIntermediateKeyStoreStartsNoCorrectionFilter(() => target, 2);
            checkCurrentKeyStoreStartsOneCorrectionFilter(() => target, 2);
        }

        [Test]
        public void TestNonDifficultyModSettingChangedBackWithinDebounce()
        {
            var classic = new OsuModClassic();
            BeatmapInfo target = null!;

            prepareFilterControl(classic);
            AddStep("pick a beatmap", () => target = addedBeatmaps.OrderBy(b => b.StarRating).First());

            // Both in one step, so the change back lands well within the filter control's debounce.
            AddStep("change a classic setting and change it back", () =>
            {
                classic.NoSliderHeadAccuracy.Value = false;
                classic.NoSliderHeadAccuracy.Value = true;
            });

            waitForResortDebounce();
            AddAssert("no criteria change", () => filterControlCriteria, () => Is.Empty);
            AddAssert("no filter", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals));

            checkIntermediateKeyStoreStartsNoCorrectionFilter(() => target, 0);
            checkCurrentKeyStoreStartsOneCorrectionFilter(() => target, 0);
        }

        /// <summary>
        /// Adds a <see cref="FilterControl"/> whose criteria changes are applied to the shared carousel as song select applies them (without song select's own
        /// extra delay before filtering), with double time and the given classic mod (default settings) selected, and a star rating filter so the filter control
        /// tracks mod setting changes and the carousel corrects by exact star ratings. Waits until everything settles, then starts counting.
        /// </summary>
        private void prepareFilterControl(OsuModClassic classic)
        {
            AddStep("exact star ratings agree with approximations at display precision", () =>
            {
                classicKeyStars.Clear();
                difficultyCache.ComputeDifficulty = lookup => classicSettingOf(lookup) is bool setting && classicKeyStars.TryGetValue((lookup.BeatmapInfo, setting), out double stars)
                    ? new StarDifficulty(stars, 0)
                    : new StarDifficulty(StarRatingApproximator.Approximate(lookup.BeatmapInfo, lookup.Ruleset, lookup.OrderedMods).FloorToDecimalDigits(2) + 0.001, 0);
            });

            addBeatmaps(4.0, 5.0, 6.0);
            AddStep("select double time and classic", () => SelectedMods.Value = new Mod[] { new OsuModDoubleTime(), classic });

            AddStep("add filter control", () =>
            {
                filterControlCriteria.Clear();
                Add(new Container
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Child = filterControl = new FilterControl
                    {
                        State = { Value = Visibility.Visible },
                        RelativeSizeAxes = Axes.X,
                        ApplyRequiredCriteria = criteria =>
                        {
                            criteria.Sort = SortMode.Difficulty;
                            criteria.Group = GroupMode.None;
                        },
                    },
                });
            });
            AddUntilStep("filter control loaded", () => filterControl?.IsLoaded == true);

            AddStep("apply its criteria changes to the carousel", () => filterControl!.CriteriaChanged += criteria =>
            {
                filterControlCriteria.Add(criteria);
                Carousel.Filter(criteria);
            });

            // Below every test beatmap's star rating, but uses effective star ratings.
            AddStep("filter by star rating", () => filterControl!.Search("stars>1"));
            AddAssert("criteria changed once, with the selected mods", () => filterControlCriteria.Count == 1 && filterControlCriteria[0].Mods!.SequenceEqual(SelectedMods.Value));
            waitForFilterControlCriteriaApplied();
            AddUntilStep("all beatmaps displayed", () => displayedBeatmaps().Count(), () => Is.EqualTo(3));
            AddUntilStep("all test beatmaps have visible panels", () => Carousel.ChildrenOfType<ICarouselPanel>()
                                                                                     .Select(p => p.Item?.Model).OfType<GroupedBeatmap>()
                                                                                     .Select(g => g.Beatmap).Distinct(),
                () => Is.EquivalentTo(addedBeatmaps));
            AddUntilStep("all test beatmaps received exact star ratings for the current key", () => addedBeatmaps.All(b =>
                reportedBeatmaps.Contains(b) && difficultyCache.GetExistingDifficulty(b, b.Ruleset, SelectedMods.Value) != null));
            waitForResortDebounce();

            AddStep("start counting", () =>
            {
                filterControlCriteria.Clear();
                filterCountBeforeArrivals = Carousel.FilterCount;
            });
        }

        private void waitForFilterControlCriteriaApplied() => AddUntilStep("carousel filtered with the latest criteria", () =>
            filterControlCriteria.Count > 0 && ReferenceEquals(Carousel.Criteria, filterControlCriteria.Last()) && !Carousel.IsFiltering);

        /// <summary>
        /// Stores, for the intermediate key (classic's setting changed), a star rating which the star rating filter excludes, so the carousel would have to filter
        /// again if it used that key. It reports the store, but uses the current criteria's key, so nothing is corrected.
        /// </summary>
        private void checkIntermediateKeyStoreStartsNoCorrectionFilter(Func<BeatmapInfo> target, int criteriaChanges)
        {
            bool reported = false;

            AddStep("watch notifications for the beatmap", () =>
            {
                reported = false;
                testDifficultiesChangedHandler = changed => reported |= changed.Contains(target());
                difficultyCache.DifficultiesChanged += testDifficultiesChangedHandler;
            });
            AddStep("store an excluded star rating for the intermediate key", () => storeClassicKeyStars(target(), false, 0.5));
            AddUntilStep("store reported to the carousel's subscribers", () => reported);
            AddStep("stop watching", () =>
            {
                difficultyCache.DifficultiesChanged -= testDifficultiesChangedHandler;
                testDifficultiesChangedHandler = null;
            });

            waitForResortDebounce();
            AddAssert("no correction filter", () => Carousel.FilterCount, () => Is.EqualTo(filterCountBeforeArrivals + criteriaChanges));
            AddAssert("no further criteria change", () => filterControlCriteria.Count, () => Is.EqualTo(criteriaChanges));
            AddAssert("beatmap still displayed", () => displayedBeatmaps().Contains(target()));
        }

        /// <summary>
        /// Control for <see cref="checkIntermediateKeyStoreStartsNoCorrectionFilter"/>: the same star rating for the current key is applied by one correction filter.
        /// </summary>
        private void checkCurrentKeyStoreStartsOneCorrectionFilter(Func<BeatmapInfo> target, int criteriaChanges)
        {
            int filterCount = 0;

            AddStep("store the same star rating for the current key", () =>
            {
                filterCount = Carousel.FilterCount;
                storeClassicKeyStars(target(), true, 0.5);
            });
            AddUntilStep("beatmap filtered out", () => displayedBeatmaps().Contains(target()), () => Is.False);
            waitForResortDebounce();
            AddAssert("by one correction filter", () => Carousel.FilterCount, () => Is.EqualTo(filterCount + 1));
            AddAssert("no further criteria change", () => filterControlCriteria.Count, () => Is.EqualTo(criteriaChanges));
        }

        /// <summary>
        /// Stores an exact star rating for double time with classic (with the given setting) through the cache's actual storage path, as any caller computing it would.
        /// Only call on the update thread, with the synchronous computation path.
        /// </summary>
        private void storeClassicKeyStars(BeatmapInfo beatmap, bool noSliderHeadAccuracy, double stars)
        {
            var mods = new Mod[] { new OsuModDoubleTime(), new OsuModClassic { NoSliderHeadAccuracy = { Value = noSliderHeadAccuracy } } };

            classicKeyStars[(beatmap, noSliderHeadAccuracy)] = stars;

            // A cache hit returns the stored value without storing again, so a replacement is stored after the previous one is invalidated. Every other key's
            // value equals its approximation at display precision, so the invalidation itself changes nothing the carousel displays.
            if (difficultyCache.GetExistingDifficulty(beatmap, beatmap.Ruleset, mods) != null)
                difficultyCache.Invalidate(beatmap, beatmap);

            var stored = difficultyCache.GetDifficultyAsync(beatmap, beatmap.Ruleset, mods);

            Assert.That(stored.IsCompletedSuccessfully, Is.True, "stored synchronously");
            Assert.That(difficultyCache.GetExistingDifficulty(beatmap, beatmap.Ruleset, mods)?.Stars, Is.EqualTo(stars));
        }

        private static bool? classicSettingOf(BeatmapDifficultyCache.DifficultyCacheLookup lookup)
            => lookup.OrderedMods.Length == 2 && lookup.OrderedMods.OfType<OsuModDoubleTime>().Any() && lookup.OrderedMods.OfType<OsuModClassic>().SingleOrDefault() is OsuModClassic classic
                ? classic.NoSliderHeadAccuracy.Value
                : null;

        private static bool classicSettingOf(FilterCriteria criteria) => criteria.Mods!.OfType<OsuModClassic>().Single().NoSliderHeadAccuracy.Value;

        private IEnumerable<BeatmapInfo> displayedBeatmaps()
            => Carousel.GetCarouselItems()?.Select(i => i.Model).OfType<GroupedBeatmap>().Select(g => g.Beatmap) ?? Enumerable.Empty<BeatmapInfo>();

        #endregion

        #region Filter operation ownership and correction failure state (gate carousel)

        private const int gate_timeout_ms = 10000;
        private const string failure_a = "test-induced correction filter failure";
        private const string failure_b = "test-induced external filter failure";
        private const string carousel_failure_message = "a filter for star rating corrections failed";
        private const string missing_generation_message = "presented items had no star rating generation";

        private GateTestCarousel? gateCarousel;
        private FilterCriteria gateCriteria = null!;
        private BeatmapInfo[] gateBeatmaps = Array.Empty<BeatmapInfo>();
        private int gateFilterCountBefore;
        private int gatePresentedBefore;
        private int gateScrollMovementsBefore;

        private CancellationToken heldToken;
        private Task<IEnumerable<CarouselItem>> heldTask = null!;

        private GateTestCarousel gates => gateCarousel!;

        [Test]
        public void TestStaleScheduledPresentationIsSkipped()
        {
            FilterCriteria byDifficulty = null!;
            bool completedBeforeRelease = true;
            bool finishedWithinBound = false;
            bool presentationPendingAfterCompletion = false;
            bool supersededBeforePresentation = false;
            bool actionRan = false;

            // Titles follow the order beatmaps are added in, so sorting by title reverses the difficulty order.
            prepareGateCarousel(6.0, 5.0, 4.0);

            AddStep("hold next filter, filter by title", () =>
            {
                gates.AfterSorting.HoldNextOperation();
                gates.Filter(new FilterCriteria { Sort = SortMode.Title, Mods = new Mod[] { new OsuModDoubleTime() } });
            });
            recordHeldOperation(1);

            AddStep("finish the title filter and supersede it before its presentation runs", () => gates.ScheduleAction(() =>
            {
                actionRan = true;
                completedBeforeRelease = heldTask.IsCompleted;

                gates.AfterSorting.Release(heldToken);
                finishedWithinBound = SpinWait.SpinUntil(() => heldTask.IsCompletedSuccessfully, gate_timeout_ms);

                presentationPendingAfterCompletion = gates.PresentationPending;

                gates.Filter(byDifficulty = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModDoubleTime() } });
                supersededBeforePresentation = heldToken.IsCancellationRequested;
            }));

            AddUntilStep("superseding filter presented", () => actionRan && gates.PresentedTokens.Count > gatePresentedBefore && !gates.IsFiltering && !gates.PresentationPending);
            AddAssert("title filter was held until released", () => completedBeforeRelease, () => Is.False);
            AddAssert("title filter finished within the bounded wait", () => finishedWithinBound);
            AddAssert("its presentation was scheduled", () => presentationPendingAfterCompletion);
            AddAssert("it was superseded before its presentation ran", () => supersededBeforePresentation);
            AddAssert("stale presentation skipped", () => gates.PresentedTokens, () => Does.Not.Contain(heldToken));
            AddAssert("one presentation, with its generation", () => gates.PresentedWithGeneration.Skip(gatePresentedBefore), () => Is.EqualTo(new[] { true }));
            AddAssert("displayed generation is the superseding filter's", () => gates.RealSorting.CurrentCriteria, () => Is.SameAs(byDifficulty));
            AddAssert("displayed in difficulty order", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(0, 1, 2)));

            AddStep("use superseding criteria", () => gateCriteria = byDifficulty);
            waitForGateQuiet();
            checkLaterCorrectionResortsOnce(0, 9.5, 1, 2, 0);
        }

        [Test]
        public void TestLateSupersededOperationCannotReplaceDisplayedItems()
        {
            FilterCriteria byDifficulty = null!;
            Dictionary<BeatmapInfo, double> presentedStars = null!;
            BeatmapInfo[] presentedOrder = Array.Empty<BeatmapInfo>();

            prepareGateCarousel(6.0, 5.0, 4.0);

            AddStep("hold next filter, filter by title", () =>
            {
                gates.AfterSorting.HoldNextOperation();
                gates.Filter(new FilterCriteria { Sort = SortMode.Title, Mods = new Mod[] { new OsuModDoubleTime() } });
            });
            recordHeldOperation(1);

            AddStep("supersede it with a difficulty filter", () => gates.Filter(byDifficulty = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModDoubleTime() } }));
            AddUntilStep("superseding filter presented", () => gates.PresentedTokens.Count > gatePresentedBefore && !gates.IsFiltering && !gates.PresentationPending);
            AddAssert("with its generation", () => gates.PresentedWithGeneration.Last());
            AddStep("record presented state", () =>
            {
                presentedStars = gates.RealSorting.LastEffectiveStarRatings.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);
                presentedOrder = gates.DisplayedBeatmaps;
            });
            AddAssert("difficulty order displayed", () => presentedOrder, () => Is.EqualTo(gateOrder(0, 1, 2)));

            AddStep("release the superseded title filter late", () => gates.AfterSorting.Release(heldToken));
            AddUntilStep("late filter finished", () => heldTask.IsCompleted);
            AddAssert("late filter returned nothing", () => heldTask.IsCompletedSuccessfully && !heldTask.GetResultSafely().Any());
            waitForGateQuiet();

            AddAssert("late filter never presented", () => gates.PresentedTokens, () => Does.Not.Contain(heldToken));
            AddAssert("displayed items unchanged", () => gates.DisplayedBeatmaps, () => Is.EqualTo(presentedOrder));
            AddAssert("displayed generation unchanged", () => gates.RealSorting.CurrentCriteria, () => Is.SameAs(byDifficulty));
            AddAssert("its star ratings unchanged", () => gates.RealSorting.LastEffectiveStarRatings, () => Is.EquivalentTo(presentedStars));

            AddStep("use superseding criteria", () => gateCriteria = byDifficulty);
            checkLaterCorrectionResortsOnce(0, 9.5, 1, 2, 0);
        }

        [Test]
        public void TestCorrectionFilterFaultObservedByDueTimerBeforeFailureCallback()
        {
            bool handlerRan = false;
            bool timerScheduledByCarouselHandler = false;
            double timeSinceLastPresentation = 0;
            int notificationsAfterArrival = 0;
            bool actionRan = false;
            int tasksRunBeforeAction = 0;
            bool incompleteWhenReleased = false;
            bool faultedWithinBound = false;
            bool passObserved = false;
            int tasksRunInActionPass = 0;
            bool otherWorkExcluded = false;
            bool callbackQueuedWithinBound = false;
            int tasksRunWhenQueued = 0;

            prepareGateCarousel(4.0, 5.0, 6.0);
            startHeldCorrectionFilter(0, 9.5);

            AddStep("store another correction while the filter is held, queuing its release ahead of the due timer", () =>
            {
                var carousel = gates;

                Assert.That(difficultyCache.SchedulerHasPendingTasks, Is.False, "difficulty cache idle");
                Assert.That(carousel.SchedulerHasPendingTasks, Is.False, "no correction timer or callback pending before the arrival");

                // Runs after the carousel's own handler, which subscribed when it loaded.
                testDifficultiesChangedHandler = changed =>
                {
                    if (handlerRan || !changed.Contains(gateBeatmaps[1]))
                        return;

                    handlerRan = true;

                    // The carousel's handler scheduled nothing but the correction timer, whose due time has already passed: the held filter was started
                    // by a correction timer (so at least a debounce after the first correction arrived), and nothing was presented since.
                    timerScheduledByCarouselHandler = carousel.SchedulerHasPendingTasks;
                    timeSinceLastPresentation = carousel.Time.Current - carousel.LastPresentedTime;

                    // An ordinary action, queued before the scheduler's next pass moves the due timer into its queue behind it. That pass runs both.
                    carousel.ScheduleAction(() =>
                    {
                        actionRan = true;
                        // This action is counted once it returns.
                        tasksRunBeforeAction = carousel.SchedulerTasksRun;
                        incompleteWhenReleased = !heldTask.IsCompleted;

                        carousel.AfterSorting.Release(heldToken, new InvalidOperationException(failure_a));

                        // Faulted before the due timer runs. Its failure-observation callback can only be queued from here on, so it can't run before the timer.
                        faultedWithinBound = SpinWait.SpinUntil(() => heldTask.IsFaulted, gate_timeout_ms);

                        // Runs after this scheduler pass (this action, then the due timer) and the carousel's children, in the same update.
                        carousel.ScheduleActionAfterChildren(() =>
                        {
                            passObserved = true;
                            tasksRunInActionPass = carousel.SchedulerTasksRun - tasksRunBeforeAction;

                            // Nothing else can queue work (see waitForQueuedFailureCallback()): no other filter was started, the held one has faulted, no difficulty
                            // notification was raised since the arrival, and the due timer couldn't defer itself (no scrolling since setup, long before it was due).
                            otherWorkExcluded = carousel.FilterCount == gateFilterCountBefore + 1
                                                && !carousel.IsFiltering && !carousel.PresentationPending
                                                && Volatile.Read(ref difficultyNotifications) == notificationsAfterArrival
                                                && carousel.ScrollMovements == gateScrollMovementsBefore && !carousel.UserDragging;

                            // The timer has run, so the failure-observation callback appearing now hasn't been executed yet.
                            callbackQueuedWithinBound = waitForQueuedFailureCallback(carousel);
                            tasksRunWhenQueued = carousel.SchedulerTasksRun;
                        });
                    });
                };

                difficultyCache.DifficultiesChanged += testDifficultiesChangedHandler;

                storeCriteriaKeyStars(gateBeatmaps[1], 10.5);

                // Runs the store's notification now, so both handlers run within this step.
                difficultyCache.RunScheduledWork();

                difficultyCache.DifficultiesChanged -= testDifficultiesChangedHandler;
                testDifficultiesChangedHandler = null;

                Assert.That(difficultyCache.SchedulerHasPendingTasks, Is.False, "difficulty cache idle after its notification");
                notificationsAfterArrival = Volatile.Read(ref difficultyNotifications);
            });

            AddAssert("carousel handler scheduled the correction timer", () => handlerRan && timerScheduledByCarouselHandler);
            AddAssert("timer was due", () => timeSinceLastPresentation, () => Is.GreaterThanOrEqualTo(BeatmapCarousel.STAR_RATING_RESORT_DEBOUNCE));
            AddUntilStep("queued action ran, its scheduler pass observed", () => actionRan && passObserved);
            AddAssert("filter was still running when released", () => incompleteWhenReleased);
            AddAssert("filter faulted within the bounded wait", () => faultedWithinBound);
            AddAssert("that pass ran only the action and the due timer", () => tasksRunInActionPass, () => Is.EqualTo(2));
            AddAssert("nothing else could queue work", () => otherWorkExcluded);
            AddAssert("failure callback queued after the timer ran, not yet executed", () => callbackQueuedWithinBound);
            checkQueuedFailureCallbackRanAlone(() => tasksRunWhenQueued, () => notificationsAfterArrival);

            checkFaultedCorrectionKeptWithoutRetries();
        }

        [Test]
        public void TestCorrectionFilterFaultObservedByFailureCallbackBeforeTimer()
        {
            int tasksRunBeforeArrival = 0;

            prepareGateCarousel(4.0, 5.0, 6.0);
            startHeldCorrectionFilter(0, 9.5);

            // With no correction timer pending (nothing is queued), and no filter but the held one started since setup: the failure callback is queued
            // and executed before any timer exists.
            faultCorrectionFilterAndWaitForCallback(() => gates.FilterCount == gateFilterCountBefore + 1);

            // Only now does an arrival schedule a correction timer. It's already due, so it runs on the carousel's next scheduler pass.
            AddStep("store another correction", () =>
            {
                tasksRunBeforeArrival = gates.SchedulerTasksRun;
                storeCriteriaKeyStars(gateBeatmaps[1], 10.5);
            });
            AddUntilStep("correction timer ran", () => gates.SchedulerTasksRun > tasksRunBeforeArrival && !gates.SchedulerHasPendingTasks);

            checkFaultedCorrectionKeptWithoutRetries();
        }

        [Test]
        public void TestDueTimerReturnsWhileCorrectionFilterIsIncomplete()
        {
            bool handlerRan = false;
            bool timerScheduledByCarouselHandler = false;
            bool actionRan = false;
            bool timerRanBeforeAction = false;
            bool incompleteWhenReleased = false;
            bool faultedWithinBound = false;
            bool noOtherFilterCanComplete = false;
            bool callbackQueuedWithinBound = false;
            int tasksRunWhenQueued = 0;
            int notificationsWhenQueued = 0;
            int filterCountAtAction = 0;

            prepareGateCarousel(4.0, 5.0, 6.0);
            startHeldCorrectionFilter(0, 9.5);

            AddStep("store another correction while the filter is held, faulting it right after the due timer", () =>
            {
                var carousel = gates;

                Assert.That(difficultyCache.SchedulerHasPendingTasks, Is.False, "difficulty cache idle");
                Assert.That(carousel.SchedulerHasPendingTasks, Is.False, "no correction timer or callback pending before the arrival");

                testDifficultiesChangedHandler = changed =>
                {
                    if (handlerRan || !changed.Contains(gateBeatmaps[1]))
                        return;

                    handlerRan = true;
                    timerScheduledByCarouselHandler = carousel.SchedulerHasPendingTasks;

                    // Runs after the carousel's next scheduler pass (which runs the due timer) and its children, in the same update.
                    carousel.ScheduleActionAfterChildren(() =>
                    {
                        actionRan = true;
                        // The timer was the only queued task, and returned without queuing anything, so nothing is queued now.
                        timerRanBeforeAction = !carousel.SchedulerHasPendingTasks;
                        incompleteWhenReleased = !heldTask.IsCompleted;
                        filterCountAtAction = carousel.FilterCount;

                        carousel.AfterSorting.Release(heldToken, new InvalidOperationException(failure_a));
                        faultedWithinBound = SpinWait.SpinUntil(() => heldTask.IsFaulted, gate_timeout_ms);

                        // Nothing else can queue work (see waitForQueuedFailureCallback()): no other filter was started and the held one has faulted.
                        noOtherFilterCanComplete = carousel.FilterCount == gateFilterCountBefore + 1 && !carousel.IsFiltering && !carousel.PresentationPending;
                        callbackQueuedWithinBound = waitForQueuedFailureCallback(carousel);
                        tasksRunWhenQueued = carousel.SchedulerTasksRun;
                        notificationsWhenQueued = Volatile.Read(ref difficultyNotifications);
                    });
                };

                difficultyCache.DifficultiesChanged += testDifficultiesChangedHandler;
                storeCriteriaKeyStars(gateBeatmaps[1], 10.5);
                difficultyCache.RunScheduledWork();
                difficultyCache.DifficultiesChanged -= testDifficultiesChangedHandler;
                testDifficultiesChangedHandler = null;
            });

            AddAssert("carousel handler scheduled the correction timer", () => handlerRan && timerScheduledByCarouselHandler);
            AddUntilStep("action ran", () => actionRan);
            AddAssert("due timer ran first", () => timerRanBeforeAction);
            AddAssert("filter was still running at the timer", () => incompleteWhenReleased);
            AddAssert("timer started no filter", () => filterCountAtAction, () => Is.EqualTo(gateFilterCountBefore + 1));
            AddAssert("filter faulted immediately afterwards", () => faultedWithinBound);
            AddAssert("no other filter could queue work", () => noOtherFilterCanComplete);
            AddAssert("failure callback queued after the timer, not yet executed", () => callbackQueuedWithinBound);
            checkQueuedFailureCallbackRanAlone(() => tasksRunWhenQueued, () => notificationsWhenQueued);

            checkFaultedCorrectionKeptWithoutRetries();
        }

        [Test]
        public void TestDelayedFailureCallbackAfterSuccessfulPresentationCannotSuspend()
        {
            CancellationToken externalToken = default;
            Task<IEnumerable<CarouselItem>> externalTask = null!;
            bool actionRan = false;
            bool nothingElseQueued = false;
            int tasksRunBeforeAction = 0;
            int notificationsBeforeAction = 0;
            bool externalFinished = false;
            bool presentationQueued = false;
            bool faultedWithinBound = false;

            // This case observes callback ownership, not panel delivery. Keep groups collapsed so a new presentation cannot rebind rating panels.
            prepareGateCarousel(() => new FilterCriteria
            {
                Sort = SortMode.Difficulty,
                Group = GroupMode.Difficulty,
                Mods = new Mod[] { new OsuModDoubleTime() }
            }, true, 4.0, 5.0, 6.0);
            startHeldCorrectionFilter(0, 9.5);

            AddStep("hold the next filter too, and start an external filter", () =>
            {
                gates.AfterSorting.HoldNextOperation();
                gates.Filter(gateCriteria);
            });
            AddUntilStep("external filter held", () => gates.AfterSorting.HeldTokens.Length, () => Is.EqualTo(2));
            AddStep("record external filter", () =>
            {
                externalToken = gates.AfterSorting.HeldTokens.Single(t => t != heldToken);
                externalTask = gates.StartedFilters.Last();
                Assert.That(heldToken.IsCancellationRequested, Is.True, "correction filter superseded");
            });

            waitForHeldExternalFilterLoadingShown();

            AddStep("finish the external filter, then fault the correction filter, before either callback runs", () => gates.ScheduleAction(() =>
            {
                actionRan = true;
                Assert.That(onlyCollapsedGroupHeadersShown(), Is.True, "no rating panels or selection before the callback window");

                // This action was already taken from the queue. The gate holds both filters, so nothing else can queue work until one is released.
                nothingElseQueued = !gates.SchedulerHasPendingTasks;
                tasksRunBeforeAction = gates.SchedulerTasksRun;
                notificationsBeforeAction = Volatile.Read(ref difficultyNotifications);

                gates.AfterSorting.Release(externalToken);
                // Its task only completes after its presentation was queued.
                externalFinished = SpinWait.SpinUntil(() => externalTask.IsCompletedSuccessfully, gate_timeout_ms);
                presentationQueued = gates.PresentationPending;

                // Faulted only now, so its failure-observation callback can only be queued after the presentation, and runs after it (the queue runs in order).
                gates.AfterSorting.Release(heldToken, new InvalidOperationException(failure_a));
                faultedWithinBound = SpinWait.SpinUntil(() => heldTask.IsFaulted, gate_timeout_ms);
            }));

            AddUntilStep("action ran", () => actionRan);
            AddAssert("nothing else was queued", () => nothingElseQueued);
            AddAssert("external filter finished, its presentation queued first", () => externalFinished && presentationQueued);
            AddAssert("correction filter faulted after it", () => faultedWithinBound);

            // Until the correction check the presentation schedules is due (a timer due a full debounce after it), the carousel's scheduler can only run four tasks:
            // the action, the presentation, the external filter's loading callback and the correction filter's failure-observation callback (see
            // waitForQueuedFailureCallback() for everything else which could queue work, none of which happens here). The presentation is identified by its token,
            // the loading callback by hiding the loading display, so with exactly four tasks run before that timer could, the remaining one is the failure callback.
            AddUntilStep("external filter presented, then the delayed failure callback ran", () => gates.PresentedTokens.Contains(externalToken) && !gates.PresentationPending
                                                                                                && gates.LoadingState == Visibility.Hidden
                                                                                                && gates.SchedulerTasksRun - tasksRunBeforeAction == 4
                                                                                                && gates.Time.Current < gates.LastPresentedTime + BeatmapCarousel.STAR_RATING_RESORT_DEBOUNCE
                                                                                                && onlyCollapsedGroupHeadersShown());
            AddAssert("no difficulty notification meanwhile", () => Volatile.Read(ref difficultyNotifications), () => Is.EqualTo(notificationsBeforeAction));
            AddAssert("presented with its generation", () => gates.PresentedWithGeneration.Last());
            AddAssert("pending correction applied by it", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(1, 2, 0)));
            AddUntilStep("failure still observed", () => countLoggedErrors(failure_a), () => Is.EqualTo(2));
            AddAssert("by the carousel too", () => countCarouselFailureLogs(failure_a), () => Is.EqualTo(1));
            AddUntilStep("its correction check ran, carousel idle", () => !gates.SchedulerHasPendingTasks);

            // The delayed callback found a newer successful presentation, so it can't suspend corrections.
            checkLaterCorrectionResortsOnce(1, 10.5, 2, 0, 1);
            AddAssert("still only collapsed headers after the later correction", onlyCollapsedGroupHeadersShown);

            bool onlyCollapsedGroupHeadersShown()
            {
                var shownModels = gates.ChildrenOfType<ICarouselPanel>().Select(p => p.Item?.Model).ToArray();

                return shownModels.OfType<GroupDefinition>().Any()
                       && !shownModels.OfType<GroupedBeatmap>().Any()
                       && gates.CurrentGroupedBeatmap == null
                       && gates.ExpandedGroup == null;
            }
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TestFaultedReplacementKeepsCorrectionsUntilSuccessfulPresentation(bool supersededCallbackFirst)
        {
            CancellationToken externalToken = default;
            Task<IEnumerable<CarouselItem>> externalTask = null!;

            prepareGateCarousel(4.0, 5.0, 6.0);
            startHeldCorrectionFilter(0, 9.5);

            AddStep("hold the next filter too, and start an external filter", () =>
            {
                gates.AfterSorting.HoldNextOperation();
                gates.Filter(gateCriteria);
            });
            AddUntilStep("external filter held", () => gates.AfterSorting.HeldTokens.Length, () => Is.EqualTo(2));
            AddStep("record external filter", () =>
            {
                externalToken = gates.AfterSorting.HeldTokens.Single(t => t != heldToken);
                externalTask = gates.StartedFilters.Last();
                Assert.That(heldToken.IsCancellationRequested, Is.True, "correction filter superseded");
            });
            waitForHeldExternalFilterLoadingShown();

            // Only the correction filter and the external filter were started since setup. The external filter can't queue work while the gate holds it, nor
            // after it faulted and its loading callback ran.
            bool otherFiltersSettled() => gates.FilterCount == gateFilterCountBefore + 2
                                          && (externalTask.IsFaulted ? gates.LoadingState == Visibility.Hidden : gates.AfterSorting.HeldTokens.Contains(externalToken));

            if (supersededCallbackFirst)
            {
                faultCorrectionFilterAndWaitForCallback(otherFiltersSettled);
                faultExternalFilterAndWait(() => externalToken, () => externalTask);
            }
            else
            {
                faultExternalFilterAndWait(() => externalToken, () => externalTask);
                faultCorrectionFilterAndWaitForCallback(otherFiltersSettled);
            }

            AddAssert("nothing presented", () => gates.PresentedTokens.Count, () => Is.EqualTo(gatePresentedBefore));
            AddAssert("displayed order retained", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(0, 1, 2)));
            AddAssert("correction failure logged by the carousel once", () => countCarouselFailureLogs(failure_a), () => Is.EqualTo(1));
            AddUntilStep("correction failure observed twice in total", () => countLoggedErrors(failure_a), () => Is.EqualTo(2));
            AddUntilStep("external failure observed once", () => countLoggedErrors(failure_b), () => Is.EqualTo(1));

            AddStep("store another correction", () => storeCriteriaKeyStars(gateBeatmaps[1], 10.5));
            waitForGateQuiet();
            AddAssert("no automatic correction filter", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore + 2));
            AddAssert("displayed order still retained", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(0, 1, 2)));

            healWithExternalFilter(2, 0, 1);
            checkLaterCorrectionResortsOnce(2, 13, 0, 1, 2);
        }

        /// <remarks>
        /// Accepted coverage limit (C3 disposal): this only checks that nothing throws and no new filtering happens after disposal.
        /// Not every disposal and callback timing order is covered.
        /// </remarks>
        [Test]
        public void TestDisposalDuringFaultingCorrectionFilter()
        {
            int filterCountAtDisposal = 0;
            int presentedAtDisposal = 0;

            prepareGateCarousel(4.0, 5.0, 6.0);
            startHeldCorrectionFilter(0, 9.5);

            AddStep("dispose the carousel", () =>
            {
                filterCountAtDisposal = gates.FilterCount;
                presentedAtDisposal = gates.PresentedTokens.Count;
                Remove(gates, true);
            });
            AddAssert("disposed", () => gates.DisposedForTest);

            AddStep("fault the held filter", () => gates.AfterSorting.Release(heldToken, new InvalidOperationException(failure_a)));
            AddUntilStep("filter faulted", () => heldTask.IsFaulted);
            AddUntilStep("obsolete failure still observed", () => countLoggedErrors(failure_a), () => Is.EqualTo(2));

            AddStep("store another correction", () => storeCriteriaKeyStars(gateBeatmaps[1], 10.5));
            AddWaitStep("allow any scheduled work to run", 10);

            AddAssert("no new filter", () => gates.FilterCount, () => Is.EqualTo(filterCountAtDisposal));
            AddAssert("nothing presented", () => gates.PresentedTokens.Count, () => Is.EqualTo(presentedAtDisposal));
        }

        [Test]
        public void TestSupersededCorrectionFilterIsAppliedThroughReplacement()
        {
            prepareGateCarousel(4.0, 5.0, 6.0);
            startHeldCorrectionFilter(0, 9.5);

            AddStep("start an external filter", () => gates.Filter(gateCriteria));
            AddUntilStep("external filter presented", () => gates.PresentedTokens.Count > gatePresentedBefore && !gates.IsFiltering && !gates.PresentationPending);
            AddAssert("with its generation", () => gates.PresentedWithGeneration.Last());
            AddAssert("pending correction applied by it", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(1, 2, 0)));

            AddStep("release the superseded correction filter", () => gates.AfterSorting.Release(heldToken));
            AddUntilStep("superseded filter finished", () => heldTask.IsCompleted);
            AddAssert("it finished without a fault or items", () => heldTask.IsCompletedSuccessfully && !heldTask.GetResultSafely().Any());
            waitForGateQuiet();

            AddAssert("superseded filter never presented", () => gates.PresentedTokens, () => Does.Not.Contain(heldToken));
            AddAssert("no further filter", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore + 2));

            checkLaterCorrectionResortsOnce(1, 10.5, 2, 0, 1);
        }

        [Test]
        public void TestPresentationWithoutGenerationKeepsCorrectionsWithoutRecoveryLoop()
        {
            prepareGateCarousel(4.0, 5.0, 6.0);

            AddStep("skip sorting for the next filter only", () => gates.Sorting.SkipNextOperation());
            AddStep("store a correction", () => storeCriteriaKeyStars(gateBeatmaps[0], 9.5));
            AddUntilStep("correction filter presented", () => gates.PresentedTokens.Count > gatePresentedBefore && !gates.IsFiltering && !gates.PresentationPending);

            AddAssert("sorting skipped for that filter only", () => gates.Sorting.SkippedOperations, () => Is.EqualTo(1));
            AddAssert("presented without a generation", () => gates.PresentedWithGeneration.Last(), () => Is.False);
            AddAssert("one correction filter", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore + 1));
            AddAssert("missing generation logged once", () => loggedCarouselMessages.Count(m => m.Contains(missing_generation_message, StringComparison.Ordinal)), () => Is.EqualTo(1));

            AddStep("store another correction", () => storeCriteriaKeyStars(gateBeatmaps[1], 10.5));
            waitForGateQuiet();
            AddAssert("no recovery filter", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore + 1));

            healWithExternalFilter(2, 0, 1);
            checkLaterCorrectionResortsOnce(2, 13, 0, 1, 2);
        }

        [Test]
        public void TestArrivalDuringGatedCorrectionFilterStaysDirty()
        {
            CancellationToken correctionToken = default;

            // Three sets, nothing selected: every difficulty group stays collapsed (see prepareGateCarousel()).
            prepareGateCarousel(() =>
            {
                var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Group = GroupMode.Difficulty, Mods = new Mod[] { new OsuModDoubleTime() } };
                // Matching then reads star ratings too, so all three filters share one value per beatmap.
                criteria.UserStarDifficulty.Max = 100;
                return criteria;
            }, true, 4.0, 5.0, 6.0);

            AddAssert("grouped by approximation", () => presentedStarGroupOf(gates.PresentedBeatmaps.Last(), gateBeatmaps[0]),
                () => Is.EqualTo((int)StarRatingApproximator.Approximate(gateBeatmaps[0], null, new Mod[] { new OsuModDoubleTime() })));

            AddStep("hold the next filter after matching", () => gates.AfterMatching.HoldNextOperation());
            AddStep("store a correction into the 9 star group", () => storeCriteriaKeyStars(gateBeatmaps[0], 9.5));
            AddUntilStep("correction filter held after matching", () => gates.AfterMatching.HeldTokens.Length, () => Is.EqualTo(1));
            AddStep("record correction filter", () => correctionToken = gates.AfterMatching.HeldTokens.Single());

            AddStep("store a newer correction into the 3 star group while it is held", () => storeCriteriaKeyStars(gateBeatmaps[0], 3.2));
            AddStep("release the correction filter", () => gates.AfterMatching.Release(correctionToken));

            AddUntilStep("correction filter presented", () => gates.PresentedTokens.Contains(correctionToken));
            AddAssert("its sorting used the value its matching read", () => gates.PresentedStarRatings[gates.PresentedTokens.IndexOf(correctionToken)][gateBeatmaps[0]], () => Is.EqualTo(9.5));
            AddAssert("its grouping used the same value", () => presentedStarGroupOf(gates.PresentedBeatmaps[gates.PresentedTokens.IndexOf(correctionToken)], gateBeatmaps[0]), () => Is.EqualTo(9));

            AddUntilStep("newer correction applied by a second batch", () => presentedStarGroupOf(gates.PresentedBeatmaps.Last(), gateBeatmaps[0]), () => Is.EqualTo(3));
            waitForGateQuiet();
            AddAssert("two correction filters", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore + 2));
            AddAssert("last presentation used the newer value", () => gates.PresentedStarRatings.Last()[gateBeatmaps[0]], () => Is.EqualTo(3.2));
        }

        [Test]
        public void TestZeroCascadeSuppressesIntermediateResortsUntilSweepComplete()
        {
            var osuRuleset = new osu.Game.Rulesets.Osu.OsuRuleset().RulesetInfo;
            var dt = new Mod[] { new OsuModDoubleTime() };

            prepareGateCarousel(() => new FilterCriteria
            {
                Ruleset = osuRuleset,
                Sort = SortMode.Difficulty,
                Group = GroupMode.None,
                Mods = dt,
            }, false, 4.0, 5.0, 6.0);

            AddStep("simulate active sweep and store mid-sweep exact stars", () =>
            {
                difficultyCache.SimulateActiveSweep = true;
                storeCriteriaKeyStars(gateBeatmaps[0], 9.5);
            });

            AddWaitStep("wait past STAR_RATING_RESORT_DEBOUNCE", 12);
            AddAssert("0 intermediate re-sorts occurred during active sweep", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore));

            AddStep("complete sweep and notify carousel", () =>
            {
                difficultyCache.SimulateActiveSweep = false;
                difficultyCache.NotifyActiveSweepCompletedForTests(ModStarRatingKey.Build(osuRuleset, dt));
            });

            AddUntilStep("1 final atomic re-sort runs and moves beatmap 0 to end", () =>
                gates.FilterCount == gateFilterCountBefore + 1
                && gates.PresentedBeatmaps.Last().Last().Beatmap.ID == gateBeatmaps[0].ID);
        }

        private void prepareGateCarousel(params double[] starRatings) => prepareGateCarousel(() => new FilterCriteria
        {
            Sort = SortMode.Difficulty,
            Mods = new Mod[] { new OsuModDoubleTime() }
        }, false, starRatings);

        /// <summary>
        /// Replaces the shared carousel with a <see cref="GateTestCarousel"/>, adds single-difficulty sets and waits until everything settles.
        /// Panels request exact star ratings for hard rock (another key), so only direct double time stores change what the carousel filters by.
        /// </summary>
        /// <param name="createCriteria">Creates the gate carousel's criteria.</param>
        /// <param name="groupsStayCollapsed">
        /// Whether the criteria put beatmaps under group headers which stay collapsed. Gate cases select nothing, and with more than one set the carousel doesn't
        /// select one itself, so no group is expanded and no beatmap panel is shown. Only beatmap panels request exact star ratings, so there are none to wait for:
        /// this waits for the collapsed state instead, and checks it held while settling.
        /// </param>
        /// <param name="starRatings">Base star ratings of the single-difficulty sets to add.</param>
        private void prepareGateCarousel(Func<FilterCriteria> createCriteria, bool groupsStayCollapsed, params double[] starRatings)
        {
            AddStep("select hard rock for panels", () => SelectedMods.Value = new Mod[] { new OsuModHardRock() });
            useCriteriaKeyStars();
            mountGateCarousel(createCriteria);
            addBeatmaps(starRatings);
            AddStep("order beatmaps by base star rating", () => gateBeatmaps = addedBeatmaps.OrderBy(b => b.StarRating).ToArray());

            AddUntilStep("all beatmaps presented", () => !gates.IsFiltering && !gates.PresentationPending
                                                        && gates.DisplayedBeatmaps.Length == gateBeatmaps.Length
                                                        && gates.PresentedWithGeneration.LastOrDefault());

            if (groupsStayCollapsed)
            {
                AddUntilStep("only collapsed group headers shown", onlyCollapsedGroupHeadersShown);
                waitForGateQuiet();
                AddAssert("still only collapsed group headers after settling", onlyCollapsedGroupHeadersShown);
            }
            else
            {
                AddUntilStep("visible panels received their exact star ratings", () =>
                {
                    var panelBeatmaps = gates.ChildrenOfType<ICarouselPanel>().Select(p => p.Item?.Model).OfType<GroupedBeatmap>().ToArray();
                    return panelBeatmaps.Length > 0 && panelBeatmaps.All(g => reportedBeatmaps.Contains(g.Beatmap));
                });
                waitForGateQuiet();
            }

            AddStep("store filter and presentation counts", () =>
            {
                gateFilterCountBefore = gates.FilterCount;
                gatePresentedBefore = gates.PresentedTokens.Count;
                gateScrollMovementsBefore = gates.ScrollMovements;
            });

            bool onlyCollapsedGroupHeadersShown()
            {
                var shownModels = gates.ChildrenOfType<ICarouselPanel>().Select(p => p.Item?.Model).ToArray();

                return shownModels.OfType<GroupDefinition>().Any()
                       && !shownModels.OfType<GroupedBeatmap>().Any()
                       && gates.CurrentGroupedBeatmap == null
                       && gates.ExpandedGroup == null;
            }
        }

        private void mountGateCarousel(Func<FilterCriteria> createCriteria) => AddStep("replace carousel with gate carousel", () =>
        {
            // The shared carousel and its helpers aren't used by gate cases. Disposing it unsubscribes it from the difficulty cache,
            // and clearing the shared field makes the base stats reader skip it.
            var previous = Carousel;
            ((Container)previous.Parent!).Remove(previous, true);
            Carousel = null!;

            Add(gateCarousel = new GateTestCarousel
            {
                RequestSelection = b => gateCarousel!.CurrentGroupedBeatmap = b,
                RequestRecommendedSelection = groupedBeatmaps => gateCarousel!.CurrentGroupedBeatmap = groupedBeatmaps.First(),
                BleedTop = 50,
                BleedBottom = 50,
                Anchor = Anchor.Centre,
                Origin = Anchor.Centre,
                Width = 800,
                RelativeSizeAxes = Axes.Y,
            });

            gateCarousel.Filter(gateCriteria = createCriteria());
        });

        private void waitForGateQuiet()
        {
            double startTime = 0;

            AddStep("store time", () => startTime = Time.Current);
            AddUntilStep("gate carousel quiet well past re-sort debounce", () => Time.Current - startTime > BeatmapCarousel.STAR_RATING_RESORT_DEBOUNCE * 3
                                                                                && !gates.IsFiltering && !gates.PresentationPending && !gates.SchedulerHasPendingTasks);
        }

        /// <summary>
        /// Stores a correction which crosses its neighbours, waits for the correction timer to start a filter, and holds that filter after sorting.
        /// </summary>
        private void startHeldCorrectionFilter(int beatmapIndex, double stars)
        {
            AddStep("hold next filter after sorting", () => gates.AfterSorting.HoldNextOperation());
            AddStep($"store exact star rating {stars}", () => storeCriteriaKeyStars(gateBeatmaps[beatmapIndex], stars));
            recordHeldOperation(1);
            AddAssert("started by the correction timer", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore + 1));
            AddAssert("nothing presented since", () => gates.PresentedTokens.Count, () => Is.EqualTo(gatePresentedBefore));
        }

        private void recordHeldOperation(int expectedHeld)
        {
            AddUntilStep("filter held after sorting", () => gates.AfterSorting.HeldTokens.Length, () => Is.EqualTo(expectedHeld));
            AddStep("record held filter", () =>
            {
                heldToken = gates.AfterSorting.HeldTokens.Last();
                heldTask = gates.StartedFilters.Last();
                Assert.That(heldTask.IsCompleted, Is.False);
            });
        }

        /// <summary>
        /// Faults the held correction filter from the update thread and waits there for its failure-observation callback to be queued, then checks it ran alone.
        /// </summary>
        /// <param name="otherFiltersSettled">
        /// Whether every other filter started since setup can no longer queue work on the carousel's scheduler (see <see cref="waitForQueuedFailureCallback"/>).
        /// </param>
        private void faultCorrectionFilterAndWaitForCallback(Func<bool> otherFiltersSettled)
        {
            bool otherWorkExcluded = false;
            bool faultedWithinBound = false;
            bool callbackQueuedWithinBound = false;
            int tasksRunWhenQueued = 0;
            int notificationsWhenQueued = 0;

            AddStep("fault the held correction filter, wait for its failure callback to be queued", () =>
            {
                otherWorkExcluded = !gates.SchedulerHasPendingTasks && otherFiltersSettled();

                gates.AfterSorting.Release(heldToken, new InvalidOperationException(failure_a));
                faultedWithinBound = SpinWait.SpinUntil(() => heldTask.IsFaulted, gate_timeout_ms);
                callbackQueuedWithinBound = waitForQueuedFailureCallback(gates);

                tasksRunWhenQueued = gates.SchedulerTasksRun;
                notificationsWhenQueued = Volatile.Read(ref difficultyNotifications);
            });

            AddAssert("nothing else queued, no other filter could queue work", () => otherWorkExcluded);
            AddAssert("faulted within the bounded wait", () => faultedWithinBound);
            AddAssert("failure callback queued, not yet executed", () => callbackQueuedWithinBound);
            checkQueuedFailureCallbackRanAlone(() => tasksRunWhenQueued, () => notificationsWhenQueued);
        }

        /// <summary>
        /// Waits, on the update thread, until the carousel's scheduler has work queued. Used to see the faulted correction filter's failure-observation callback
        /// (scheduled by the carousel's continuation of that filter's task) being queued.
        /// </summary>
        /// <remarks>
        /// <para>
        /// Only identifies that callback while its identity is unambiguous, which each caller establishes where it calls this: the carousel's scheduler had nothing
        /// queued (including delayed tasks), and nothing else can queue work on it meanwhile. Work can only reach it from: its correction timers (scheduled from
        /// difficulty notifications, from presentations, or by a due timer deferring itself), filter presentations, the loading display callbacks of
        /// <see cref="BeatmapCarousel.Filter"/>, beatmap set changes, keyboard traversal, the test's own actions, and correction filters' failure-observation callbacks.
        /// While this runs on the update thread, neither the carousel's scheduler nor the difficulty cache's (which raises its notifications on this thread) can
        /// run, nothing changes beatmap sets or sends input, and the caller has shown that no other filter can complete (none is in flight, or the gate holds it),
        /// so only the faulted filter's continuation can queue work.
        /// </para>
        /// <para>
        /// The task appearing therefore shows the callback was queued and, since the scheduler can't run until this returns, not yet executed.
        /// <see cref="checkQueuedFailureCallbackRanAlone"/> then checks it ran as the only task. Neither depends on the order of task continuations.
        /// </para>
        /// </remarks>
        private static bool waitForQueuedFailureCallback(GateTestCarousel carousel) => SpinWait.SpinUntil(() => carousel.SchedulerHasPendingTasks, gate_timeout_ms);

        /// <summary>
        /// After <see cref="waitForQueuedFailureCallback"/> saw the failure-observation callback queued: waits until the carousel's scheduler is idle again, and checks
        /// that exactly one task ran meanwhile (that callback) and no difficulty notification could have scheduled a correction timer.
        /// </summary>
        private void checkQueuedFailureCallbackRanAlone(Func<int> tasksRunWhenQueued, Func<int> notificationsWhenQueued)
        {
            AddUntilStep("failure callback ran", () => !gates.SchedulerHasPendingTasks);
            AddAssert("it was the only task run since it was queued", () => gates.SchedulerTasksRun - tasksRunWhenQueued(), () => Is.EqualTo(1));
            AddAssert("no difficulty notification meanwhile", () => Volatile.Read(ref difficultyNotifications), () => Is.EqualTo(notificationsWhenQueued()));
        }

        /// <summary>
        /// Waits until the external filter's loading display is shown while the gate holds it, with nothing else queued on the carousel's scheduler (its delayed
        /// loading display task has run). Its completion callback can then be seen to run by the display being hidden again.
        /// </summary>
        private void waitForHeldExternalFilterLoadingShown()
            => AddUntilStep("loading shown for the held external filter, carousel otherwise idle", () => gates.LoadingState == Visibility.Visible && !gates.SchedulerHasPendingTasks);

        private void faultExternalFilterAndWait(Func<CancellationToken> token, Func<Task<IEnumerable<CarouselItem>>> task)
        {
            AddStep("fault the external filter", () => gates.AfterSorting.Release(token(), new InvalidOperationException(failure_b)));
            AddUntilStep("faulted and observed", () => task().IsFaulted && countLoggedErrors(failure_b) > 0);
            AddUntilStep("its loading callback ran, carousel idle", () => gates.LoadingState == Visibility.Hidden && !gates.SchedulerHasPendingTasks);
        }

        /// <summary>
        /// After the held correction filter faulted (and a second correction arrived meanwhile): order and corrections are kept, further arrivals start no
        /// automatic correction filter, and a successful external filter applies them and lets later corrections work normally again.
        /// </summary>
        private void checkFaultedCorrectionKeptWithoutRetries()
        {
            AddAssert("no further filter started", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore + 1));
            AddAssert("failed filter never presented", () => gates.PresentedTokens, () => Does.Not.Contain(heldToken));
            AddAssert("displayed order retained", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(0, 1, 2)));
            AddAssert("failure logged by the carousel once", () => countCarouselFailureLogs(failure_a), () => Is.EqualTo(1));
            AddUntilStep("failure observed twice in total", () => countLoggedErrors(failure_a), () => Is.EqualTo(2));

            AddStep("store a further correction", () => storeCriteriaKeyStars(gateBeatmaps[0], 12));
            waitForGateQuiet();
            AddAssert("no automatic correction filter", () => gates.FilterCount, () => Is.EqualTo(gateFilterCountBefore + 1));
            AddAssert("displayed order still retained", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(0, 1, 2)));

            healWithExternalFilter(2, 1, 0);
            checkLaterCorrectionResortsOnce(2, 13, 1, 0, 2);
        }

        private void healWithExternalFilter(params int[] expectedOrder)
        {
            int filterCount = 0;
            int presented = 0;

            AddStep("successful external filter", () =>
            {
                filterCount = gates.FilterCount;
                presented = gates.PresentedTokens.Count;
                gates.Filter(gateCriteria);
            });
            AddUntilStep("external filter presented", () => gates.PresentedTokens.Count > presented && !gates.IsFiltering && !gates.PresentationPending);
            AddAssert("with its generation", () => gates.PresentedWithGeneration.Last());
            AddAssert("pending corrections applied by it", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(expectedOrder)));
            waitForGateQuiet();
            AddAssert("no correction filter needed after it", () => gates.FilterCount, () => Is.EqualTo(filterCount + 1));
        }

        private void checkLaterCorrectionResortsOnce(int beatmapIndex, double stars, params int[] expectedOrder)
        {
            int filterCount = 0;

            AddStep($"store a later correction ({stars})", () =>
            {
                filterCount = gates.FilterCount;
                storeCriteriaKeyStars(gateBeatmaps[beatmapIndex], stars);
            });
            AddUntilStep("re-sorted by the later correction", () => gates.DisplayedBeatmaps, () => Is.EqualTo(gateOrder(expectedOrder)));
            waitForGateQuiet();
            AddAssert("one correction filter", () => gates.FilterCount, () => Is.EqualTo(filterCount + 1));
            AddAssert("presented with its generation", () => gates.PresentedWithGeneration.Last());
        }

        private BeatmapInfo[] gateOrder(params int[] indices) => indices.Select(i => gateBeatmaps[i]).ToArray();

        private static int presentedStarGroupOf(IEnumerable<GroupedBeatmap> presented, BeatmapInfo beatmap)
            => presented.Single(g => g.Beatmap.Equals(beatmap)).Group!.Order;

        private int countLoggedErrors(string marker) => loggedErrors.Count(e => exceptionChainContains(e.Exception, marker));

        private int countCarouselFailureLogs(string marker)
            => loggedErrors.Count(e => e.Message.Contains(carousel_failure_message, StringComparison.Ordinal) && exceptionChainContains(e.Exception, marker));

        private static bool exceptionChainContains(Exception? exception, string marker)
        {
            for (; exception != null; exception = exception.InnerException)
            {
                if (exception.Message.Contains(marker, StringComparison.Ordinal))
                    return true;
            }

            return false;
        }

        #endregion

        #region Shared helpers and per-case state

        private readonly ConcurrentQueue<LogEntry> loggedErrors = new ConcurrentQueue<LogEntry>();
        private readonly ConcurrentQueue<string> loggedCarouselMessages = new ConcurrentQueue<string>();

        /// <summary>
        /// Exact star ratings for the criteria's key (default double time). Other keys get 3 above base.
        /// </summary>
        private readonly ConcurrentDictionary<BeatmapInfo, double> criteriaKeyStars = new ConcurrentDictionary<BeatmapInfo, double>();

        private Action<IReadOnlyCollection<BeatmapInfo>>? testDifficultiesChangedHandler;

        private ScheduledDelegate? continuousArrivals;

        /// <summary>
        /// Records log entries without changing how anything is logged or handled.
        /// </summary>
        private void onLogEntry(LogEntry entry)
        {
            if (entry.Level == LogLevel.Error)
                loggedErrors.Enqueue(entry);
            else if (entry.Message?.Contains(nameof(BeatmapCarousel), StringComparison.Ordinal) == true)
                loggedCarouselMessages.Enqueue(entry.Message);
        }

        private void cleanUpCaseState()
        {
            Logger.NewEntry -= onLogEntry;

            if (testDifficultiesChangedHandler != null)
            {
                difficultyCache.DifficultiesChanged -= testDifficultiesChangedHandler;
                testDifficultiesChangedHandler = null;
            }

            difficultyCache.ComputeDifficultyAsync = null;

            continuousArrivals?.Cancel();
            continuousArrivals = null;

            if (filterControl != null)
            {
                // Removed with its container, so it stops tracking the selected mods before the next case changes them.
                if (filterControl.Parent is Drawable filterControlContainer && filterControlContainer.Parent != null)
                    Remove(filterControlContainer, true);

                filterControl = null;
            }

            filterControlCriteria.Clear();
            classicKeyStars.Clear();

            if (gateCarousel != null)
            {
                // Held operations are released so no work stays pending. The carousel itself is disposed with the scene's children.
                gateCarousel.AfterMatching.ReleaseAll();
                gateCarousel.AfterSorting.ReleaseAll();
                gateCarousel = null;
            }
        }

        private void useCriteriaKeyStars() => AddStep("exact double time star ratings per beatmap", () =>
        {
            criteriaKeyStars.Clear();
            difficultyCache.ComputeDifficulty = lookup => isCriteriaKey(lookup) && criteriaKeyStars.TryGetValue(lookup.BeatmapInfo, out double stars)
                ? new StarDifficulty(stars, 0)
                : new StarDifficulty(lookup.BeatmapInfo.StarRating + 3, 0);
        });

        private static bool isCriteriaKey(BeatmapDifficultyCache.DifficultyCacheLookup lookup)
            => lookup.OrderedMods.Length == 1 && lookup.OrderedMods[0] is OsuModDoubleTime doubleTime && doubleTime.SpeedChange.IsDefault;

        /// <summary>
        /// Stores an exact star rating for the criteria's key through the cache's actual storage path, as any caller computing it would.
        /// Only call on the update thread, with the synchronous computation path.
        /// </summary>
        private void storeCriteriaKeyStars(BeatmapInfo beatmap, double stars)
        {
            var mods = new Mod[] { new OsuModDoubleTime() };

            criteriaKeyStars[beatmap] = stars;

            // A cache hit returns the stored value without storing again, so a replacement is stored after the previous one is invalidated.
            if (difficultyCache.GetExistingDifficulty(beatmap, beatmap.Ruleset, mods) != null)
                difficultyCache.Invalidate(beatmap, beatmap);

            var stored = difficultyCache.GetDifficultyAsync(beatmap, beatmap.Ruleset, mods);

            Assert.That(stored.IsCompletedSuccessfully, Is.True, "stored synchronously");
            Assert.That(difficultyCache.GetExistingDifficulty(beatmap, beatmap.Ruleset, mods)?.Stars, Is.EqualTo(stars));
        }

        private int starGroupOf(BeatmapInfo beatmap)
            => presentedStarGroupOf(Carousel.GetCarouselItems()!.Select(i => i.Model).OfType<GroupedBeatmap>(), beatmap);

        private double? panelStarsOf(BeatmapInfo beatmap) => Carousel.ChildrenOfType<PanelBeatmapStandalone>()
                                                                      .Where(p => p.Item?.Model is GroupedBeatmap g && g.Beatmap.Equals(beatmap))
                                                                      .SelectMany(p => p.ChildrenOfType<StarRatingDisplay>())
                                                                      .Select(d => (double?)d.Current.Value.Stars)
                                                                      .FirstOrDefault();

        #endregion

        private void createCarousel()
        {
            // CreateCarousel() replaces the test scene's children, which would otherwise dispose the difficulty cache.
            // The cache must stay loaded for its scheduler to run, so it's kept alongside the carousel.
            AddStep("detach difficulty cache", () =>
            {
                if (difficultyCache.Parent != null)
                    Remove(difficultyCache, false);
            });

            CreateCarousel();

            AddStep("attach difficulty cache", () => Add(difficultyCache));
        }

        private void addBeatmaps(params double[] starRatings) => AddStep($"add {starRatings.Length} beatmaps", () =>
        {
            BeatmapSets.AddRange(starRatings.Select(starRating =>
            {
                var set = TestResources.CreateTestBeatmapSetInfo(1);
                set.Beatmaps[0].StarRating = starRating;
                addedBeatmaps.Add(set.Beatmaps[0]);
                return set;
            }));
        });

        private void sortByDifficultyWithDoubleTime()
        {
            ApplyToFilterAndWaitForFilter("sort by difficulty with double time", c =>
            {
                c.Sort = SortMode.Difficulty;
                c.Mods = new Mod[] { new OsuModDoubleTime() };
            });

            AddStep("store filter count", () => filterCountBeforeArrivals = Carousel.FilterCount);
        }

        private void checkOrder(params double[] baseStarRatings) =>
            AddAssert("sorted by approximations", () => Carousel.PostFilterBeatmaps.Select(b => b.StarRating), () => Is.EqualTo(baseStarRatings));

        /// <summary>
        /// Waits for exact star ratings of this test's beatmaps. Bindables from previous tests' carousels can also report when mods change, so those are ignored.
        /// </summary>
        private void waitForTrackedDifficultyUpdates() => AddUntilStep("exact star ratings arrived", () => reportedBeatmaps.Any(b => b is BeatmapInfo beatmap && addedBeatmaps.Contains(beatmap)));

        /// <summary>
        /// Waits long enough for any pending re-sort to have been applied.
        /// Filtering is also waited for, as its debounce runs in real time while headless tests run faster than that.
        /// </summary>
        private void waitForResortDebounce()
        {
            double startTime = 0;

            AddStep("store time", () => startTime = Time.Current);
            AddUntilStep("wait well past re-sort debounce", () => Time.Current - startTime > BeatmapCarousel.STAR_RATING_RESORT_DEBOUNCE * 3 && !Carousel.IsFiltering);
        }

        private object?[] trackedDifficultyUpdatedTargets()
        {
            // An event's subscribers can't be read from outside its class, so read them from the compiler-generated backing field.
            var field = typeof(BeatmapDifficultyCache).GetField(nameof(BeatmapDifficultyCache.TrackedDifficultyUpdated), BindingFlags.Instance | BindingFlags.NonPublic)!;
            var handlers = (Delegate?)field.GetValue(difficultyCache);

            return handlers?.GetInvocationList().Select(d => d.Target).ToArray() ?? Array.Empty<object?>();
        }

        private partial class TestBeatmapDifficultyCache : BeatmapDifficultyCache
        {
            public bool SimulateActiveSweep { get; set; }

            public override bool IsActiveSweepRunningFor(osu.Game.Rulesets.IRulesetInfo? ruleset, IEnumerable<Mod>? mods) => SimulateActiveSweep;

            public Func<DifficultyCacheLookup, StarDifficulty>? ComputeDifficulty { get; set; }

            /// <summary>
            /// Optional asynchronous computation. Returning <c>null</c> (or leaving this unset) uses the synchronous <see cref="ComputeDifficulty"/> path unchanged.
            /// </summary>
            public Func<DifficultyCacheLookup, CancellationToken, Task<StarDifficulty?>?>? ComputeDifficultyAsync { get; set; }

            public bool SchedulerHasPendingTasks => Scheduler.HasPendingTasks;

            /// <summary>
            /// Runs this cache's already scheduled work (such as a queued notification) now, on the update thread.
            /// </summary>
            public void RunScheduledWork() => Scheduler.Update();

            protected override Task<StarDifficulty?> ComputeValueAsync(DifficultyCacheLookup lookup, CancellationToken token = default)
            {
                var asyncComputation = ComputeDifficultyAsync?.Invoke(lookup, token);
                if (asyncComputation != null)
                    return asyncComputation;

                return Task.FromResult<StarDifficulty?>(ComputeDifficulty?.Invoke(lookup) ?? new StarDifficulty(lookup.BeatmapInfo.StarRating, 0));
            }
        }

        /// <summary>
        /// Derived directly from <see cref="BeatmapCarousel"/> (not the shared test carousel, whose asynchronous wrapper around <see cref="FilterAsync"/>
        /// would hide the window between a filter finishing and its presentation). Its own filters are reused, with gates inserted around sorting.
        /// </summary>
        private partial class GateTestCarousel : BeatmapCarousel
        {
            public readonly OperationGate AfterMatching = new OperationGate();
            public readonly OperationGate AfterSorting = new OperationGate();
            public readonly SkippableSorting Sorting;
            public readonly BeatmapCarouselFilterSorting RealSorting;

            public readonly List<CancellationToken> PresentedTokens = new List<CancellationToken>();
            public readonly List<bool> PresentedWithGeneration = new List<bool>();
            public readonly List<Dictionary<BeatmapInfo, double>> PresentedStarRatings = new List<Dictionary<BeatmapInfo, double>>();
            public readonly List<GroupedBeatmap[]> PresentedBeatmaps = new List<GroupedBeatmap[]>();
            public readonly List<Task<IEnumerable<CarouselItem>>> StartedFilters = new List<Task<IEnumerable<CarouselItem>>>();

            public double LastPresentedTime { get; private set; } = double.MinValue;

            public GateTestCarousel()
            {
                var matching = Filters.OfType<BeatmapCarouselFilterMatching>().Single();
                RealSorting = Filters.OfType<BeatmapCarouselFilterSorting>().Single();
                var grouping = Filters.OfType<BeatmapCarouselFilterGrouping>().Single();

                Sorting = new SkippableSorting(RealSorting);

                // The inherited init-only property is the intended extension point. Grouping stays last, as the matched beatmap count is read from it.
                Filters = new ICarouselFilter[] { matching, AfterMatching, Sorting, AfterSorting, grouping };
            }

            public bool PresentationPending => IsPresentationPending;

            public bool DisposedForTest => base.IsDisposed;

            public new GroupDefinition? ExpandedGroup => base.ExpandedGroup;

            /// <summary>
            /// Whether this carousel's scheduler has anything queued, including delayed tasks which aren't due yet (and cancelled ones until they would have been).
            /// </summary>
            public bool SchedulerHasPendingTasks => Scheduler.HasPendingTasks;

            /// <summary>
            /// How many tasks this carousel's scheduler has run. A task is counted once it returns.
            /// </summary>
            public int SchedulerTasksRun => Scheduler.TotalTasksRun;

            /// <summary>
            /// The state of the loading display, which <see cref="BeatmapCarousel.Filter"/> shows after a short delay while its filter runs, and hides from a callback
            /// scheduled when that filter's task completes. Once it was shown, hiding it shows that callback has run.
            /// </summary>
            public Visibility LoadingState => InternalChildren.OfType<osu.Game.Graphics.UserInterface.LoadingLayer>().Single().State.Value;

            /// <summary>
            /// How many updates saw the scroll position change. A due correction timer only defers itself (scheduling a retry) while the user drags or shortly after
            /// the scroll position changed, so an unchanged count since well before a timer, without dragging, shows it couldn't defer.
            /// </summary>
            public int ScrollMovements { get; private set; }

            public bool UserDragging => Scroll.IsUserDragging;

            private double lastObservedScrollPosition = double.NaN;

            protected override void Update()
            {
                base.Update();

                if (!Scroll.Current.Equals(lastObservedScrollPosition))
                {
                    lastObservedScrollPosition = Scroll.Current;
                    ScrollMovements++;
                }
            }

            public void ScheduleAction(Action action) => Schedule(action);

            public void ScheduleActionAfterChildren(Action action) => ScheduleAfterChildren(action);

            public BeatmapInfo[] DisplayedBeatmaps => GetCarouselItems()?.Select(i => i.Model).OfType<GroupedBeatmap>().Select(g => g.Beatmap).ToArray() ?? Array.Empty<BeatmapInfo>();

            protected override Task<IEnumerable<CarouselItem>> FilterAsync(bool clearExistingPanels = false)
            {
                // The actual task, not wrapped in another asynchronous operation.
                var task = base.FilterAsync(clearExistingPanels);
                StartedFilters.Add(task);
                return task;
            }

            protected override void HandleFilterPresented(CancellationToken filterToken)
            {
                base.HandleFilterPresented(filterToken);

                PresentedTokens.Add(filterToken);
                PresentedWithGeneration.Add(RealSorting.HasCurrentGeneration);
                PresentedStarRatings.Add(RealSorting.LastEffectiveStarRatings.ToDictionary(kvp => kvp.Key, kvp => kvp.Value));
                PresentedBeatmaps.Add(GetCarouselItems()?.Select(i => i.Model).OfType<GroupedBeatmap>().ToArray() ?? Array.Empty<GroupedBeatmap>());
                LastPresentedTime = Time.Current;
            }

            protected override List<BeatmapCollection> GetAllCollections() => new List<BeatmapCollection>();

            protected override Dictionary<Guid, ScoreRank> GetBeatmapInfoGuidToTopRankMapping(FilterCriteria criteria) => new Dictionary<Guid, ScoreRank>();
        }

        /// <summary>
        /// A pass-through filter which can hold chosen operations, then release them or make them fail.
        /// Held operations deliberately ignore cancellation, so superseded operations really finish late.
        /// </summary>
        private sealed class OperationGate : ICarouselFilter
        {
            private readonly object sync = new object();
            private readonly List<(CancellationToken token, TaskCompletionSource<bool> release)> held = new List<(CancellationToken, TaskCompletionSource<bool>)>();
            private int operationsToHold;

            public int BeatmapItemsCount => 0;

            public void HoldNextOperation()
            {
                lock (sync)
                    operationsToHold++;
            }

            public CancellationToken[] HeldTokens
            {
                get
                {
                    lock (sync)
                        return held.Select(h => h.token).ToArray();
                }
            }

            public async Task<List<CarouselItem>> Run(IEnumerable<CarouselItem> items, CancellationToken cancellationToken)
            {
                var list = items as List<CarouselItem> ?? items.ToList();
                TaskCompletionSource<bool>? release = null;

                lock (sync)
                {
                    if (operationsToHold > 0)
                    {
                        operationsToHold--;
                        release = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        held.Add((cancellationToken, release));
                    }
                }

                if (release != null)
                    await release.Task.ConfigureAwait(false);

                return list;
            }

            public void Release(CancellationToken token, Exception? failure = null)
            {
                TaskCompletionSource<bool> release;

                lock (sync)
                {
                    int index = held.FindIndex(h => h.token == token);
                    if (index < 0)
                        throw new InvalidOperationException("That operation isn't held.");

                    release = held[index].release;
                    held.RemoveAt(index);
                }

                if (failure != null)
                    release.SetException(failure);
                else
                    release.SetResult(true);
            }

            public void ReleaseAll()
            {
                TaskCompletionSource<bool>[] releases;

                lock (sync)
                {
                    releases = held.Select(h => h.release).ToArray();
                    held.Clear();
                    operationsToHold = 0;
                }

                foreach (var release in releases)
                    release.TrySetResult(true);
            }
        }

        /// <summary>
        /// Wraps the carousel's real sorting filter, and can skip it for exactly one chosen operation (so that operation has no sort generation).
        /// </summary>
        private sealed class SkippableSorting : ICarouselFilter
        {
            private readonly ICarouselFilter sorting;
            private int operationsToSkip;
            private int skippedOperations;

            public SkippableSorting(ICarouselFilter sorting)
            {
                this.sorting = sorting;
            }

            public int BeatmapItemsCount => sorting.BeatmapItemsCount;

            public int SkippedOperations => Volatile.Read(ref skippedOperations);

            public void SkipNextOperation() => Interlocked.Increment(ref operationsToSkip);

            public Task<List<CarouselItem>> Run(IEnumerable<CarouselItem> items, CancellationToken cancellationToken)
            {
                if (tryTakeSkip())
                {
                    Interlocked.Increment(ref skippedOperations);
                    return Task.FromResult(items as List<CarouselItem> ?? items.ToList());
                }

                return sorting.Run(items, cancellationToken);
            }

            private bool tryTakeSkip()
            {
                while (true)
                {
                    int remaining = Volatile.Read(ref operationsToSkip);

                    if (remaining == 0)
                        return false;

                    if (Interlocked.CompareExchange(ref operationsToSkip, remaining - 1, remaining) == remaining)
                        return true;
                }
            }
        }
    }
}
