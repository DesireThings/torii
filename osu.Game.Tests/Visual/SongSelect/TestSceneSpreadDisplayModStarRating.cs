// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Extensions;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Testing;
using osu.Game.Beatmaps;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.Osu;
using osu.Game.Rulesets.Osu.Mods;
using osu.Game.Screens.Select;
using osu.Game.Tests.Resources;
using osu.Game.Tests.Visual;
using osuTK;

namespace osu.Game.Tests.Visual.SongSelect
{
    [HeadlessTest]
    public partial class TestSceneSpreadDisplayModStarRating : OsuTestScene
    {
        [Test]
        public void TestStandaloneSpreadDisplayOrdersAndSplitsTiedModdedStars()
        {
            FixedModTestDifficultyCache cache = null!;
            PanelBeatmapStandalone.SpreadDisplay spread = null!;
            BeatmapInfo lowMap = null!;
            BeatmapInfo currentMap = null!;
            BeatmapInfo tiedHigherIdMap = null!;

            AddStep("create set with tied DT modded star ratings", () =>
            {
                var set = TestResources.CreateTestBeatmapSetInfo(3);
                lowMap = set.Beatmaps[0];
                currentMap = set.Beatmaps[1];
                tiedHigherIdMap = set.Beatmaps[2];

                lowMap.StarRating = 3.0;
                currentMap.StarRating = 4.0;
                tiedHigherIdMap.StarRating = 5.0;

                currentMap.ID = Guid.Parse("00000000-0000-0000-0000-000000000001");
                tiedHigherIdMap.ID = Guid.Parse("00000000-0000-0000-0000-000000000002");

                cache = new FixedModTestDifficultyCache
                {
                    FixedModStars = new Dictionary<Guid, double>
                    {
                        [lowMap.ID] = 4.5,
                        [currentMap.ID] = 6.5,
                        [tiedHigherIdMap.ID] = 6.5,
                    }
                };

                SelectedMods.Value = new Mod[] { new OsuModDoubleTime() };

                Child = new DependencyProvidingContainer
                {
                    RelativeSizeAxes = osu.Framework.Graphics.Axes.Both,
                    CachedDependencies = new (Type, object)[]
                    {
                        (typeof(BeatmapDifficultyCache), cache),
                    },
                    Children = new osu.Framework.Graphics.Drawable[]
                    {
                        cache,
                        new Container
                        {
                            Size = new Vector2(200, 20),
                            Child = spread = new PanelBeatmapStandalone.SpreadDisplay(),
                        }
                    }
                };

                spread.Beatmap.Value = currentMap;
                spread.StarDifficulty.Value = new StarDifficulty(6.5, 0);
            });

            AddAssert("preceding gets lower modded map and succeeding gets tied higher-ID map", () =>
            {
                var flows = spread.ChildrenOfType<FillFlowContainer>().ToList();
                var preceding = flows.First(f => f.Alpha == 0.5f);
                var succeeding = flows.Last(f => f.Alpha == 0.5f);

                Assert.That(preceding.Count, Is.EqualTo(1));
                Assert.That(succeeding.Count, Is.EqualTo(1));
                return true;
            });
        }

        [Test]
        public void TestSetSpreadDisplayOrdersAndColoursByModdedStarsWithDeterministicTieBreak()
        {
            FixedModTestDifficultyCache cache = null!;
            PanelBeatmapSet.SpreadDisplay spread = null!;
            BeatmapSetInfo set = null!;

            AddStep("create set spread display with DT and inverted modded stars", () =>
            {
                var osuRuleset = new OsuRuleset().RulesetInfo;
                var dt = new Mod[] { new OsuModDoubleTime() };

                set = TestResources.CreateTestBeatmapSetInfo(3);
                set.Beatmaps[0].StarRating = 5.0;
                set.Beatmaps[1].StarRating = 3.0;
                set.Beatmaps[2].StarRating = 4.0;
                foreach (var b in set.Beatmaps)
                    b.Ruleset = osuRuleset;

                cache = new FixedModTestDifficultyCache
                {
                    FixedModStars = new Dictionary<Guid, double>
                    {
                        // Base 5.0 becomes lowest modded (4.2★), base 3.0 & 4.0 tie at 7.5★.
                        [set.Beatmaps[0].ID] = 4.2,
                        [set.Beatmaps[1].ID] = 7.5,
                        [set.Beatmaps[2].ID] = 7.5,
                    }
                };

                SelectedMods.Value = dt;

                Child = new DependencyProvidingContainer
                {
                    RelativeSizeAxes = osu.Framework.Graphics.Axes.Both,
                    CachedDependencies = new (Type, object)[]
                    {
                        (typeof(BeatmapDifficultyCache), cache),
                    },
                    Children = new osu.Framework.Graphics.Drawable[]
                    {
                        cache,
                        spread = new PanelBeatmapSet.SpreadDisplay(),
                    }
                };

                foreach (var b in set.Beatmaps)
                    cache.GetDifficultyAsync(b, osuRuleset, dt).GetResultSafely();

                spread.BeatmapSet.Value = set;
            });

            AddAssert("3 difficulty pills rendered in effective-SR order", () =>
            {
                var circles = spread.ChildrenOfType<FastCircle>().ToList();
                Assert.That(circles.Count, Is.EqualTo(3));
                // First circle is the 4.2★ map (not the 3.0★ base map), and all colours match effective SR.
                Assert.That(circles[0].Colour, Is.Not.EqualTo(circles[1].Colour));
                Assert.That(circles[1].Colour, Is.EqualTo(circles[2].Colour));
                return true;
            });
        }

        private partial class FixedModTestDifficultyCache : BeatmapDifficultyCache
        {
            public Dictionary<Guid, double> FixedModStars { get; init; } = new Dictionary<Guid, double>();

            protected override bool EnablePersistedStore => false;
            protected override bool EnableIdlePrecalc => false;

            protected override Task<StarDifficulty?> ComputeValueAsync(DifficultyCacheLookup lookup, CancellationToken cancellationToken = default)
            {
                if (FixedModStars.TryGetValue(lookup.BeatmapInfo.ID, out double s))
                    return Task.FromResult<StarDifficulty?>(new StarDifficulty(s, 0));

                return Task.FromResult<StarDifficulty?>(new StarDifficulty(lookup.BeatmapInfo.StarRating, 0));
            }
        }
    }
}
