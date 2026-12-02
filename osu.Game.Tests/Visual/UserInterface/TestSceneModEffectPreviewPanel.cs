// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions.ObjectExtensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Testing;
using osu.Game.Beatmaps;
using osu.Game.Beatmaps.Drawables;
using osu.Game.Overlays;
using osu.Game.Overlays.Mods;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Difficulty;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Tests.Beatmaps;

namespace osu.Game.Tests.Visual.UserInterface
{
    [TestFixture]
    public partial class TestSceneModEffectPreviewPanel : OsuTestScene
    {
        [Cached(typeof(BeatmapDifficultyCache))]
        private TestBeatmapDifficultyCache difficultyCache = new TestBeatmapDifficultyCache();

        [Cached]
        private OverlayColourProvider colourProvider = new OverlayColourProvider(OverlayColourScheme.Aquamarine);

        private Container content = null!;
        protected override Container<Drawable> Content => content;

        private BeatmapAttributesDisplay panel = null!;

        [BackgroundDependencyLoader]
        private void load()
        {
            base.Content.AddRange(new Drawable[]
            {
                difficultyCache,
                content = new Container
                {
                    RelativeSizeAxes = Axes.Both
                }
            });
        }

        [Test]
        public void TestDisplay()
        {
            OsuModDifficultyAdjust difficultyAdjust = new OsuModDifficultyAdjust();
            OsuModDoubleTime doubleTime = new OsuModDoubleTime();

            AddStep("create display", () => Child = panel = new BeatmapAttributesDisplay
            {
                Anchor = Anchor.Centre,
                Origin = Anchor.Centre,
                Mods = { BindTarget = SelectedMods },
            });

            AddStep("set beatmap", () =>
            {
                var beatmap = new TestBeatmap(new OsuRuleset().RulesetInfo)
                {
                    BeatmapInfo =
                    {
                        BPM = 120
                    }
                };

                Ruleset.Value = beatmap.BeatmapInfo.Ruleset;
                panel.BeatmapInfo.Value = beatmap.BeatmapInfo;
            });

            AddSliderStep("change star rating", 0, 10d, 5, stars =>
            {
                if (panel.IsNotNull())
                    previewStarRating(stars);
            });
            AddStep("preview ridiculously high SR", () => previewStarRating(1234));

            AddStep("add DA to mods", () => SelectedMods.Value = new[] { difficultyAdjust });

            AddSliderStep("change AR", 0, 10f, 5, ar =>
            {
                if (panel.IsNotNull())
                    difficultyAdjust.ApproachRate.Value = ar;
            });
            AddSliderStep("change CS", 0, 10f, 5, cs =>
            {
                if (panel.IsNotNull())
                    difficultyAdjust.CircleSize.Value = cs;
            });
            AddSliderStep("change HP", 0, 10f, 5, hp =>
            {
                if (panel.IsNotNull())
                    difficultyAdjust.DrainRate.Value = hp;
            });
            AddSliderStep("change OD", 0, 10f, 5, od =>
            {
                if (panel.IsNotNull())
                    difficultyAdjust.OverallDifficulty.Value = od;
            });

            AddStep("add DT to mods", () => SelectedMods.Value = new Mod[] { difficultyAdjust, doubleTime });
            AddSliderStep("change rate", 1.01d, 2d, 1.5d, rate =>
            {
                if (panel.IsNotNull())
                    doubleTime.SpeedChange.Value = rate;
            });

            AddToggleStep("toggle collapsed", collapsed => panel.Collapsed.Value = collapsed);
        }

        private void previewStarRating(double stars)
        {
            difficultyCache.Difficulty = new StarDifficulty(stars, 0);
            panel.BeatmapInfo.TriggerChange();
        }

        #region Non-storing GetDifficultyAsync override (regression cases)

        private const int completion_timeout_ms = 10000;

