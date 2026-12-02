// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Extensions.IEnumerableExtensions;
using osu.Game.Beatmaps;
using osu.Game.Collections;
using osu.Game.Graphics.Carousel;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Rulesets.Taiko;
using osu.Game.Scoring;
using osu.Game.Screens.Select;
using osu.Game.Screens.Select.Filter;
using osu.Game.Tests.Beatmaps;
using osu.Game.Tests.Resources;

namespace osu.Game.Tests.Visual.SongSelect
{
    [TestFixture]
    public partial class BeatmapCarouselFilterSortingTest
    {
        [Test]
        public async Task TestSorting()
        {
            List<BeatmapSetInfo> beatmapSets = new List<BeatmapSetInfo>();

            const string zzz_lowercase = "zzzzz";
            const string zzz_uppercase = "ZZZZZ";
            const int diff_count = 5;

            for (int i = 0; i < 20; i++)
            {
                var set = TestResources.CreateTestBeatmapSetInfo(diff_count);

                if (i == 4)
                    set.Beatmaps.ForEach(b => b.Metadata.Artist = zzz_uppercase);

                if (i == 8)
                    set.Beatmaps.ForEach(b => b.Metadata.Artist = zzz_lowercase);

                if (i == 12)
                    set.Beatmaps.ForEach(b => b.Metadata.Author.Username = zzz_uppercase);

                if (i == 16)
                    set.Beatmaps.ForEach(b => b.Metadata.Author.Username = zzz_lowercase);

                beatmapSets.Add(set);
            }

            var results = await runSorting(SortMode.Author, beatmapSets);

            Assert.That(results.Last().Metadata.Author.Username, Is.EqualTo(zzz_uppercase));
            Assert.That(results.SkipLast(diff_count).Last().Metadata.Author.Username, Is.EqualTo(zzz_lowercase));

            results = await runSorting(SortMode.Artist, beatmapSets);

            Assert.That(results.Last().Metadata.Artist, Is.EqualTo(zzz_uppercase));
            Assert.That(results.SkipLast(diff_count).Last().Metadata.Artist, Is.EqualTo(zzz_lowercase));
        }

        [Test]
        public async Task TestSortingDateSubmitted()
        {
            List<BeatmapSetInfo> beatmapSets = new List<BeatmapSetInfo>();

            const string zzz_string = "zzzzz";

            for (int i = 0; i < 10; i++)
            {
                var set = TestResources.CreateTestBeatmapSetInfo(5);

                // A total of 6 sets have date submitted (4 don't)
                // A total of 5 sets have artist string (3 of which also have date submitted)

                if (i >= 2 && i < 8) // i = 2, 3, 4, 5, 6, 7 have submitted date
                    set.DateSubmitted = DateTimeOffset.Now.AddMinutes(i);
                if (i < 5) // i = 0, 1, 2, 3, 4 have matching string
                    set.Beatmaps.ForEach(b => b.Metadata.Artist = zzz_string);

                set.Beatmaps.ForEach(b => b.Metadata.Title = $"submitted: {set.DateSubmitted}");

                beatmapSets.Add(set);
            }

            var results = await runSorting(SortMode.DateSubmitted, beatmapSets);

            Assert.That(results.Count(), Is.EqualTo(50));

            Assert.That(results.Reverse().TakeWhile(b => b.BeatmapSet!.DateSubmitted == null).Count(), Is.EqualTo(20), () => "missing dates should be at the end");
            Assert.That(results.TakeWhile(b => b.BeatmapSet!.DateSubmitted != null).Count(), Is.EqualTo(30), () => "non-missing dates should be at the start");
        }

        [Test]
        public async Task TestSortByBpmUsesTitleAsTiebreaker()
        {
            List<BeatmapSetInfo> beatmapSets = [];

            // 2 sets with same BPM but different titles
            const int diff_count = 1;
            {
                var set = TestResources.CreateTestBeatmapSetInfo(diff_count);
                set.DateAdded = new DateTimeOffset(2025, 6, 11, 10, 0, 0, TimeSpan.Zero);
                set.Beatmaps.ForEach(b =>
                {
                    b.ID = Guid.Parse("00000000-0000-0000-0000-000000000000");
                    b.BPM = 175;
                    b.Metadata.Title = "ZZZ";
                });
                beatmapSets.Add(set);
            }
            {
                var set = TestResources.CreateTestBeatmapSetInfo(diff_count);
                set.DateAdded = new DateTimeOffset(2025, 6, 10, 10, 0, 0, TimeSpan.Zero);
                set.Beatmaps.ForEach(b =>
                {
                    b.ID = Guid.Parse("ffffffff-ffff-ffff-ffff-ffffffffffff");
                    b.BPM = 175;
                    b.Metadata.Title = "AAA";
                });
                beatmapSets.Add(set);
            }

            var results = (await runSorting(SortMode.BPM, beatmapSets)).ToList();

            Assert.That(results[0].Metadata.Title, Is.EqualTo("AAA"));
            Assert.That(results[1].Metadata.Title, Is.EqualTo("ZZZ"));
        }

        [Test]
        public async Task TestSortByArtistUsesTitleAsTiebreaker()
        {
            List<BeatmapSetInfo> beatmapSets = new List<BeatmapSetInfo>();

            const int diff_count = 5;

            for (int i = 0; i < 20; i++)
            {
                var set = TestResources.CreateTestBeatmapSetInfo(diff_count);

                if (i == 4)
                {
                    set.Beatmaps.ForEach(b =>
                    {
                        b.Metadata.Artist = "ZZZ";
                        b.Metadata.Title = "AAA";
                    });
                }

                if (i == 8)
                {
                    set.Beatmaps.ForEach(b =>
                    {
                        b.Metadata.Artist = "ZZZ";
                        b.Metadata.Title = "ZZZ";
                    });
                }

                beatmapSets.Add(set);
            }

            var results = await runSorting(SortMode.Artist, beatmapSets);

            Assert.That(() =>
            {
                var lastItem = results.Last();
                return lastItem.Metadata.Artist == "ZZZ" && lastItem.Metadata.Title == "ZZZ";
            });

            Assert.That(() =>
            {
                var secondLastItem = results.SkipLast(diff_count).Last();
                return secondLastItem.Metadata.Artist == "ZZZ" && secondLastItem.Metadata.Title == "AAA";
            });
        }

