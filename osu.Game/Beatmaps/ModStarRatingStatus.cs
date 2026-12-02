// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;

namespace osu.Game.Beatmaps
{
    public enum ModStarRatingState
    {
        Unavailable,
        ExactNative,
        ExactCached,
        Scanning,
        ActiveSweep,
        SavedUnverified,
        NotStarted,
        Paused,
        LiveOnly,
    }

    public enum IdlePrecalcState
    {
        Disabled,
        Idle,
        Running,
        PausedByUser,
        PausedByGameplay,
        PausedByActiveSweep,
    }

    public readonly record struct ModStarRatingStatusSnapshot(
        string RulesetShortName,
        string RulesetDisplayName,
        bool RulesetSupportsConverts,
        string CanonicalMods,
        string DisplayModLabel,
        bool AllowConverted,
        bool SortUsesEffectiveStars,
        ModStarRatingState State,
        int CurrentDone,
        int CurrentTotal,
        int SavedCountForCombo,
        IdlePrecalcState IdleState,
        string? IdleRulesetShortName,
        string? IdleDisplayModLabel,
        int IdleDone,
        int IdleTotal,
        string? QueuedNextLabel,
        bool IsIdlePausedByUser)
    {
        public double? ActiveProgressFraction =>
            State == ModStarRatingState.ActiveSweep && CurrentTotal > 0
                ? Math.Clamp((double)CurrentDone / CurrentTotal, 0, 1)
                : null;

        public double? IdleProgressFraction =>
            IdleState == IdlePrecalcState.Running && IdleTotal > 0
                ? Math.Clamp((double)IdleDone / IdleTotal, 0, 1)
                : null;

        public bool IsAnyWorkRunning =>
            State is ModStarRatingState.Scanning or ModStarRatingState.ActiveSweep
            || IdleState == IdlePrecalcState.Running;

        public static ModStarRatingStatusSnapshot Empty { get; } = new ModStarRatingStatusSnapshot(
            @"osu",
            @"Torii",
            false,
            string.Empty,
            @"No Mods",
            false,
            false,
            ModStarRatingState.Unavailable,
            0,
            0,
            0,
            IdlePrecalcState.Disabled,
            null,
            null,
            0,
            0,
            null,
            false);
    }

    public readonly record struct SavedComboSummary(
        string RulesetShortName,
        string RulesetDisplayName,
        string CanonicalMods,
        string DisplayModLabel,
        int EntryCount,
        int TotalEligible,
        bool IsComplete,
        bool IsStandardPreset,
        int CalculatorVersion,
        bool IsStale,
        DateTime LastUsedUtc);

    public readonly record struct ModStarRatingStoreSummary(
        string FileName,
        long FileBytes,
        DateTime? LastSavedUtc,
        int InternedBeatmapCount,
        long EstimatedMemoryBytes,
        IReadOnlyList<SavedComboSummary> Combos)
    {
        public static ModStarRatingStoreSummary Empty { get; } = new ModStarRatingStoreSummary(
            ModStarRatingStore.FILENAME,
            0,
            null,
            0,
            0,
            Array.Empty<SavedComboSummary>());
    }
}