        private readonly List<StarDifficulty> displayedDifficulties = new List<StarDifficulty>();
        private readonly List<(IBeatmapInfo beatmap, StarDifficulty difficulty)> trackedDeliveries = new List<(IBeatmapInfo, StarDifficulty)>();
        private readonly List<BeatmapInfo> changedBeatmaps = new List<BeatmapInfo>();

        public TestSceneModEffectPreviewPanel()
        {
            // Only read by the regression cases below. The original interactive preview doesn't use them.
            difficultyCache.TrackedDifficultyUpdated += (beatmap, difficulty) => trackedDeliveries.Add((beatmap, difficulty));
            difficultyCache.DifficultiesChanged += beatmaps => changedBeatmaps.AddRange(beatmaps);
        }

        private StarRatingDisplay starRatingDisplay => panel.ChildrenOfType<StarRatingDisplay>().Single();

        private IEnumerable<double> deliveriesFor(BeatmapInfo beatmap) => trackedDeliveries.Where(d => ReferenceEquals(d.beatmap, beatmap)).Select(d => d.difficulty.Stars);

        private static BeatmapInfo createPreviewBeatmap(double stars)
        {
            var beatmap = new TestBeatmap(new OsuRuleset().RulesetInfo).BeatmapInfo;
            beatmap.StarRating = stars;
            return beatmap;
        }

        private void createPreviewPanel()
        {
            AddStep("reset preview cache", () =>
            {
                difficultyCache.HoldRequests = false;
                difficultyCache.ReleaseHeldRequests();
                difficultyCache.Difficulty = null;

                displayedDifficulties.Clear();
                trackedDeliveries.Clear();
                changedBeatmaps.Clear();

                SelectedMods.Value = Array.Empty<Mod>();
                Ruleset.Value = new OsuRuleset().RulesetInfo;
            });

            AddStep("create display", () => Child = panel = new BeatmapAttributesDisplay
            {
                Anchor = Anchor.Centre,
                Origin = Anchor.Centre,
                Mods = { BindTarget = SelectedMods },
            });

            AddUntilStep("display loaded", () => panel.IsLoaded);
            AddStep("record displayed difficulties", () => starRatingDisplay.Current.BindValueChanged(d => displayedDifficulties.Add(d.NewValue)));
            waitForCacheIdle();
        }

        private void holdRequestsChoosing(double stars) => AddStep($"hold requests choosing {stars}", () =>
        {
            difficultyCache.Difficulty = new StarDifficulty(stars, 0);
            difficultyCache.HoldRequests = true;
        });

        private void waitForCacheIdle() => AddUntilStep("cache scheduler idle", () => !difficultyCache.SchedulerHasPendingTasks);

        /// <summary>
        /// Releases a held request on the update thread, and waits until its completion is queued for delivery, without letting it run.
        /// The cache scheduler must be idle beforehand. The override stores nothing, so the completion is the only work which can be queued.
        /// </summary>
        private static void releaseAndWaitUntilCompletionQueued(TestBeatmapDifficultyCache cache, HeldPreviewRequest request)
        {
            Assert.That(cache.SchedulerHasPendingTasks, Is.False, "cache scheduler idle before release");
            request.Release();
            Assert.That(SpinWait.SpinUntil(() => cache.SchedulerHasPendingTasks, completion_timeout_ms), Is.True, "completion queued");
        }

