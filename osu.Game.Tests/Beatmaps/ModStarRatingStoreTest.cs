// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using NUnit.Framework;
using osu.Framework.Platform;
using osu.Game.Beatmaps;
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
using osu.Game.Tests.Resources;

namespace osu.Game.Tests.Beatmaps
{
    [TestFixture]
    public class ModStarRatingStoreTest
    {
        private static readonly RulesetInfo osu_ruleset = new OsuRuleset().RulesetInfo;
        private static readonly RulesetInfo taiko_ruleset = new TaikoRuleset().RulesetInfo;
        private static readonly RulesetInfo catch_ruleset = new CatchRuleset().RulesetInfo;
        private static readonly RulesetInfo mania_ruleset = new ManiaRuleset().RulesetInfo;

        [Test]
        public void TestCanonicalKeyEquivalencesAcrossRulesets()
        {
            var dt = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime() });
            var nc = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModNightcore() });
            var dtNf = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime(), new OsuModNoFail() });
            var dtPitch = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime { AdjustPitch = { Value = true } } });

            Assert.That(nc, Is.EqualTo(dt));
            Assert.That(dtNf, Is.EqualTo(dt));
            Assert.That(dtPitch, Is.EqualTo(dt));
            Assert.That(dt.CanonicalMods, Is.EqualTo("DT"));
            Assert.That(dt.IsPersistable, Is.True);

            var dt125 = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.25 } } });
            Assert.That(dt125, Is.Not.EqualTo(dt));
            Assert.That(dt125.CanonicalMods, Is.EqualTo("DT(speed_change=1.25)"));

            var dt101 = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.01 } } });
            var nfOnly = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModNoFail() });
            var nomod = ModStarRatingKey.Build(osu_ruleset, Array.Empty<Mod>());
            Assert.That(dt101.CanonicalMods, Is.EqualTo("DT(speed_change=1.01)"));
            Assert.That(nfOnly, Is.EqualTo(nomod));
            Assert.That(ModStarRatingKey.IsNoMod(nfOnly), Is.True);

            var ht = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModHalfTime() });
            var dcSd = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDaycore(), new OsuModSuddenDeath() });
            Assert.That(dcSd, Is.EqualTo(ht));
            Assert.That(ht.CanonicalMods, Is.EqualTo("HT"));

            // osu! keeps HD, FL, RX, TD; taiko/catch/mania strip HD.
            var osuHd = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModHidden() });
            Assert.That(osuHd.CanonicalMods, Is.EqualTo("HD"));
            Assert.That(ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModFlashlight() }).CanonicalMods, Is.EqualTo("FL"));
            Assert.That(ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModRelax() }).CanonicalMods, Is.EqualTo("RX"));
            Assert.That(ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModTouchDevice() }).CanonicalMods, Is.EqualTo("TD"));

            Assert.That(ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModHidden() }).CanonicalMods, Is.EqualTo(string.Empty));
            Assert.That(ModStarRatingKey.Build(catch_ruleset, new Mod[] { new CatchModHidden() }).CanonicalMods, Is.EqualTo(string.Empty));
            Assert.That(ModStarRatingKey.Build(mania_ruleset, new Mod[] { new ManiaModHidden() }).CanonicalMods, Is.EqualTo(string.Empty));

            // mania keeps Classic and key/dual-stage mods.
            Assert.That(ModStarRatingKey.Build(mania_ruleset, new Mod[] { new ManiaModClassic() }).CanonicalMods, Is.EqualTo("CL"));
            var mania4kDs = ModStarRatingKey.Build(mania_ruleset, new Mod[] { new ManiaModDualStages(), new ManiaModKey4() });
            Assert.That(mania4kDs.CanonicalMods, Is.EqualTo("4K+DS"));

            // DifficultyAdjust deterministic setting order regardless of mod order.
            var da1 = ModStarRatingKey.Build(osu_ruleset, new Mod[]
            {
                new OsuModHardRock(),
                new OsuModDifficultyAdjust { ApproachRate = { Value = 9.5f }, CircleSize = { Value = 5f } }
            });
            var da2 = ModStarRatingKey.Build(osu_ruleset, new Mod[]
            {
                new OsuModDifficultyAdjust { CircleSize = { Value = 5f }, ApproachRate = { Value = 9.5f } },
                new OsuModHardRock()
            });
            Assert.That(da1, Is.EqualTo(da2));

            // Unseeded Random is not persistable; seeded Random is persistable.
            var unseededRd = ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModRandom() });
            var seededRd = ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModRandom { Seed = { Value = 12345 } } });
            Assert.That(unseededRd.IsPersistable, Is.False);
            Assert.That(seededRd.IsPersistable, Is.True);
        }

        [Test]
        public void TestBinaryRoundTripAndCorruptionResilience()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"torii_mod_stars_test_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var storage = new NativeStorage(tempDir);
                var calcVersions = new Dictionary<string, int>
                {
                    ["osu"] = 20260621,
                    ["taiko"] = 20260621,
                    ["fruits"] = 20260621,
                    ["mania"] = 20260621,
                };

                var dtKey = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime() });
                var taikoHrKey = ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModHardRock() });

                double exact1 = 6.12345678901234;
                double exact2 = 4.98765432109876;

                var store = new ModStarRatingStore();
                Assert.That(store.TrySet("hash_a", dtKey, 20260621, exact1, store.GetInvalidationEpoch("hash_a"), isStandardPreset: true), Is.True);
                Assert.That(store.TrySet("hash_b", taikoHrKey, 20260621, exact2, store.GetInvalidationEpoch("hash_b"), isStandardPreset: true), Is.True);
                store.Save(storage);

                var loaded = new ModStarRatingStore();
                loaded.Load(storage, calcVersions);

                Assert.That(loaded.TryGet("hash_a", dtKey, 20260621, out double out1), Is.True);
                Assert.That(out1, Is.EqualTo(exact1).Within(1e-12));
                Assert.That(loaded.TryGet("hash_b", taikoHrKey, 20260621, out double out2), Is.True);
                Assert.That(out2, Is.EqualTo(exact2).Within(1e-12));

                // Corruption: truncated file resets cleanly without throwing.
                string filePath = Path.Combine(tempDir, ModStarRatingStore.FILENAME);
                byte[] bytes = File.ReadAllBytes(filePath);
                File.WriteAllBytes(filePath, bytes[..(bytes.Length / 2)]);
                var corruptTruncated = new ModStarRatingStore();
                Assert.DoesNotThrow(() => corruptTruncated.Load(storage, calcVersions));
                Assert.That(corruptTruncated.TryGet("hash_a", dtKey, 20260621, out _), Is.False);

                // Corruption: bad magic resets cleanly.
                bytes[0] ^= 0xFF;
                File.WriteAllBytes(filePath, bytes);
                var corruptMagic = new ModStarRatingStore();
                Assert.DoesNotThrow(() => corruptMagic.Load(storage, calcVersions));
                Assert.That(corruptMagic.TryGet("hash_a", dtKey, 20260621, out _), Is.False);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [Test]
        public void TestStalenessVersionMismatchHashChangeAndInvalidationRace()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), $"torii_mod_stars_stale_{Guid.NewGuid():N}");
            Directory.CreateDirectory(tempDir);

            try
            {
                var storage = new NativeStorage(tempDir);
                var dtOsu = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime() });
                var hrTaiko = ModStarRatingKey.Build(taiko_ruleset, new Mod[] { new TaikoModHardRock() });

                var store = new ModStarRatingStore();
                Assert.That(store.TrySet("hash_1", dtOsu, 20260621, 7.25, store.GetInvalidationEpoch("hash_1"), isStandardPreset: true), Is.True);
                Assert.That(store.TrySet("hash_1", hrTaiko, 20260621, 5.50, store.GetInvalidationEpoch("hash_1"), isStandardPreset: true), Is.True);
                store.Save(storage);

                // Bump only osu calculator version: osu entries drop, taiko entries survive.
                var bumpedVersions = new Dictionary<string, int>
                {
                    ["osu"] = 20260701,
                    ["taiko"] = 20260621,
                    ["fruits"] = 20260621,
                    ["mania"] = 20260621,
                };
                var reloaded = new ModStarRatingStore();
                reloaded.Load(storage, bumpedVersions);

                Assert.That(reloaded.TryGet("hash_1", dtOsu, 20260701, out _), Is.False);
                Assert.That(reloaded.TryGet("hash_1", hrTaiko, 20260621, out double taikoStars), Is.True);
                Assert.That(taikoStars, Is.EqualTo(5.50));

                // Hash change misses automatically.
                Assert.That(reloaded.TryGet("hash_1_edited", hrTaiko, 20260621, out _), Is.False);

                // Invalidation-race guard: capture epoch, invalidate beatmap, late TrySet with old epoch must be rejected.
                var oldBeatmap = TestResources.CreateTestBeatmapSetInfo().Beatmaps[0];
                oldBeatmap.Hash = "hash_1";
                var newBeatmap = TestResources.CreateTestBeatmapSetInfo().Beatmaps[0];
                newBeatmap.Hash = "hash_1";

                long staleEpoch = reloaded.GetInvalidationEpoch("hash_1");
                reloaded.Invalidate(oldBeatmap, newBeatmap);

                Assert.That(reloaded.TryGet("hash_1", hrTaiko, 20260621, out _), Is.False);
                Assert.That(reloaded.TrySet("hash_1", hrTaiko, 20260621, 9.99, staleEpoch, isStandardPreset: true), Is.False);
                Assert.That(reloaded.TryGet("hash_1", hrTaiko, 20260621, out _), Is.False);

                // New epoch succeeds.
                long freshEpoch = reloaded.GetInvalidationEpoch("hash_1");
                Assert.That(reloaded.TrySet("hash_1", hrTaiko, 20260621, 5.75, freshEpoch, isStandardPreset: true), Is.True);
                Assert.That(reloaded.TryGet("hash_1", hrTaiko, 20260621, out double updated), Is.True);
                Assert.That(updated, Is.EqualTo(5.75));
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }

        [Test]
        public void TestLruEvictionKeepsPresetsAndCapsCustomCombos()
        {
            var store = new ModStarRatingStore();
            var preset = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime() });
            Assert.That(store.TrySet("hash_a", preset, 20260621, 6.5, store.GetInvalidationEpoch("hash_a"), isStandardPreset: true), Is.True);

            var customKeys = new List<ModComboKey>();

            for (int i = 0; i < ModStarRatingStore.MAX_CUSTOM_COMBOS + 5; i++)
            {
                double rate = 1.05 + i * 0.02;
                var key = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = rate } } });
                customKeys.Add(key);
                Assert.That(store.TrySet("hash_a", key, 20260621, 5.0 + i * 0.1, store.GetInvalidationEpoch("hash_a"), isStandardPreset: false), Is.True);
            }

            // Preset is never evicted.
            Assert.That(store.TryGet("hash_a", preset, 20260621, out double presetStars), Is.True);
            Assert.That(presetStars, Is.EqualTo(6.5));

            // Oldest custom combos were evicted; newest custom combo remains.
            Assert.That(store.TryGet("hash_a", customKeys[0], 20260621, out _), Is.False);
            Assert.That(store.TryGet("hash_a", customKeys[^1], 20260621, out _), Is.True);
        }

        [Test]
        public void TestSummaryTracksFileSizeCombosStaleFlagsAndClear()
        {
            string tempDir = Path.Combine(Path.GetTempPath(), "torii_mod_stars_summary_" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(tempDir);

            try
            {
                var storage = new NativeStorage(tempDir);
                var store = new ModStarRatingStore();
                var dtOsu = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime() });
                var dt125Osu = ModStarRatingKey.Build(osu_ruleset, new Mod[] { new OsuModDoubleTime { SpeedChange = { Value = 1.25 } } });

                Assert.That(store.LastSavedFileBytes, Is.Zero);

                store.TrySet("hash_1", dtOsu, 20260621, 6.25, store.GetInvalidationEpoch("hash_1"), isStandardPreset: true);
                store.TrySet("hash_1", dt125Osu, 20260620, 5.5, store.GetInvalidationEpoch("hash_1"), isStandardPreset: false);
                store.Save(storage);

                Assert.That(store.LastSavedFileBytes, Is.GreaterThan(0));
                long savedBytes = store.LastSavedFileBytes;

                var summary = store.GetSummary(
                    new Dictionary<string, int> { ["osu"] = 20260621 },
                    (rs, _) => rs == "osu" ? 10 : 0,
                    (rs, m) => rs == "osu" && m == "DT");
                Assert.That(summary.FileBytes, Is.EqualTo(savedBytes));
                Assert.That(summary.InternedBeatmapCount, Is.EqualTo(1));
                Assert.That(summary.Combos.Count, Is.EqualTo(2));

                Assert.That(summary.Combos[0].RulesetDisplayName, Is.EqualTo("Torii"));
                Assert.That(summary.Combos[0].CanonicalMods, Is.EqualTo("DT"));
                Assert.That(summary.Combos[0].IsStandardPreset, Is.True);
                Assert.That(summary.Combos[0].IsComplete, Is.True);
                Assert.That(summary.Combos[0].IsStale, Is.False);

                Assert.That(summary.Combos[1].DisplayModLabel, Is.EqualTo("DT(1.25x)"));
                Assert.That(summary.Combos[1].TotalEligible, Is.EqualTo(10));
                Assert.That(summary.Combos[1].IsComplete, Is.False);
                Assert.That(summary.Combos[1].IsStandardPreset, Is.False);
                Assert.That(summary.Combos[1].IsStale, Is.True);

                Assert.That(ModStarRatingKey.FormatRulesetDisplayName("osu"), Is.EqualTo("Torii"));
                Assert.That(ModStarRatingKey.FormatRulesetDisplayName("taiko"), Is.EqualTo("Torii Drums"));
                Assert.That(ModStarRatingKey.FormatRulesetDisplayName("fruits"), Is.EqualTo("Torii Fruits"));
                Assert.That(ModStarRatingKey.FormatRulesetDisplayName("mania"), Is.EqualTo("Torii Keys"));
                Assert.That(ModStarRatingKey.RulesetHasConverts("osu"), Is.False);
                Assert.That(ModStarRatingKey.RulesetHasConverts("taiko"), Is.True);

                using var config = new osu.Game.Configuration.OsuConfigManager(storage);
                var modeBindable = config.GetBindable<osu.Game.Configuration.StarRatingCalculationPerformanceMode>(osu.Game.Configuration.OsuSetting.ToriiStarRatingPerformanceMode);
                var threadsBindable = config.GetBindable<int>(osu.Game.Configuration.OsuSetting.ToriiStarRatingCustomThreads);
                Assert.That(modeBindable.Value, Is.EqualTo(osu.Game.Configuration.StarRatingCalculationPerformanceMode.Balanced));
                Assert.That(threadsBindable.Value, Is.GreaterThanOrEqualTo(1));

                // Reload preserves file byte size.
                var reloaded = new ModStarRatingStore();
                reloaded.Load(storage, new Dictionary<string, int> { ["osu"] = 20260621 });
                Assert.That(reloaded.LastSavedFileBytes, Is.EqualTo(savedBytes));

                reloaded.Clear(deleteFile: true, storage: storage);
                Assert.That(reloaded.LastSavedFileBytes, Is.Zero);
                Assert.That(storage.Exists(ModStarRatingStore.FILENAME), Is.False);
                Assert.That(reloaded.GetSummary(null).Combos, Is.Empty);
            }
            finally
            {
                if (Directory.Exists(tempDir))
                    Directory.Delete(tempDir, true);
            }
        }
    }
}
