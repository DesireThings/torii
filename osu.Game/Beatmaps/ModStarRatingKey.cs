// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using osu.Framework.Bindables;
using osu.Game.Configuration;
using osu.Game.Extensions;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Utils;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Canonical key identifying a ruleset and the difficulty-relevant subset of mods + settings.
    /// Non-difficulty mods (e.g. NF, SD, PF, SO, HD outside osu!) are stripped so equivalent combos share one entry.
    /// </summary>
    public readonly record struct ModComboKey(string RulesetShortName, string CanonicalMods, bool IsPersistable);

    public static class ModStarRatingKey
    {
        public static bool IsNoMod(ModComboKey key) => string.IsNullOrEmpty(key.CanonicalMods);

        public static bool RulesetHasConverts(string rulesetShortName)
            => !string.Equals(rulesetShortName, @"osu", StringComparison.Ordinal);

        public static string FormatRulesetDisplayName(string rulesetShortName) => rulesetShortName switch
        {
            @"osu" => @"Torii",
            @"taiko" => @"Torii Drums",
            @"fruits" => @"Torii Fruits",
            @"mania" => @"Torii Keys",
            _ => rulesetShortName,
        };

        public static string FormatDisplayLabel(ModComboKey key) => FormatDisplayLabel(key.CanonicalMods);

        public static string FormatDisplayLabel(string canonicalMods)
        {
            if (string.IsNullOrEmpty(canonicalMods))
                return @"No Mods";

            const string speed_prefix = @"(speed_change=";
            int idx = canonicalMods.IndexOf(speed_prefix, StringComparison.Ordinal);
            if (idx >= 0)
            {
                int end = canonicalMods.IndexOf(')', idx + speed_prefix.Length);
                if (end >= 0)
                {
                    string speedText = canonicalMods.Substring(idx + speed_prefix.Length, end - (idx + speed_prefix.Length));
                    canonicalMods = $@"{canonicalMods[..idx]}({speedText}x){canonicalMods[(end + 1)..]}";
                }
            }

            return canonicalMods.Replace(@"+", @" + ", StringComparison.Ordinal);
        }

        public static bool IsStandardPreset(ModComboKey key)
        {
            if (string.IsNullOrEmpty(key.CanonicalMods))
                return false;

            if (string.Equals(key.RulesetShortName, @"osu", StringComparison.Ordinal))
            {
                return key.CanonicalMods is @"DT" or @"HR" or @"HD" or @"HT" or @"EZ" or @"DT+HD" or @"HD+HR" or @"DT+HR";
            }

            return key.CanonicalMods is @"DT" or @"HR" or @"HT" or @"EZ" or @"DT+HR";
        }

        public static string GetBeatmapContentKey(IBeatmapInfo beatmap)
        {
            if (!string.IsNullOrEmpty(beatmap.Hash))
                return beatmap.Hash;

            if (!string.IsNullOrEmpty(beatmap.MD5Hash))
                return beatmap.MD5Hash;

            if (beatmap is BeatmapInfo localBeatmap)
                return localBeatmap.ID.ToString("N");

            return $@"{beatmap.DifficultyName}:{beatmap.StarRating}";
        }

        public static ModComboKey Build(IRulesetInfo ruleset, IEnumerable<Mod>? mods)
        {
            string rulesetShortName = string.IsNullOrEmpty(ruleset.ShortName) ? @"osu" : ruleset.ShortName;

            if (mods == null)
                return new ModComboKey(rulesetShortName, string.Empty, true);

            bool isOsu = string.Equals(rulesetShortName, @"osu", StringComparison.Ordinal);
            bool isPersistable = true;
            var tokens = new SortedSet<string>(StringComparer.Ordinal);

            foreach (var mod in ModUtils.FlattenMods(mods))
            {
                if (!isDifficultyRelevant(mod, isOsu))
                    continue;

                if (mod is IHasSeed seeded && seeded.Seed.Value == null)
                    isPersistable = false;

                string? token = formatModToken(mod);
                if (!string.IsNullOrEmpty(token))
                    tokens.Add(token);
            }

            string canonical = tokens.Count == 0 ? string.Empty : string.Join('+', tokens);
            return new ModComboKey(rulesetShortName, canonical, isPersistable);
        }

        /// <summary>
        /// Standard presets pre-calculated quietly in the background after startup for the active ruleset.
        /// </summary>
        public static IReadOnlyList<Mod[]> GetStandardPresets(Ruleset ruleset)
        {
            var presets = new List<Mod[]>();

            void addIfAvailable(params Mod?[] candidate)
            {
                if (candidate.All(m => m != null))
                    presets.Add(candidate.Select(m => m!).ToArray());
            }

            addIfAvailable(ruleset.CreateMod<ModDoubleTime>());
            addIfAvailable(ruleset.CreateMod<ModHardRock>());

            if (string.Equals(ruleset.RulesetInfo.ShortName, @"osu", StringComparison.Ordinal))
                addIfAvailable(ruleset.CreateMod<ModHidden>());

            addIfAvailable(ruleset.CreateMod<ModHalfTime>());
            addIfAvailable(ruleset.CreateMod<ModEasy>());

            if (string.Equals(ruleset.RulesetInfo.ShortName, @"osu", StringComparison.Ordinal))
            {
                addIfAvailable(ruleset.CreateMod<ModDoubleTime>(), ruleset.CreateMod<ModHidden>());
                addIfAvailable(ruleset.CreateMod<ModHardRock>(), ruleset.CreateMod<ModHidden>());
            }

            addIfAvailable(ruleset.CreateMod<ModDoubleTime>(), ruleset.CreateMod<ModHardRock>());

            return presets;
        }

        private static bool isDifficultyRelevant(Mod mod, bool isOsu)
        {
            if (mod is ModHidden or ModFlashlight or ModRelax or ModTouchDevice)
                return isOsu;

            if (mod is IApplicableToDifficulty
                or IApplicableToRate
                or IApplicableToBeatmapConverter
                or IApplicableAfterBeatmapConversion
                or IApplicableToBeatmapProcessor
                or IApplicableToBeatmap
                or IApplicableToHitObject
                or IAffectsDifficulty
                or ModClassic)
            {
                return true;
            }

            return false;
        }

        private static string? formatModToken(Mod mod)
        {
            switch (mod)
            {
                case ModDoubleTime:
                case ModNightcore:
                {
                    double speed = ((ModRateAdjust)mod).SpeedChange.Value;
                    if (Math.Abs(speed - 1.0) < 1e-6)
                        return null;

                    return Math.Abs(speed - 1.5) < 1e-6
                        ? @"DT"
                        : $@"DT(speed_change={speed.ToString("0.####", CultureInfo.InvariantCulture)})";
                }

                case ModHalfTime:
                case ModDaycore:
                {
                    double speed = ((ModRateAdjust)mod).SpeedChange.Value;
                    if (Math.Abs(speed - 1.0) < 1e-6)
                        return null;

                    return Math.Abs(speed - 0.75) < 1e-6
                        ? @"HT"
                        : $@"HT(speed_change={speed.ToString("0.####", CultureInfo.InvariantCulture)})";
                }
            }

            var settings = new SortedDictionary<string, string>(StringComparer.Ordinal);

            foreach (var (_, property) in mod.GetSettingsSourceProperties())
            {
                if (property.GetValue(mod) is not IBindable bindable || bindable.IsDefault)
                    continue;

                object value = bindable.GetUnderlyingSettingValue();
                string formatted = Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty;
                settings[property.Name.ToSnakeCase()] = formatted;
            }

            if (settings.Count == 0)
                return mod.Acronym;

            string joined = string.Join(',', settings.Select(kvp => $@"{kvp.Key}={kvp.Value}"));
            return $@"{mod.Acronym}({joined})";
        }
    }
}