        [Test]
        public void TestNonStoringOverrideDeliversReturnedDifficultyAndAttributes()
        {
            var beatmap = createPreviewBeatmap(3.21);
            var attributes = new DifficultyAttributes { StarRating = 6.42, MaxCombo = 100 };
            var performance = new PerformanceAttributes { Total = 321 };

            createPreviewPanel();
            AddStep("choose difficulty", () => difficultyCache.Difficulty = new StarDifficulty(attributes, performance));
            AddStep("set beatmap", () => panel.BeatmapInfo.Value = beatmap);

            AddUntilStep("delivered once", () => deliveriesFor(beatmap).Count(), () => Is.EqualTo(1));
            waitForCacheIdle();

            AddAssert("returned difficulty delivered", () => deliveriesFor(beatmap).Single(), () => Is.EqualTo(6.42));
            AddAssert("display shows it", () => starRatingDisplay.Current.Value.Stars, () => Is.EqualTo(6.42));
            AddAssert("display has the returned attributes", () => starRatingDisplay.Current.Value.DifficultyAttributes, () => Is.SameAs(attributes));
            AddAssert("and performance attributes", () => starRatingDisplay.Current.Value.PerformanceAttributes, () => Is.SameAs(performance));
            AddAssert("only the returned difficulty was displayed", () => displayedDifficulties.Select(d => d.Stars), () => Is.EqualTo(new[] { 6.42 }));
            AddAssert("nothing stored by the override", () => difficultyCache.GetExistingDifficulty(beatmap, Ruleset.Value, SelectedMods.Value), () => Is.Null);
            AddAssert("no stored-difficulty notification", () => changedBeatmaps, () => Is.Empty);
        }

        [TestCase(false)]
        [TestCase(true)]
        public void TestUnrelatedInvalidationKeepsNonStoredResult(bool afterCompletionQueued)
        {
            var beatmap = createPreviewBeatmap(3.21);
            var unrelated = createPreviewBeatmap(4.56);

            createPreviewPanel();
            holdRequestsChoosing(6.42);
            AddStep("set beatmap", () => panel.BeatmapInfo.Value = beatmap);
            AddUntilStep("request held", () => difficultyCache.HeldRequestsFor(beatmap).Length, () => Is.EqualTo(1));

            // The value is captured when the request is made, so a later choice must not be what's delivered.
            AddStep("choose another difficulty for later requests", () => difficultyCache.Difficulty = new StarDifficulty(9.87, 0));
            waitForCacheIdle();

            if (afterCompletionQueued)
            {
                AddStep("release, then invalidate an unrelated beatmap before delivery", () =>
                {
                    releaseAndWaitUntilCompletionQueued(difficultyCache, difficultyCache.HeldRequestsFor(beatmap).Single());
                    Assert.That(deliveriesFor(beatmap), Is.Empty, "not delivered yet");
                    difficultyCache.Invalidate(unrelated, unrelated);
                });
            }
            else
            {
                AddStep("invalidate an unrelated beatmap", () => difficultyCache.Invalidate(unrelated, unrelated));
                AddStep("release", () => difficultyCache.HeldRequestsFor(beatmap).Single().Release());
            }

            AddUntilStep("delivered", () => deliveriesFor(beatmap).Count(), () => Is.EqualTo(1));
            waitForCacheIdle();

            AddAssert("returned difficulty delivered", () => deliveriesFor(beatmap).Single(), () => Is.EqualTo(6.42));
            AddAssert("only it was displayed", () => displayedDifficulties.Select(d => d.Stars), () => Is.EqualTo(new[] { 6.42 }));
            AddAssert("no further request", () => difficultyCache.HeldRequestsFor(beatmap).Length, () => Is.EqualTo(1));
        }