        /// <summary>
        /// Ensures stability is maintained on different sort modes for items with equal properties.
        /// </summary>
        [Test]
        public async Task TestSortingStabilityDateAdded()
        {
            List<BeatmapSetInfo> beatmapSets = new List<BeatmapSetInfo>();

            for (int i = 0; i < 10; i++)
            {
                var set = TestResources.CreateTestBeatmapSetInfo();

                set.DateAdded = DateTimeOffset.FromUnixTimeSeconds(i);

                // only need to set the first as they are a shared reference.
                var beatmap = set.Beatmaps.First();

                beatmap.Metadata.Artist = "a";
                beatmap.Metadata.Title = "b";

                beatmapSets.Add(set);
            }

            var results = await runSorting(SortMode.Title, beatmapSets);

            Assert.That(results.Select(b => b.BeatmapSet!.DateAdded), Is.Ordered.Descending);

            results = await runSorting(SortMode.Artist, beatmapSets);

            Assert.That(results.Select(b => b.BeatmapSet!.DateAdded), Is.Ordered.Descending);
        }

        [Test]
        public async Task TestSortByDifficultyNomod()
        {
            var set = TestResources.CreateTestBeatmapSetInfo(5);
            set.Beatmaps[0].StarRating = 5.0;
            set.Beatmaps[1].StarRating = 1.0;
            set.Beatmaps[2].StarRating = 4.0;
            set.Beatmaps[3].StarRating = 2.0;
            set.Beatmaps[4].StarRating = 3.0;

            var results = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { set })).ToList();

