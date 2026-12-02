// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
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
    /// <summary>
    /// Key uniqueness and store round-trip checks for custom rates and Difficulty Adjust.
    /// </summary>
    [TestFixture]
    public class ModStarRatingCustomComboKeyAndStoreTest
    {
        private static readonly RulesetInfo osu_ruleset = new OsuRuleset().RulesetInfo;
        private static readonly RulesetInfo taiko_ruleset = new TaikoRuleset().RulesetInfo;
        private static readonly RulesetInfo catch_ruleset = new CatchRuleset().RulesetInfo;
        private static readonly RulesetInfo mania_ruleset = new ManiaRuleset().RulesetInfo;

        private static readonly (RulesetInfo Ruleset, Func<double, Mod> Dt, Func<double, Mod> Ht)[] rate_factories =
        {
            (osu_ruleset, v => new OsuModDoubleTime { SpeedChange = { Value = v } }, v => new OsuModHalfTime { SpeedChange = { Value = v } }),
            (taiko_ruleset, v => new TaikoModDoubleTime { SpeedChange = { Value = v } }, v => new TaikoModHalfTime { SpeedChange = { Value = v } }),
            (catch_ruleset, v => new CatchModDoubleTime { SpeedChange = { Value = v } }, v => new CatchModHalfTime { SpeedChange = { Value = v } }),
            (mania_ruleset, v => new ManiaModDoubleTime { SpeedChange = { Value = v } }, v => new ManiaModHalfTime { SpeedChange = { Value = v } }),
        };

        [Test]
        public void TestEveryAllowedCustomRateGivesUniqueKeyInEveryRuleset()
        {
            foreach (var (ruleset, dt, ht) in rate_factories)
            {
                var seen = new Dictionary<ModComboKey, double>();

                // HT allows 0.50-0.99 and DT allows 1.01-2.00, both in steps of 0.01.
                var rates = Enumerable.Range(50, 50).Concat(Enumerable.Range(101, 100)).Select(i => i / 100.0).ToList();
                Assert.That(rates, Has.Count.EqualTo(150));

                foreach (double rate in rates)
                {
                    var mod = rate < 1 ? ht(rate) : dt(rate);
                    var key = ModStarRatingKey.Build(ruleset, new[] { mod });

                    Assert.That(key.IsPersistable, Is.True, $"{ruleset.ShortName} {rate}");
                    Assert.That(seen.TryGetValue(key, out double other), Is.False, $"{ruleset.ShortName}: rate {rate} shares key '{key.CanonicalMods}' with {other}");
                    seen[key] = rate;

                    // Identical settings must give an identical key, built from a separate instance.
                    var again = ModStarRatingKey.Build(ruleset, new[] { rate < 1 ? ht(rate) : dt(rate) });
                    Assert.That(again, Is.EqualTo(key));
                }

                Assert.That(seen, Has.Count.EqualTo(rates.Count));
            }
        }

        [Test]
        public void TestNightcoreAndDaycoreShareTheKeyOfTheSameCustomRate()
        {
            var dt = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.33 } } });
            var nc = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModNightcore { SpeedChange = { Value = 1.33 } } });
            var ht = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModHalfTime { SpeedChange = { Value = 0.6 } } });
            var dc = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDaycore { SpeedChange = { Value = 0.6 } } });

            Assert.That(nc, Is.EqualTo(dt));
            Assert.That(dc, Is.EqualTo(ht));
            Assert.That(dt, Is.Not.EqualTo(ht));
        }

        [Test]
        public void TestDifferentDifficultyAdjustSettingsGiveDifferentKeys()
        {
            var cases = new List<(string Name, ModComboKey Key)>
            {
                ("none", ModStarRatingKey.Build(osu_ruleset, Array.Empty<Mod>())),

                ("osu CS5", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { CircleSize = { Value = 5f } } })),
                ("osu CS5.1", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { CircleSize = { Value = 5.1f } } })),
                ("osu AR9.5", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f } } })),
                ("osu AR9.6", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.6f } } })),
                ("osu OD8", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { OverallDifficulty = { Value = 8f } } })),
                ("osu HP3", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { DrainRate = { Value = 3f } } })),
                ("osu AR9.5 CS5", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } } })),
                ("osu AR9.5 CS5 + DT1.33", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } }, new OsuModDoubleTime { SpeedChange = { Value = 1.33 } } })),
                ("osu AR9.5 CS5 + DT1.34", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } }, new OsuModDoubleTime { SpeedChange = { Value = 1.34 } } })),
                ("osu AR9.5 CS5 + HD", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } }, new OsuModHidden() })),
                ("osu extended AR11", ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { ExtendedLimits = { Value = true }, ApproachRate = { Value = 11f } } })),

                ("taiko SC1.5", ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModDifficultyAdjust { ScrollSpeed = { Value = 1.5f } } })),
                ("taiko SC1.55", ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModDifficultyAdjust { ScrollSpeed = { Value = 1.55f } } })),
                ("taiko OD8", ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModDifficultyAdjust { OverallDifficulty = { Value = 8f } } })),

                ("catch CS5", ModStarRatingKey.Build(catch_ruleset, new Mod[] { new CatchModDifficultyAdjust { CircleSize = { Value = 5f } } })),
                ("catch AR9.5", ModStarRatingKey.Build(catch_ruleset, new Mod[] { new CatchModDifficultyAdjust { ApproachRate = { Value = 9.5f } } })),
                ("catch spicy", ModStarRatingKey.Build(catch_ruleset, new Mod[] { new CatchModDifficultyAdjust { HardRockOffsets = { Value = true } } })),

                ("mania OD8", ModStarRatingKey.Build(mania_ruleset, new Mod[] { new ManiaModDifficultyAdjust { OverallDifficulty = { Value = 8f } } })),
                ("mania OD8.1", ModStarRatingKey.Build(mania_ruleset, new Mod[] { new ManiaModDifficultyAdjust { OverallDifficulty = { Value = 8.1f } } })),
                ("mania OD-3 extended", ModStarRatingKey.Build(mania_ruleset, new Mod[] { new ManiaModDifficultyAdjust { ExtendedLimits = { Value = true }, OverallDifficulty = { Value = -3f } } })),
            };

            foreach (var (name, key) in cases)
                Assert.That(key.IsPersistable, Is.True, name);

            for (int i = 0; i < cases.Count; i++)
            {
                for (int j = i + 1; j < cases.Count; j++)
                    Assert.That(cases[i].Key, Is.Not.EqualTo(cases[j].Key), $"'{cases[i].Name}' and '{cases[j].Name}' must not share a key");
            }
        }

        [Test]
        public void TestIdenticalDifficultyAdjustSettingsGiveIdenticalKeysRegardlessOfOrder()
        {
            var a = ModStarRatingKey.Build(osu_ruleset, new Mod[]
            {
                new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f }, OverallDifficulty = { Value = 8f } },
                new OsuModDoubleTime { SpeedChange = { Value = 1.33 } },
            });

            var b = ModStarRatingKey.Build(osu_ruleset, new Mod[]
            {
                new OsuModDoubleTime { SpeedChange = { Value = 1.33 } },
                new OsuModDifficultyAdjust { OverallDifficulty = { Value = 8f }, CircleSize = { Value = 5f }, ApproachRate = { Value = 9.5f } },
            });

            Assert.That(b, Is.EqualTo(a));
            Assert.That(b.CanonicalMods, Is.EqualTo(a.CanonicalMods));
        }

        [Test]
        public void TestNonDifficultyModsDoNotChangeKeyOfCustomCombos()
        {
            foreach (var (ruleset, dt, _) in rate_factories)
            {
                var plain = ModStarRatingKey.Build(ruleset, new[] { dt(1.33) });
                var withNf = ModStarRatingKey.Build(ruleset, new[] { dt(1.33), ruleset.CreateInstance().CreateModFromAcronym("NF")! });
                var withSd = ModStarRatingKey.Build(ruleset, new[] { dt(1.33), ruleset.CreateInstance().CreateModFromAcronym("SD")! });

                Assert.That(withNf, Is.EqualTo(plain), ruleset.ShortName);
                Assert.That(withSd, Is.EqualTo(plain), ruleset.ShortName);
            }

            var daOsu = new Func<Mod[]>(() => new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } } });
            var daKey = ModStarRatingKey.Build(osu_ruleset, daOsu());
            Assert.That(ModStarRatingKey.Build(osu_ruleset, daOsu().Append(new OsuModNoFail()).ToArray()), Is.EqualTo(daKey));
            Assert.That(ModStarRatingKey.Build(osu_ruleset, daOsu().Append(new OsuModSuddenDeath()).ToArray()), Is.EqualTo(daKey));

            var daMania = new Func<Mod[]>(() => new Mod[] { new ManiaModDifficultyAdjust { OverallDifficulty = { Value = 8f } } });
            var daManiaKey = ModStarRatingKey.Build(mania_ruleset, daMania());
            Assert.That(ModStarRatingKey.Build(mania_ruleset, daMania().Append(new ManiaModNoFail()).ToArray()), Is.EqualTo(daManiaKey));

            // Hidden changes nothing outside Torii, so a custom Drums rate with HD keeps its key.
            var taikoDt = ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModDoubleTime { SpeedChange = { Value = 1.33 } } });
            var taikoDtHd = ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModDoubleTime { SpeedChange = { Value = 1.33 } }, new TaikoModHidden() });
            Assert.That(taikoDtHd, Is.EqualTo(taikoDt));
        }

        [Test]
        public void TestCustomComboValueFromCalculatorRoundTripsBitExactly()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"torii_mod_stars_custom_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var storage = new NativeStorage(tempDir);
                const int calc_version = 20260621;
                var versions = new Dictionary<string, int> { ["osu"] = calc_version, ["taiko"] = calc_version, ["fruits"] = calc_version, ["mania"] = calc_version };

                var rateKey = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.33 } } });
                var daKey = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } } });
                Assert.That(ModStarRatingKey.IsStandardPreset(rateKey), Is.False);
                Assert.That(ModStarRatingKey.IsStandardPreset(daKey), Is.False);

                // Values with full 53-bit mantissas, as the calculator produces.
                double rateStars = 6.123456789012345;
                double daStars = Math.BitIncrement(5.0);

                var store = new ModStarRatingStore();
                Assert.That(store.TryGet("hash_x", rateKey, calc_version, out _), Is.False, "nothing is stored before the calculator writes");

                Assert.That(store.TrySet("hash_x", rateKey, calc_version, rateStars, store.GetInvalidationEpoch("hash_x")), Is.True);
                Assert.That(store.TrySet("hash_x", daKey, calc_version, daStars, store.GetInvalidationEpoch("hash_x")), Is.True);

                assertBitExact(store, rateKey, rateStars, daKey, daStars);

                store.Save(storage);

                var loaded = new ModStarRatingStore();
                loaded.Load(storage, versions);
                assertBitExact(loaded, rateKey, rateStars, daKey, daStars);

                // A table with a different calculator version must not be read back.
                Assert.That(loaded.TryGet("hash_x", rateKey, calc_version + 1, out _), Is.False);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }

            static void assertBitExact(ModStarRatingStore s, ModComboKey rateKey, double rateStars, ModComboKey daKey, double daStars)
            {
                Assert.That(s.TryGet("hash_x", rateKey, 20260621, out double r), Is.True);
                Assert.That(BitConverter.DoubleToInt64Bits(r), Is.EqualTo(BitConverter.DoubleToInt64Bits(rateStars)));
                Assert.That(s.TryGet("hash_x", daKey, 20260621, out double d), Is.True);
                Assert.That(BitConverter.DoubleToInt64Bits(d), Is.EqualTo(BitConverter.DoubleToInt64Bits(daStars)));
                Assert.That(s.TryGet("hash_y", rateKey, 20260621, out _), Is.False, "other maps stay missing");
            }
        }

        [Test]
        public void TestStoreRejectsValuesThatCannotBeCalculatorOutput()
        {
            var store = new ModStarRatingStore();
            var key = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.33 } } });
            long epoch = store.GetInvalidationEpoch("hash_z");

            Assert.That(store.TrySet("hash_z", key, 20260621, double.NaN, epoch), Is.False);
            Assert.That(store.TrySet("hash_z", key, 20260621, double.PositiveInfinity, epoch), Is.False);
            Assert.That(store.TrySet("hash_z", key, 20260621, double.NegativeInfinity, epoch), Is.False);

            // An unseeded Random mod is not persistable: no value may be stored for it.
            var unpersistable = ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModRandom() });
            Assert.That(unpersistable.IsPersistable, Is.False);
            Assert.That(store.TrySet("hash_z", unpersistable, 20260621, 5.0, epoch), Is.False);

            Assert.That(store.TryGet("hash_z", key, 20260621, out _), Is.False);
            Assert.That(store.ComboCount, Is.EqualTo(0));
        }
    }

    /// <summary>
    /// Bit-for-bit parity between the sweep and the in-game calculation for custom rates and Difficulty Adjust.
    /// </summary>
    [HeadlessTest]
    public partial class ModStarRatingCustomComboParityTest : OsuTestScene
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

        private static IEnumerable<(string Ruleset, string Name, Func<Mod[]> Mods)> cases()
        {
            // Torii
            yield return ("osu", "DT 1.33", () => new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.33 } } });
            yield return ("osu", "DT 2.0", () => new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 2.0 } } });
            yield return ("osu", "HT 0.6", () => new Mod[] { new OsuModHalfTime { SpeedChange = { Value = 0.6 } } });
            yield return ("osu", "HT 0.5", () => new Mod[] { new OsuModHalfTime { SpeedChange = { Value = 0.5 } } });
            yield return ("osu", "DA AR9.5 CS5", () => new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } } });
            yield return ("osu", "DA OD8", () => new Mod[] { new OsuModDifficultyAdjust { OverallDifficulty = { Value = 8f } } });
            yield return ("osu", "DA CS0", () => new Mod[] { new OsuModDifficultyAdjust { CircleSize = { Value = 0f } } });
            yield return ("osu", "DA CS10", () => new Mod[] { new OsuModDifficultyAdjust { CircleSize = { Value = 10f } } });
            yield return ("osu", "DA extended AR11", () => new Mod[] { new OsuModDifficultyAdjust { ExtendedLimits = { Value = true }, ApproachRate = { Value = 11f } } });
            yield return ("osu", "DA extended AR-10", () => new Mod[] { new OsuModDifficultyAdjust { ExtendedLimits = { Value = true }, ApproachRate = { Value = -10f } } });
            yield return ("osu", "DA AR9.5 CS5 + DT 1.33", () => new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } }, new OsuModDoubleTime { SpeedChange = { Value = 1.33 } } });
            yield return ("osu", "DA AR9.5 + HD", () => new Mod[] { new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f } }, new OsuModHidden() });

            // Torii Drums
            yield return ("taiko", "DT 1.33", () => new Mod[] { new TaikoModDoubleTime { SpeedChange = { Value = 1.33 } } });
            yield return ("taiko", "HT 0.6", () => new Mod[] { new TaikoModHalfTime { SpeedChange = { Value = 0.6 } } });
            yield return ("taiko", "DA SC1.5", () => new Mod[] { new TaikoModDifficultyAdjust { ScrollSpeed = { Value = 1.5f } } });
            yield return ("taiko", "DA SC0.25", () => new Mod[] { new TaikoModDifficultyAdjust { ScrollSpeed = { Value = 0.25f } } });
            yield return ("taiko", "DA SC4", () => new Mod[] { new TaikoModDifficultyAdjust { ScrollSpeed = { Value = 4f } } });
            yield return ("taiko", "DA OD8", () => new Mod[] { new TaikoModDifficultyAdjust { OverallDifficulty = { Value = 8f } } });
            yield return ("taiko", "DA SC1.5 + DT 1.33", () => new Mod[] { new TaikoModDifficultyAdjust { ScrollSpeed = { Value = 1.5f } }, new TaikoModDoubleTime { SpeedChange = { Value = 1.33 } } });

            // Torii Fruits
            yield return ("fruits", "DT 1.33", () => new Mod[] { new CatchModDoubleTime { SpeedChange = { Value = 1.33 } } });
            yield return ("fruits", "HT 0.6", () => new Mod[] { new CatchModHalfTime { SpeedChange = { Value = 0.6 } } });
            yield return ("fruits", "DA CS5", () => new Mod[] { new CatchModDifficultyAdjust { CircleSize = { Value = 5f } } });
            yield return ("fruits", "DA CS0", () => new Mod[] { new CatchModDifficultyAdjust { CircleSize = { Value = 0f } } });
            yield return ("fruits", "DA CS10", () => new Mod[] { new CatchModDifficultyAdjust { CircleSize = { Value = 10f } } });
            yield return ("fruits", "DA AR9.5", () => new Mod[] { new CatchModDifficultyAdjust { ApproachRate = { Value = 9.5f } } });
            yield return ("fruits", "DA spicy", () => new Mod[] { new CatchModDifficultyAdjust { HardRockOffsets = { Value = true } } });
            yield return ("fruits", "DA CS5 + DT 1.33", () => new Mod[] { new CatchModDifficultyAdjust { CircleSize = { Value = 5f } }, new CatchModDoubleTime { SpeedChange = { Value = 1.33 } } });

            // Torii Keys
            yield return ("mania", "DT 1.33", () => new Mod[] { new ManiaModDoubleTime { SpeedChange = { Value = 1.33 } } });
            yield return ("mania", "HT 0.6", () => new Mod[] { new ManiaModHalfTime { SpeedChange = { Value = 0.6 } } });
            yield return ("mania", "DA OD8", () => new Mod[] { new ManiaModDifficultyAdjust { OverallDifficulty = { Value = 8f } } });
            yield return ("mania", "DA OD0", () => new Mod[] { new ManiaModDifficultyAdjust { OverallDifficulty = { Value = 0f } } });
            yield return ("mania", "DA OD10", () => new Mod[] { new ManiaModDifficultyAdjust { OverallDifficulty = { Value = 10f } } });
            yield return ("mania", "DA OD8 + DT 1.33", () => new Mod[] { new ManiaModDifficultyAdjust { OverallDifficulty = { Value = 8f } }, new ManiaModDoubleTime { SpeedChange = { Value = 1.33 } } });
            yield return ("mania", "4K + DT 1.33", () => new Mod[] { new ManiaModKey4(), new ManiaModDoubleTime { SpeedChange = { Value = 1.33 } } });
        }

        [Test]
        public void TestSyncDecodedCalculationIsBitIdenticalForCustomRatesAndDifficultyAdjust()
        {
            AddStep("compare exact bits for every case in all four modes", () =>
            {
                var osuBeatmap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                var working = beatmapManager.GetWorkingBeatmap(osuBeatmap, refetch: true);

                string? relPath = realm.Run(r =>
                {
                    var live = r.Find<BeatmapInfo>(osuBeatmap.ID);
                    return live?.Path != null ? live.BeatmapSet?.GetPathForFile(live.Path) : null;
                });
                Assert.That(relPath, Is.Not.Null.And.Not.Empty);

                var seenRulesets = new HashSet<string>();

                foreach (var (rulesetShortName, name, mods) in cases())
                {
                    var ruleset = rulesetStore.GetRuleset(rulesetShortName)!.CreateInstance();
                    seenRulesets.Add(rulesetShortName);

                    double expected = ruleset.CreateDifficultyCalculator(working).Calculate(mods()).StarRating;
                    Assert.That(double.IsFinite(expected) && expected > 0, Is.True, $"{rulesetShortName} [{name}]: in-game rating {expected} is not a usable value");

                    using var stream = storage.GetStream(Path.Combine(@"files", relPath!));
                    Assert.That(stream, Is.Not.Null);

                    var syncWorking = SyncDecodedWorkingBeatmap.DecodeFromStream(stream!, osuBeatmap, ruleset);
                    Assert.That(syncWorking, Is.Not.Null);

                    double actual = ruleset.CreateDifficultyCalculator(syncWorking!).Calculate(mods()).StarRating;

                    Assert.That(BitConverter.DoubleToInt64Bits(actual), Is.EqualTo(BitConverter.DoubleToInt64Bits(expected)),
                        $"{rulesetShortName} [{name}]: sync {actual:R} vs in-game {expected:R}");
                }

                Assert.That(seenRulesets, Is.EquivalentTo(new[] { "osu", "taiko", "fruits", "mania" }));
            });
        }

        [Test]
        public void TestSweeperStoredValueIsBitIdenticalToInGameCalculation()
        {
            ModStarRatingStore store = null!;
            ModStarRatingSweeper sweeper = null!;
            Dictionary<string, int> calcVersions = null!;
            BeatmapInfo osuMap = null!;
            var finished = new ConcurrentDictionary<ModComboKey, ManualResetEventSlim>();

            AddStep("create sweeper", () =>
            {
                store = new ModStarRatingStore();
                osuMap = importedSet.Beatmaps.First(b => b.Ruleset.ShortName == "osu");
                calcVersions = rulesetStore.AvailableRulesets.ToDictionary(
                    r => r.ShortName,
                    r => r.CreateInstance().CreateDifficultyCalculator(beatmapManager.GetWorkingBeatmap(osuMap)).Version);

                sweeper = new ModStarRatingSweeper(store, storage, realm, rulesetStore, calcVersions);
                sweeper.ActiveSweepCompleted += (key, _) => finished.GetOrAdd(key, _ => new ManualResetEventSlim(false)).Set();
            });

            foreach (var (rulesetShortName, name, mods) in cases())
            {
                string ruleset = rulesetShortName;
                string caseName = name;
                var factory = mods;

                AddStep($"sweep {ruleset} [{caseName}]", () =>
                {
                    var info = rulesetStore.GetRuleset(ruleset)!;
                    var key = ModStarRatingKey.Build(info, factory());
                    finished.GetOrAdd(key, _ => new ManualResetEventSlim(false)).Reset();
                    sweeper.StartActiveSweep(info, factory(), allowConverted: true);
                });

                AddUntilStep($"{ruleset} [{caseName}] sweep completes", () =>
                {
                    var key = ModStarRatingKey.Build(rulesetStore.GetRuleset(ruleset)!, factory());
                    return finished.TryGetValue(key, out var done) && done.IsSet;
                });

                AddAssert($"{ruleset} [{caseName}] stored value equals in-game bits", () =>
                {
                    var info = rulesetStore.GetRuleset(ruleset)!;
                    var key = ModStarRatingKey.Build(info, factory());
                    var working = beatmapManager.GetWorkingBeatmap(osuMap, refetch: true);

                    double expected = info.CreateInstance().CreateDifficultyCalculator(working).Calculate(factory()).StarRating;

                    Assert.That(double.IsFinite(expected) && expected > 0, Is.True, $"{ruleset} [{caseName}]: in-game rating {expected} is not a usable value");
                    Assert.That(store.TryGet(ModStarRatingKey.GetBeatmapContentKey(osuMap), key, calcVersions[ruleset], out double stored), Is.True, "sweep stored no value");
                    Assert.That(BitConverter.DoubleToInt64Bits(stored), Is.EqualTo(BitConverter.DoubleToInt64Bits(expected)),
                        $"{ruleset} [{caseName}]: stored {stored:R} vs in-game {expected:R}");
                    return true;
                });
            }

            AddStep("dispose sweeper", () => sweeper.Dispose());
        }
    }
}