        [TestCase(true)]
        [TestCase(false)]
        public void TestRelevantInvalidationDoesNotResurrectNonStoredResult(bool afterCompletionQueued)
        {
            var beatmap = createPreviewBeatmap(3.21);
            IBindable<StarDifficulty> newBindable = null!;
            int tasksRunBeforeRelease = 0;

            createPreviewPanel();
            holdRequestsChoosing(7.77);
            AddStep("set beatmap", () => panel.BeatmapInfo.Value = beatmap);
            AddUntilStep("request held", () => difficultyCache.HeldRequestsFor(beatmap).Length, () => Is.EqualTo(1));

            AddStep("choose difficulty for the refresh", () => difficultyCache.Difficulty = new StarDifficulty(8.88, 0));
            waitForCacheIdle();

            if (afterCompletionQueued)
            {
                AddStep("release, then invalidate the beatmap before delivery", () =>
                {
                    releaseAndWaitUntilCompletionQueued(difficultyCache, difficultyCache.HeldRequestsFor(beatmap).Single());
                    Assert.That(deliveriesFor(beatmap), Is.Empty, "not delivered yet");
                    difficultyCache.Invalidate(beatmap, beatmap);
                });

                AddUntilStep("delivered before the refresh", () => deliveriesFor(beatmap).Count(), () => Is.EqualTo(1));
                AddAssert("effective fallback delivered, not the removed result", () => deliveriesFor(beatmap).Single(), () => Is.EqualTo(3.21));
                AddUntilStep("refresh requested", () => difficultyCache.HeldRequestsFor(beatmap).Length, () => Is.EqualTo(2));
            }
            else
            {
                AddStep("invalidate the beatmap before completion", () => difficultyCache.Invalidate(beatmap, beatmap));
                AddUntilStep("refresh requested", () => difficultyCache.HeldRequestsFor(beatmap).Length, () => Is.EqualTo(2));
                waitForCacheIdle();

                AddStep("release the superseded request", () =>
                {
                    tasksRunBeforeRelease = difficultyCache.SchedulerTasksRun;
                    difficultyCache.HeldRequestsFor(beatmap)[0].Release();
                });

                // With nothing else scheduled, the next task the cache runs is the superseded request's completion.
                AddUntilStep("superseded completion ran", () => difficultyCache.SchedulerTasksRun > tasksRunBeforeRelease && !difficultyCache.SchedulerHasPendingTasks);
                AddAssert("superseded completion not delivered", () => deliveriesFor(beatmap), () => Is.Empty);
            }

            AddAssert("removed result never displayed", () => displayedDifficulties.Select(d => d.Stars), () => Does.Not.Contain(7.77));

            AddStep("release the refresh", () => difficultyCache.HeldRequestsFor(beatmap)[1].Release());
            AddUntilStep("refresh delivered", () => deliveriesFor(beatmap).LastOrDefault(), () => Is.EqualTo(8.88));
            waitForCacheIdle();

            AddAssert("display shows the refreshed difficulty", () => starRatingDisplay.Current.Value.Stars, () => Is.EqualTo(8.88));
            AddAssert("removed result never delivered", () => deliveriesFor(beatmap), () => Does.Not.Contain(7.77));
            AddAssert("removed result never displayed", () => displayedDifficulties.Select(d => d.Stars), () => Does.Not.Contain(7.77));

            AddStep("create a new bindable after the invalidation", () =>
            {
                difficultyCache.HoldRequests = false;
                difficultyCache.Difficulty = new StarDifficulty(9.99, 0);
                newBindable = difficultyCache.GetBindableDifficulty(beatmap);
            });
            AddUntilStep("new bindable delivered normally", () => newBindable.Value.Stars, () => Is.EqualTo(9.99));
        }

        [Test]
        public void TestSameKeyPublicationTakesPrecedenceOverReturnedResult()
        {
            var beatmap = createPreviewBeatmap(3.21);
            var publishedAttributes = new DifficultyAttributes { StarRating = 5.55 };
            var publishedPerformance = new PerformanceAttributes { Total = 555 };

            createPreviewPanel();
            holdRequestsChoosing(6.42);
            AddStep("set beatmap", () => panel.BeatmapInfo.Value = beatmap);
            AddUntilStep("request held", () => difficultyCache.HeldRequestsFor(beatmap).Length, () => Is.EqualTo(1));
            waitForCacheIdle();

            AddStep("another caller stores the same key, then the request completes", () =>
            {
                var store = difficultyCache.StoreThroughBaseCache(beatmap, Ruleset.Value, SelectedMods.Value, new StarDifficulty(publishedAttributes, publishedPerformance));
                Assert.That(store.IsCompletedSuccessfully, Is.True, "stored through the base cache");

                difficultyCache.HeldRequestsFor(beatmap).Single().Release();
            });

            AddUntilStep("delivered", () => deliveriesFor(beatmap).Count(), () => Is.EqualTo(1));
            waitForCacheIdle();

            AddAssert("publication delivered instead of the returned value", () => deliveriesFor(beatmap).Single(), () => Is.EqualTo(5.55));
            AddAssert("display has the publication's attributes", () => starRatingDisplay.Current.Value.DifficultyAttributes, () => Is.SameAs(publishedAttributes));
            AddAssert("returned value never displayed", () => displayedDifficulties.Select(d => d.Stars), () => Does.Not.Contain(6.42));
        }