            Assert.That(results.Select(b => b.StarRating), Is.EqualTo(new[] { 1.0, 2.0, 3.0, 4.0, 5.0 }));
        }

        [Test]
        public async Task TestSortByDifficultyWithModAdjustment()
        {
            var setA = TestResources.CreateTestBeatmapSetInfo(1);
            setA.Beatmaps[0].StarRating = 4.0;

            var setB = TestResources.CreateTestBeatmapSetInfo(1);
            setB.Beatmaps[0].StarRating = 5.0;

            // Nomod: setA (4.0) < setB (5.0)
            var nomodResults = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setB, setA })).ToList();
            Assert.That(nomodResults[0], Is.EqualTo(setA.Beatmaps[0]));
            Assert.That(nomodResults[1], Is.EqualTo(setB.Beatmaps[0]));

            // DoubleTime scales both up (setA ≈ 5.71, setB ≈ 7.32) and preserves ascending order.
            var dtResults = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setB, setA }, new[] { new OsuModDoubleTime() })).ToList();
            Assert.That(dtResults[0], Is.EqualTo(setA.Beatmaps[0]));
            Assert.That(dtResults[1], Is.EqualTo(setB.Beatmaps[0]));
        }

        [Test]
        public async Task TestSortByDifficultyRespectsModDifference()
        {
            var setA = TestResources.CreateTestBeatmapSetInfo(1);
            setA.Beatmaps[0].StarRating = 5.0;
            setA.Beatmaps[0].Difficulty.ApproachRate = 10;

            var setB = TestResources.CreateTestBeatmapSetInfo(1);
            setB.Beatmaps[0].StarRating = 5.2;
            setB.Beatmaps[0].Difficulty.ApproachRate = 5;

            // Nomod: setA (5.0) < setB (5.2)
            var nomodResults = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setB, setA })).ToList();
            Assert.That(nomodResults[0], Is.EqualTo(setA.Beatmaps[0]));
            Assert.That(nomodResults[1], Is.EqualTo(setB.Beatmaps[0]));

            // Easy raises high-AR maps relative to low-AR maps: setA ≈ 5.31, setB ≈ 4.84, so the order flips.
            var ezResults = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setA, setB }, new[] { new OsuModEasy() })).ToList();
            Assert.That(ezResults[0], Is.EqualTo(setB.Beatmaps[0]));
            Assert.That(ezResults[1], Is.EqualTo(setA.Beatmaps[0]));
        }

        [Test]
        public async Task TestSortByDifficultyCompoundMods()
        {
            // DT + HR: HR scales with circle size, so a slightly easier high-CS map overtakes a low-CS map.
            // setA: 4.9 base, CS 9 ≈ 8.96; setB: 5.0 base, CS 2 ≈ 7.48.
            var setA = TestResources.CreateTestBeatmapSetInfo(1);
            setA.Beatmaps[0].StarRating = 4.9;
            setA.Beatmaps[0].Difficulty.CircleSize = 9;

            var setB = TestResources.CreateTestBeatmapSetInfo(1);
            setB.Beatmaps[0].StarRating = 5.0;
            setB.Beatmaps[0].Difficulty.CircleSize = 2;

            var modsDtHr = new Mod[] { new OsuModDoubleTime(), new OsuModHardRock() };
            var resultsDtHr = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setA, setB }, modsDtHr)).ToList();
            Assert.That(resultsDtHr[0], Is.EqualTo(setB.Beatmaps[0]));
            Assert.That(resultsDtHr[1], Is.EqualTo(setA.Beatmaps[0]));

            // EZ + HT: EZ keeps more difficulty on high-AR maps, so a high-AR map overtakes a harder low-AR map.
            // setC: 4.0 base, AR 10 ≈ 3.75; setD: 4.5 base, AR 5 ≈ 3.37.
            var setC = TestResources.CreateTestBeatmapSetInfo(1);
            setC.Beatmaps[0].StarRating = 4.0;
            setC.Beatmaps[0].Difficulty.ApproachRate = 10;

            var setD = TestResources.CreateTestBeatmapSetInfo(1);
            setD.Beatmaps[0].StarRating = 4.5;
            setD.Beatmaps[0].Difficulty.ApproachRate = 5;

            var modsEzHt = new Mod[] { new OsuModEasy(), new OsuModHalfTime() };
            var resultsEzHt = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setC, setD }, modsEzHt)).ToList();
            Assert.That(resultsEzHt[0], Is.EqualTo(setD.Beatmaps[0]));
            Assert.That(resultsEzHt[1], Is.EqualTo(setC.Beatmaps[0]));
        }

        [Test]
        public async Task TestSortByDifficultyNonDifficultyModsPreserveBaseOrder()
        {
            var setA = TestResources.CreateTestBeatmapSetInfo(1);
            setA.Beatmaps[0].StarRating = 3.0;

            var setB = TestResources.CreateTestBeatmapSetInfo(1);
            setB.Beatmaps[0].StarRating = 4.0;

            var setC = TestResources.CreateTestBeatmapSetInfo(1);
            setC.Beatmaps[0].StarRating = 5.0;

            var nonDifficultyMods = new Mod[] { new OsuModNoFail(), new OsuModSpunOut(), new OsuModAutoplay() };
            var results = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setC, setA, setB }, nonDifficultyMods)).ToList();
            Assert.That(results[0], Is.EqualTo(setA.Beatmaps[0]));
            Assert.That(results[1], Is.EqualTo(setB.Beatmaps[0]));
            Assert.That(results[2], Is.EqualTo(setC.Beatmaps[0]));
        }

        [Test]
        public async Task TestSortByDifficultyZeroStarsHandledGracefully()
        {
            var setZero = TestResources.CreateTestBeatmapSetInfo(1);
            setZero.Beatmaps[0].StarRating = 0.0;

            var setNormal = TestResources.CreateTestBeatmapSetInfo(1);
            setNormal.Beatmaps[0].StarRating = 3.5;

            var results = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setNormal, setZero }, new[] { new OsuModDoubleTime() })).ToList();
            Assert.That(results[0], Is.EqualTo(setZero.Beatmaps[0]));
            Assert.That(results[1], Is.EqualTo(setNormal.Beatmaps[0]));
        }

        [Test]
        public async Task TestSortByDifficultyExactCachedOverrulesApproximation()
        {
            var setA = TestResources.CreateTestBeatmapSetInfo(1);
            setA.Beatmaps[0].StarRating = 4.0;

            var setB = TestResources.CreateTestBeatmapSetInfo(1);
            setB.Beatmaps[0].StarRating = 5.0;

            var mods = new[] { new OsuModDoubleTime() };

            // Under approximation alone, setA (≈ 5.71) would sort before setB (≈ 7.32).
            // Only setA is pre-populated in the cache, with an exact value of 8.0, so it should sort after setB.
            var cache = new TestBeatmapDifficultyCache
            {
                PresetDifficulty = _ => new StarDifficulty(8.0, 0)
            };

            await cache.GetDifficultyAsync(setA.Beatmaps[0], null, mods);

            var results = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setA, setB }, mods, cache)).ToList();
            Assert.That(results[0], Is.EqualTo(setB.Beatmaps[0]));
            Assert.That(results[1], Is.EqualTo(setA.Beatmaps[0]));
        }

        [TestCaseSource(typeof(TestSceneBeatmapDifficultyCache), nameof(TestSceneBeatmapDifficultyCache.DIFFICULTY_MODS_WITHOUT_DIFFICULTY_INTERFACES))]
        public async Task TestSortByDifficultyUsesExactCachedValueForMod(Mod mod)
        {
            var setA = TestResources.CreateTestBeatmapSetInfo(1);
            setA.Beatmaps[0].StarRating = 4.0;

            var setB = TestResources.CreateTestBeatmapSetInfo(1);
            setB.Beatmaps[0].StarRating = 5.0;

            var mods = new[] { mod };

            // Without a cached value setA sorts before setB, as the approximation keeps the base star rating for this mod.
            // Only setA is pre-populated in the cache, with an exact value of 8.0, so it should sort after setB.
            var cache = new TestBeatmapDifficultyCache
            {
                PresetDifficulty = _ => new StarDifficulty(8.0, 0)
            };

            await cache.GetDifficultyAsync(setA.Beatmaps[0], null, mods);

            var results = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setA, setB }, mods, cache)).ToList();
            Assert.That(results[0], Is.EqualTo(setB.Beatmaps[0]));
            Assert.That(results[1], Is.EqualTo(setA.Beatmaps[0]));
        }

        [Test]
        public async Task TestLastEffectiveStarRatingsHoldSortedStarRatings()
        {
            var setA = TestResources.CreateTestBeatmapSetInfo(1);
            setA.Beatmaps[0].StarRating = 4.0;

            var setB = TestResources.CreateTestBeatmapSetInfo(1);
            setB.Beatmaps[0].StarRating = 5.0;

            var mods = new[] { new OsuModDoubleTime() };

            // Only the first beatmap has an exact star rating cached, so the second is sorted by an approximation.
            var cache = new TestBeatmapDifficultyCache
            {
                PresetDifficulty = _ => new StarDifficulty(8.0, 0)
            };

            await cache.GetDifficultyAsync(setA.Beatmaps[0], null, mods);

            var sorter = new BeatmapCarouselFilterSorting(() => new FilterCriteria { Sort = SortMode.Difficulty, Mods = mods })
            {
                DifficultyCache = cache
            };

            await sorter.Run(new[] { setA, setB }.SelectMany(s => s.Beatmaps).Select(b => new CarouselItem(b)), CancellationToken.None);

            Assert.That(sorter.LastEffectiveStarRatings[setA.Beatmaps[0]], Is.EqualTo(8.0));
            Assert.That(sorter.LastEffectiveStarRatings[setB.Beatmaps[0]], Is.EqualTo(StarRatingApproximator.Approximate(setB.Beatmaps[0], null, mods)));
        }

        [Test]
        public async Task TestSortByDifficultyTiedEffectiveStarsFallsBackToBaseStars()
        {
            var setA = TestResources.CreateTestBeatmapSetInfo(1);
            setA.Beatmaps[0].StarRating = 4.2;
            setA.Beatmaps[0].Metadata.Title = "ZZZ";

            var setB = TestResources.CreateTestBeatmapSetInfo(1);
            setB.Beatmaps[0].StarRating = 4.5;
            setB.Beatmaps[0].Metadata.Title = "AAA";

            var mods = new[] { new OsuModDoubleTime() };

            // Both beatmaps have the same exact cached effective rating, so base star rating must break the tie
            // (ahead of the title fallback, which would otherwise put setB first).
            var cache = new TestBeatmapDifficultyCache
            {
                PresetDifficulty = _ => new StarDifficulty(5.0, 0)
            };

            await cache.GetDifficultyAsync(setA.Beatmaps[0], null, mods);
            await cache.GetDifficultyAsync(setB.Beatmaps[0], null, mods);

            var results = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setB, setA }, mods, cache)).ToList();
            Assert.That(results[0], Is.EqualTo(setA.Beatmaps[0]));
            Assert.That(results[1], Is.EqualTo(setB.Beatmaps[0]));
        }

        [Test]
        public async Task TestSortByDifficultyTiedStarsFallsBackToTitle()
        {
            var setZzz = TestResources.CreateTestBeatmapSetInfo(1);
            setZzz.Beatmaps[0].StarRating = 5.0;
            setZzz.Beatmaps[0].Metadata.Title = "ZZZ";

            var setAaa = TestResources.CreateTestBeatmapSetInfo(1);
            setAaa.Beatmaps[0].StarRating = 5.0;
            setAaa.Beatmaps[0].Metadata.Title = "AAA";

            // When stars tie, Title alphabetical order breaks the tie
            var results = (await runSorting(SortMode.Difficulty, new List<BeatmapSetInfo> { setZzz, setAaa })).ToList();
            Assert.That(results[0], Is.EqualTo(setAaa.Beatmaps[0]));
            Assert.That(results[1], Is.EqualTo(setZzz.Beatmaps[0]));
        }

        [Test]
        public async Task TestWithinSetOrderWithModAdjustment()
        {
            var set = TestResources.CreateTestBeatmapSetInfo(2);
            var easier = set.Beatmaps[0];
            var harder = set.Beatmaps[1];

            easier.StarRating = 4.95;
            easier.Difficulty.CircleSize = 7;
            harder.StarRating = 5.0;
            harder.Difficulty.CircleSize = 4;

            var nomodResults = (await runSorting(SortMode.Title, new List<BeatmapSetInfo> { set })).ToList();
            Assert.That(nomodResults[0], Is.EqualTo(easier));
            Assert.That(nomodResults[1], Is.EqualTo(harder));

            // Hard rock scales higher circle sizes more, so the nomod-easier difficulty (≈ 5.49) overtakes the other (≈ 5.45).
            var hrResults = (await runSorting(SortMode.Title, new List<BeatmapSetInfo> { set }, new[] { new OsuModHardRock() })).ToList();
            Assert.That(hrResults[0], Is.EqualTo(harder));
            Assert.That(hrResults[1], Is.EqualTo(easier));
        }

        [Test]
        public async Task TestWithinSetOrderExactCachedOverrulesApproximation()
        {
            var set = TestResources.CreateTestBeatmapSetInfo(2);
            set.Beatmaps[0].StarRating = 4.0;
            set.Beatmaps[1].StarRating = 5.0;

            var mods = new[] { new OsuModDoubleTime() };

            // Only the first difficulty is pre-populated in the cache, with an exact value of 8.0, so it should sort last.
            var cache = new TestBeatmapDifficultyCache
            {
                PresetDifficulty = _ => new StarDifficulty(8.0, 0)
            };

            await cache.GetDifficultyAsync(set.Beatmaps[0], null, mods);

            var results = (await runSorting(SortMode.Title, new List<BeatmapSetInfo> { set }, mods, cache)).ToList();
            Assert.That(results[0], Is.EqualTo(set.Beatmaps[1]));
            Assert.That(results[1], Is.EqualTo(set.Beatmaps[0]));
        }

        [Test]
        public async Task TestWithinSetOrderTiedEffectiveStarsFallsBackToBaseStars()
        {
            var set = TestResources.CreateTestBeatmapSetInfo(2);
            set.Beatmaps[0].StarRating = 4.5;
            set.Beatmaps[1].StarRating = 4.2;

            var mods = new[] { new OsuModDoubleTime() };

            // Both difficulties have the same exact cached effective rating, so base star rating must break the tie.
            var cache = new TestBeatmapDifficultyCache
            {
                PresetDifficulty = _ => new StarDifficulty(5.0, 0)
            };

            await cache.GetDifficultyAsync(set.Beatmaps[0], null, mods);
            await cache.GetDifficultyAsync(set.Beatmaps[1], null, mods);

            var results = (await runSorting(SortMode.Title, new List<BeatmapSetInfo> { set }, mods, cache)).ToList();
            Assert.That(results[0], Is.EqualTo(set.Beatmaps[1]));
            Assert.That(results[1], Is.EqualTo(set.Beatmaps[0]));
        }

        [Test]
        public async Task TestWithinSetOrderGroupsByRulesetFirst()
        {
            var set = TestResources.CreateTestBeatmapSetInfo(2, new[] { new TaikoRuleset().RulesetInfo, new OsuRuleset().RulesetInfo });
            set.Beatmaps[0].StarRating = 3.0;
            set.Beatmaps[1].StarRating = 5.0;

            // Ruleset takes precedence over star rating within a set.
            var results = (await runSorting(SortMode.Title, new List<BeatmapSetInfo> { set }, new[] { new OsuModDoubleTime() })).ToList();
            Assert.That(results[0].Ruleset.ShortName, Is.EqualTo("osu"));
            Assert.That(results[1].Ruleset.ShortName, Is.EqualTo("taiko"));
        }

        [Test]
        public async Task TestSortByDifficultyTiedDifficultiesInSameSetOrderedById()
        {
            var set = TestResources.CreateTestBeatmapSetInfo(tied_difficulty_count);
            set.Beatmaps.ForEach(b => b.StarRating = 5.0);

            await assertTiedDifficultiesOrderedById(SortMode.Difficulty, set);
        }

        [Test]
        public async Task TestWithinSetOrderTiedDifficultiesOrderedById()
        {
            var set = TestResources.CreateTestBeatmapSetInfo(tied_difficulty_count);
            set.Beatmaps.ForEach(b => b.StarRating = 5.0);

            await assertTiedDifficultiesOrderedById(SortMode.Title, set);
        }

        /// <summary>
        /// The sort is unstable, but only for more than 16 items (below that, it uses a stable insertion sort).
        /// </summary>
        private const int tied_difficulty_count = 24;

        /// <summary>
        /// Sorts difficulties which tie on every other comparison in several input orders, and checks they always end up in the same order.
        /// </summary>
        private static async Task assertTiedDifficultiesOrderedById(SortMode sort, BeatmapSetInfo set)
        {
            var expectedIds = set.Beatmaps.Select(b => b.ID).OrderDescending().ToArray();
            var random = new Random(20261016);

            for (int i = 0; i < 5; i++)
            {
                var shuffled = set.Beatmaps.OrderBy(_ => random.Next()).ToList();
                var results = await runSorting(sort, shuffled);

                Assert.That(results.Select(b => b.ID), Is.EqualTo(expectedIds));
            }
        }

        [TestCase(5.0, true)]
        [TestCase(20.0, false)]
        public async Task TestRefreshStarRatingsRequiresAnActualOrderChange(double correctedStars, bool orderUnchanged)
        {
            var maps = new[] { 3.0, 6.0, 9.0 }.Select(stars =>
            {
                var b = TestResources.CreateTestBeatmapSetInfo(1).Beatmaps[0];
                b.StarRating = stars;
                return b;
            }).ToArray();
            var mods = new Mod[] { new OsuModDoubleTime() };
            var cache = new TestBeatmapDifficultyCache { PresetDifficulty = _ => new StarDifficulty(correctedStars, 0) };
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Mods = mods };
            var sorter = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = cache };
            var result = await sorter.Run(maps.Select(b => new CarouselItem(b)), CancellationToken.None);
            double previousStars = sorter.LastEffectiveStarRatings[maps[0]];
            await cache.GetDifficultyAsync(maps[0], null, mods);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.EqualTo(orderUnchanged));
            Assert.That(result.Select(i => i.Model), Is.EqualTo(maps));
            Assert.That(sorter.TryGetLatestSortedStarRating(maps[0], out double latestStars), Is.True);
            Assert.That(latestStars, Is.EqualTo(orderUnchanged ? correctedStars : previousStars));
        }

        [TestCase(GroupMode.Difficulty, false, false)]
        [TestCase(GroupMode.Artist, false, false)]
        [TestCase(GroupMode.None, true, false)]
        [TestCase(GroupMode.None, false, true)]
        public async Task TestRefreshCannotBypassGroupingOrStarFilters(GroupMode group, bool searchStars, bool userStars)
        {
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Group = group };
            if (searchStars) criteria.StarDifficulty.Min = 1;
            if (userStars) criteria.UserStarDifficulty.Max = 9;
            var sorter = new BeatmapCarouselFilterSorting(() => criteria);
            await sorter.Run(TestResources.CreateTestBeatmapSetInfo(2).Beatmaps.Select(b => new CarouselItem(b)), CancellationToken.None);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(Array.Empty<BeatmapInfo>()), Is.False);
        }

        [Test]
        public async Task TestRefreshUsesCriteriaModsNotOtherConsumersCache()
        {
            var maps = TestResources.CreateTestBeatmapSetInfo(2).Beatmaps;
            maps[0].StarRating = 3;
            maps[1].StarRating = 6;
            var mods = new Mod[] { new OsuModDoubleTime() };
            var cache = new TestBeatmapDifficultyCache { PresetDifficulty = _ => new StarDifficulty(50, 0) };
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Mods = mods };
            var sorter = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = cache };
            await sorter.Run(maps.Select(b => new CarouselItem(b)), CancellationToken.None);
            double previousStars = sorter.LastEffectiveStarRatings[maps[0]];
            await cache.GetDifficultyAsync(maps[0], null, new Mod[] { new OsuModHardRock() });
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.True);
            Assert.That(sorter.LastEffectiveStarRatings[maps[0]], Is.EqualTo(previousStars));
        }

        [Test]
        public async Task TestRefreshDecisionMatchesFullSortForBatches()
        {
            var random = new Random(20261117);
            for (int round = 0; round < 30; round++)
            {
                var maps = TestResources.CreateTestBeatmapSetInfo(40).Beatmaps.ToArray();
                for (int i = 0; i < maps.Length; i++) maps[i].StarRating = 1 + i * 0.2;
                var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModDoubleTime() } };
                var cache = new TestBeatmapDifficultyCache
                {
                    PresetDifficulty = lookup => new StarDifficulty(round % 2 == 0
                        ? StarRatingApproximator.Approximate(lookup.BeatmapInfo, null, criteria.Mods) + 0.01
                        : random.NextDouble() * 14, 0)
                };
                var sorter = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = cache };
                var before = await sorter.Run(maps.Select(b => new CarouselItem(b)), CancellationToken.None);
                var changed = maps.Where((_, i) => i % 4 == 0).ToArray();
                foreach (var map in changed) await cache.GetDifficultyAsync(map, null, criteria.Mods);
                bool unchanged = sorter.TryRefreshStarRatingsWithoutResort(changed);
                var verifier = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = cache };
                var after = await verifier.Run(maps.Select(b => new CarouselItem(b)), CancellationToken.None);
                Assert.That(unchanged, Is.EqualTo(before.Select(i => i.Model).SequenceEqual(after.Select(i => i.Model))), $"round {round}");
            }
        }

        [Test]
        public async Task TestRefreshRejectsAnUnsortedCriteriaGeneration()
        {
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty };
            var sorter = new BeatmapCarouselFilterSorting(() => criteria);
            await sorter.Run(TestResources.CreateTestBeatmapSetInfo(2).Beatmaps.Select(b => new CarouselItem(b)), CancellationToken.None);
            criteria = new FilterCriteria { Sort = SortMode.Difficulty };
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(Array.Empty<BeatmapInfo>()), Is.False);
        }

        [Test]
        public async Task TestRefreshPreservesSnapshotAndChecksPreviouslyCorrectedNeighbours()
        {
            var maps = TestResources.CreateTestBeatmapSetInfo(3).Beatmaps.ToArray();
            for (int i = 0; i < maps.Length; i++) maps[i].StarRating = 3 + 3 * i;
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModDoubleTime() } };
            double exact = 8;
            var cache = new TestBeatmapDifficultyCache { PresetDifficulty = _ => new StarDifficulty(exact, 0) };
            var sorter = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = cache };
            await sorter.Run(maps.Select(b => new CarouselItem(b)), CancellationToken.None);
            var snapshot = sorter.LastEffectiveStarRatings;
            double original = snapshot[maps[0]];
            await cache.GetDifficultyAsync(maps[0], null, criteria.Mods);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.True);
            Assert.That(snapshot[maps[0]], Is.EqualTo(original));
            exact = 7;
            await cache.GetDifficultyAsync(maps[1], null, criteria.Mods);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[1] }), Is.False);
        }

        [Test]
        public async Task TestRefreshDiscardsRemovedMapsAndOldCorrectionsAfterSort()
        {
            var maps = TestResources.CreateTestBeatmapSetInfo(3).Beatmaps.ToArray();
            for (int i = 0; i < maps.Length; i++) maps[i].StarRating = 3 + 3 * i;
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModDoubleTime() } };
            var cache = new TestBeatmapDifficultyCache { PresetDifficulty = _ => new StarDifficulty(8, 0) };
            var sorter = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = cache };
            await sorter.Run(maps.Select(b => new CarouselItem(b)), CancellationToken.None);
            await cache.GetDifficultyAsync(maps[0], null, criteria.Mods);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.True);
            await sorter.Run(maps.Skip(1).Select(b => new CarouselItem(b)), CancellationToken.None);
            Assert.That(sorter.TryGetLatestSortedStarRating(maps[0], out _), Is.False);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.True);
            Assert.That(sorter.TryGetLatestSortedStarRating(maps[0], out _), Is.False);
        }

        #region Production commit ownership (PublishOnCommit and CommitGeneration)

        private static readonly TimeSpan operation_timeout = TimeSpan.FromSeconds(10);

        [Test]
        public async Task TestPublishOnCommitOnlyMakesCommittedOperationCurrent()
        {
            var maps = createBeatmaps(3, 6, 9);
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModDoubleTime() } };
            var sorter = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = new TestBeatmapDifficultyCache(), PublishOnCommit = true };
            using var operation = new CancellationTokenSource();

            await sorter.Run(createItems(maps), operation.Token);

            Assert.That(sorter.HasCurrentGeneration, Is.False, "a completed operation isn't current before its items are presented");
            Assert.That(sorter.LastEffectiveStarRatings, Is.Empty);
            Assert.That(sorter.TryGetLatestSortedStarRating(maps[0], out _), Is.False);

            Assert.That(sorter.CommitGeneration(operation.Token), Is.True);
            Assert.That(sorter.HasCurrentGeneration, Is.True);
            Assert.That(sorter.CurrentCriteria, Is.SameAs(criteria));
            Assert.That(sorter.LastEffectiveStarRatings.Keys, Is.EquivalentTo(maps));
        }

        [Test]
        public async Task TestLateCancelledOperationCannotReplaceCommittedGeneration()
        {
            var maps = createBeatmaps(3, 6, 9);
            var mods = new Mod[] { new OsuModDoubleTime() };
            var criteriaA = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModHardRock() } };
            var criteriaB = new FilterCriteria { Sort = SortMode.Difficulty, Mods = mods };
            var cache = new TestBeatmapDifficultyCache();

            using var operationAStarted = new ManualResetEventSlim();
            using var releaseOperationA = new ManualResetEventSlim();
            int holdNextCriteriaRead = 1;
            var currentCriteria = criteriaA;

            // Operation A is held inside its own Run(), after reading its criteria and before its generation exists, so it really finishes late.
            var sorter = new BeatmapCarouselFilterSorting(() =>
            {
                var criteria = currentCriteria;

                if (Interlocked.Exchange(ref holdNextCriteriaRead, 0) == 1)
                {
                    operationAStarted.Set();

                    if (!releaseOperationA.Wait(operation_timeout))
                        throw new TimeoutException("operation A was never released");
                }

                return criteria;
            }) { DifficultyCache = cache, PublishOnCommit = true };

            using var operationA = new CancellationTokenSource();
            using var operationB = new CancellationTokenSource();

            var runA = sorter.Run(createItems(maps), operationA.Token);

            try
            {
                Assert.That(operationAStarted.Wait(operation_timeout), Is.True, "operation A started");

                // A newer operation cancels the previous one before it starts, as the carousel does.
                operationA.Cancel();
                currentCriteria = criteriaB;

                await sorter.Run(createItems(maps), operationB.Token);
                Assert.That(sorter.CommitGeneration(operationB.Token), Is.True);
            }
            finally
            {
                releaseOperationA.Set();
            }

            var committed = sorter.LastEffectiveStarRatings.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            bool operationACancelled = false;

            try
            {
                await runA;
            }
            catch (OperationCanceledException)
            {
                operationACancelled = true;
            }

            Assert.That(operationACancelled, Is.True, "late operation A ended cancelled");
            Assert.That(sorter.HasCurrentGeneration, Is.True);
            Assert.That(sorter.CurrentCriteria, Is.SameAs(criteriaB), "late A didn't replace B's committed generation");
            Assert.That(sorter.LastEffectiveStarRatings, Is.EquivalentTo(committed));

            // Later corrections for B's own key are still checked against B's generation.
            cache.PresetDifficulty = _ => new StarDifficulty(committed[maps[0]] + 0.5, 0);
            await cache.GetDifficultyAsync(maps[0], null, mods);

            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.True, "an order-keeping correction is absorbed");
            Assert.That(sorter.TryGetLatestSortedStarRating(maps[0], out double refreshed), Is.True);
            Assert.That(refreshed, Is.EqualTo(committed[maps[0]] + 0.5));

            cache.PresetDifficulty = _ => new StarDifficulty(50, 0);
            cache.Invalidate(maps[0], maps[0]);
            await cache.GetDifficultyAsync(maps[0], null, mods);

            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.False, "a correction crossing a neighbour needs a full sort");
        }

        [Test]
        public async Task TestSupersededCompletedOperationIsNeverCommitted()
        {
            var maps = createBeatmaps(3, 6, 9);
            var criteriaA = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModHardRock() } };
            var criteriaB = new FilterCriteria { Sort = SortMode.Difficulty, Mods = new Mod[] { new OsuModDoubleTime() } };
            var currentCriteria = criteriaA;
            var sorter = new BeatmapCarouselFilterSorting(() => currentCriteria) { DifficultyCache = new TestBeatmapDifficultyCache(), PublishOnCommit = true };

            using var operationA = new CancellationTokenSource();
            using var operationB = new CancellationTokenSource();

            // A completes, but its items aren't presented before B supersedes it.
            await sorter.Run(createItems(maps), operationA.Token);
            operationA.Cancel();

            currentCriteria = criteriaB;
            await sorter.Run(createItems(maps), operationB.Token);

            Assert.That(sorter.CommitGeneration(operationB.Token), Is.True);
            Assert.That(sorter.CurrentCriteria, Is.SameAs(criteriaB));

            // A stale presentation of A finds no generation, so A never becomes current and nothing is compared against its values.
            Assert.That(sorter.CommitGeneration(operationA.Token), Is.False);
            Assert.That(sorter.HasCurrentGeneration, Is.False);
            Assert.That(sorter.LastEffectiveStarRatings, Is.Empty);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(Array.Empty<BeatmapInfo>()), Is.False);
        }

        [Test]
        public async Task TestRefreshRefusedWhileUncancelledOperationIsPending()
        {
            var maps = createBeatmaps(3, 6, 9);
            var mods = new Mod[] { new OsuModDoubleTime() };
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Mods = mods };
            var cache = new TestBeatmapDifficultyCache();
            var sorter = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = cache, PublishOnCommit = true };

            using var presented = new CancellationTokenSource();
            using var unpresented = new CancellationTokenSource();
            using var started = new CancellationTokenSource();

            await sorter.Run(createItems(maps), presented.Token);
            Assert.That(sorter.CommitGeneration(presented.Token), Is.True);

            double sortedStars = sorter.LastEffectiveStarRatings[maps[0]];
            cache.PresetDifficulty = _ => new StarDifficulty(sortedStars + 0.5, 0);
            await cache.GetDifficultyAsync(maps[0], null, mods);

            // A newer operation which completed but isn't presented yet replaces the displayed generation once it is.
            await sorter.Run(createItems(maps), unpresented.Token);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.False, "completed but unpresented operation");
            Assert.That(sorter.TryGetLatestSortedStarRating(maps[0], out double latest), Is.True);
            Assert.That(latest, Is.EqualTo(sortedStars));

            // Cancelled operations are never presented, so they don't block it.
            unpresented.Cancel();

            // An operation which has started using star ratings (as matching does first) blocks it too.
            _ = sorter.GetOperationStarRatingLookup(criteria, started.Token);
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.False, "started operation");

            started.Cancel();
            Assert.That(sorter.TryRefreshStarRatingsWithoutResort(new[] { maps[0] }), Is.True);
            Assert.That(sorter.TryGetLatestSortedStarRating(maps[0], out latest), Is.True);
            Assert.That(latest, Is.EqualTo(sortedStars + 0.5));
        }

        [Test]
        public async Task TestOperationStarRatingsSharedByMatchingSortingAndGrouping()
        {
            var maps = createBeatmaps(3, 4, 9);
            var mods = new Mod[] { new OsuModDoubleTime() };
            var criteria = new FilterCriteria { Sort = SortMode.Difficulty, Group = GroupMode.Difficulty, Mods = mods };
            criteria.UserStarDifficulty.Max = 10;

            var cache = new TestBeatmapDifficultyCache();
            var sorter = new BeatmapCarouselFilterSorting(() => criteria) { DifficultyCache = cache, PublishOnCommit = true };
            var matching = new BeatmapCarouselFilterMatching(() => criteria) { DifficultyCache = cache, GetOperationStarRatingLookup = sorter.GetOperationStarRatingLookup };
            var grouping = new BeatmapCarouselFilterGrouping
            {
                GetCriteria = () => criteria,
                GetCollections = () => new List<BeatmapCollection>(),
                GetLocalUserTopRanks = _ => new Dictionary<Guid, ScoreRank>(),
                GetFavouriteBeatmapSets = () => new HashSet<int>(),
                DifficultyCache = cache,
                GetOperationStarRatingLookup = sorter.GetOperationStarRatingLookup,
            };

            double[] approximations = maps.Select(b => StarRatingApproximator.Approximate(b, null, mods)).ToArray();
            Assert.That(approximations[0], Is.LessThan(approximations[1]));
            Assert.That(approximations[1], Is.LessThan(10));
            Assert.That(approximations[2], Is.GreaterThan(10), "the third beatmap is outside the star range");
            Assert.That((int)approximations[0], Is.Not.EqualTo((int)approximations[1]));

            using var operation = new CancellationTokenSource();

            var matched = await matching.Run(createItems(maps), operation.Token);
            Assert.That(matched.Select(i => i.Model), Is.EqualTo(new[] { maps[0], maps[1] }));

            // Exact values arriving in the middle of the operation would move both beatmaps to other groups and swap them.
            cache.PresetDifficulty = _ => new StarDifficulty(20, 0);
            await cache.GetDifficultyAsync(maps[0], null, mods);

            var sorted = await sorter.Run(matched, operation.Token);

            cache.PresetDifficulty = _ => new StarDifficulty(1.5, 0);
            await cache.GetDifficultyAsync(maps[1], null, mods);

            var grouped = await grouping.Run(sorted, operation.Token);

            Assert.That(sorted.Select(i => i.Model), Is.EqualTo(new[] { maps[0], maps[1] }), "sorted by the values matching used");

            var groupOrders = grouped.Select(i => i.Model).OfType<GroupedBeatmap>().ToDictionary(g => g.Beatmap, g => g.Group!.Order);
            Assert.That(groupOrders[maps[0]], Is.EqualTo((int)approximations[0]), "grouped by the value matching used");
            Assert.That(groupOrders[maps[1]], Is.EqualTo((int)approximations[1]), "grouped by the value matching used");

            Assert.That(sorter.CommitGeneration(operation.Token), Is.True);
            Assert.That(sorter.LastEffectiveStarRatings[maps[0]], Is.EqualTo(approximations[0]));
            Assert.That(sorter.LastEffectiveStarRatings[maps[1]], Is.EqualTo(approximations[1]));
            Assert.That(sorter.LastEffectiveStarRatings[maps[2]], Is.EqualTo(approximations[2]), "a candidate excluded by matching keeps the value it was excluded by");

            Assert.That(sorter.TryGetSortedAndCurrentStarRating(maps[0], out double used, out double current), Is.True);
            Assert.That(used, Is.EqualTo(approximations[0]));
            Assert.That(current, Is.EqualTo(20), "the later store is seen as a correction");

            Assert.That(sorter.TryGetSortedAndCurrentStarRating(maps[2], out used, out current), Is.True, "excluded candidates can be corrected too");
            Assert.That(used, Is.EqualTo(approximations[2]));
            Assert.That(current, Is.EqualTo(approximations[2]));
        }

        [Test]
        public async Task TestTiedModAdjustedStarRatingsBreakTiesDeterministically()
        {
            var set = TestResources.CreateTestBeatmapSetInfo(2);
            var first = set.Beatmaps[0];
            var second = set.Beatmaps[1];

            first.StarRating = 4.2;
            second.StarRating = 4.5;
            first.ID = Guid.Parse("00000000-0000-0000-0000-000000000001");
            second.ID = Guid.Parse("00000000-0000-0000-0000-000000000002");

            var cache = new TestBeatmapDifficultyCache
            {
                PresetDifficulty = _ => new StarDifficulty(6.75, 0)
            };

            var mods = new Mod[] { new OsuModDoubleTime() };
            await cache.GetDifficultyAsync(first, null, mods);
            await cache.GetDifficultyAsync(second, null, mods);

            var run1 = (await runSorting(SortMode.Difficulty, new[] { second, first }, mods, cache)).ToList();
            var run2 = (await runSorting(SortMode.Difficulty, new[] { first, second }, mods, cache)).ToList();

            Assert.That(run1, Is.EqualTo(new[] { first, second }));
            Assert.That(run2, Is.EqualTo(run1));
        }

        [Test]
        public async Task TestGroupByDifficultyCollapsesExtremeModdedStarsInto15PlusGroup()
        {
            var cache = new TestBeatmapDifficultyCache
            {
                PresetDifficulty = lookup => new StarDifficulty(lookup.BeatmapInfo.StarRating * 2.0, 0)
            };

            var maps = createBeatmaps(3.1, 7.6, 9.35, 12.25); // modded: 6.2★, 15.2★, 18.7★, 24.5★
            var mods = new Mod[] { new OsuModDoubleTime() };

            foreach (var m in maps)
                await cache.GetDifficultyAsync(m, null, mods);

            var criteria = new FilterCriteria
            {
                Sort = SortMode.Difficulty,
                Group = GroupMode.Difficulty,
                Mods = mods,
            };

            var grouping = new BeatmapCarouselFilterGrouping
            {
                GetCriteria = () => criteria,
                GetCollections = () => new List<BeatmapCollection>(),
                GetLocalUserTopRanks = _ => new Dictionary<Guid, ScoreRank>(),
                GetFavouriteBeatmapSets = () => new HashSet<int>(),
                DifficultyCache = cache,
            };

            var grouped = await grouping.Run(createItems(maps), CancellationToken.None);
            var groupOrders = grouped.Select(i => i.Model).OfType<StarDifficultyGroupDefinition>().Select(g => g.Order).ToList();

            Assert.That(groupOrders, Is.EqualTo(new[] { 6, 15 }));

            var extremeMaps = grouped.Select(i => i.Model)
                                     .OfType<GroupedBeatmap>()
                                     .Where(g => g.Group!.Order == 15)
                                     .Select(g => g.Beatmap)
                                     .ToList();
            Assert.That(extremeMaps, Is.EquivalentTo(new[] { maps[1], maps[2], maps[3] }));
        }

        private static BeatmapInfo[] createBeatmaps(params double[] starRatings) => starRatings.Select(stars =>
        {
            var beatmap = TestResources.CreateTestBeatmapSetInfo(1).Beatmaps[0];
            beatmap.StarRating = stars;
            return beatmap;
        }).ToArray();

        private static List<CarouselItem> createItems(IEnumerable<BeatmapInfo> beatmaps) => beatmaps.Select(b => new CarouselItem(b)).ToList();

        #endregion

        private static Task<IEnumerable<BeatmapInfo>> runSorting(SortMode sort, List<BeatmapSetInfo> beatmapSets, IReadOnlyList<Mod>? mods = null, BeatmapDifficultyCache? difficultyCache = null)
            => runSorting(sort, beatmapSets.SelectMany(s => s.Beatmaps), mods, difficultyCache);

        private static async Task<IEnumerable<BeatmapInfo>> runSorting(SortMode sort, IEnumerable<BeatmapInfo> beatmaps, IReadOnlyList<Mod>? mods = null, BeatmapDifficultyCache? difficultyCache = null)
        {
            var sorter = new BeatmapCarouselFilterSorting(() => new FilterCriteria { Sort = sort, Mods = mods })
            {
                DifficultyCache = difficultyCache
            };
            var carouselItems = await sorter.Run(beatmaps.Select(b => new CarouselItem(b)), CancellationToken.None);
            return carouselItems.Select(ci => ci.Model).OfType<BeatmapInfo>();
        }

        private partial class TestBeatmapDifficultyCache : BeatmapDifficultyCache
        {
            public Func<DifficultyCacheLookup, StarDifficulty>? PresetDifficulty { get; set; }

            protected override Task<StarDifficulty?> ComputeValueAsync(DifficultyCacheLookup lookup, CancellationToken token = default)
            {
                if (PresetDifficulty != null)
                    return Task.FromResult<StarDifficulty?>(PresetDifficulty(lookup));

                return Task.FromResult<StarDifficulty?>(new StarDifficulty(lookup.BeatmapInfo.StarRating, 0));
            }
        }
    }
}