        #endregion

        private partial class TestBeatmapDifficultyCache : BeatmapDifficultyCache
        {
            public StarDifficulty? Difficulty { get; set; }

            /// <summary>
            /// When set, each request captures <see cref="Difficulty"/> when it's made, and returns it (still without storing it) once released.
            /// </summary>
            public bool HoldRequests { get; set; }

            private readonly object heldRequestsLock = new object();
            private readonly List<HeldPreviewRequest> heldRequests = new List<HeldPreviewRequest>();

            private StarDifficulty? valueToStore;

            public override Task<StarDifficulty?> GetDifficultyAsync(IBeatmapInfo beatmapInfo, IRulesetInfo? rulesetInfo = null, IEnumerable<Mod>? mods = null,
                                                                     CancellationToken cancellationToken = default, int computationDelay = 0)
            {
                if (!HoldRequests)
                    return Task.FromResult(Difficulty);

                var request = new HeldPreviewRequest(beatmapInfo, Difficulty);

                lock (heldRequestsLock)
                    heldRequests.Add(request);

                return request.Completion.Task;
            }

            /// <summary>
            /// The requests held for a beatmap, in the order they were made.
            /// </summary>
            public HeldPreviewRequest[] HeldRequestsFor(IBeatmapInfo beatmap)
            {
                lock (heldRequestsLock)
                    return heldRequests.Where(r => ReferenceEquals(r.Beatmap, beatmap)).ToArray();
            }

            public void ReleaseHeldRequests()
            {
                HeldPreviewRequest[] requests;

                lock (heldRequestsLock)
                {
                    requests = heldRequests.ToArray();
                    heldRequests.Clear();
                }

                foreach (var request in requests)
                    request.Release();
            }

            /// <summary>
            /// Stores a value through the base cache's actual storage path, as another caller computing the same key would.
            /// Not used by the default (non-storing) override path.
            /// </summary>
            public Task<StarDifficulty?> StoreThroughBaseCache(BeatmapInfo beatmap, IRulesetInfo ruleset, IEnumerable<Mod> mods, StarDifficulty value)
            {
                valueToStore = value;
                return base.GetDifficultyAsync(beatmap, ruleset, mods);
            }

            protected override Task<StarDifficulty?> ComputeValueAsync(DifficultyCacheLookup lookup, CancellationToken token = default)
                => Task.FromResult(valueToStore);

            public bool SchedulerHasPendingTasks => Scheduler.HasPendingTasks;

            public int SchedulerTasksRun => Scheduler.TotalTasksRun;
        }

        private class HeldPreviewRequest
        {
            public readonly IBeatmapInfo Beatmap;
            public readonly StarDifficulty? Chosen;
            public readonly TaskCompletionSource<StarDifficulty?> Completion = new TaskCompletionSource<StarDifficulty?>(TaskCreationOptions.RunContinuationsAsynchronously);

            public HeldPreviewRequest(IBeatmapInfo beatmap, StarDifficulty? chosen)
            {
                Beatmap = beatmap;
                Chosen = chosen;
            }

            public void Release() => Completion.TrySetResult(Chosen);
        }
    }
}
