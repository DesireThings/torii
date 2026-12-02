// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Linq;
using NUnit.Framework;
using osu.Framework.Allocation;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Testing;
using osu.Game.Beatmaps;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays;
using osu.Game.Screens.Select;
using osuTK;

namespace osu.Game.Tests.Visual.SongSelect
{
    [HeadlessTest]
    public partial class TestSceneModStarRatingStatusPill : OsuTestScene
    {
        [Cached]
        private readonly OverlayColourProvider colourProvider = new OverlayColourProvider(OverlayColourScheme.Red);

        private ModStarRatingStatusSnapshot currentSnapshot = ModStarRatingStatusSnapshot.Empty;
        private ModStarRatingStoreSummary currentSummary = ModStarRatingStoreSummary.Empty;
        private int manualSweepCalls;
        private bool? lastPausedArgument;

        private PopoverContainer popoverContainer = null!;
        private ModStarRatingStatusPill modernPill = null!;
        private ModStarRatingStatusPill legacyPill = null!;

        [SetUp]
        public void SetUp() => Schedule(() =>
        {
            manualSweepCalls = 0;
            lastPausedArgument = null;
            currentSnapshot = new ModStarRatingStatusSnapshot(
                @"osu",
                @"Torii",
                false,
                string.Empty,
                @"No Mods",
                false,
                true,
                ModStarRatingState.ExactNative,
                0,
                0,
                0,
                IdlePrecalcState.Idle,
                null,
                null,
                0,
                0,
                null,
                false);
            currentSummary = new ModStarRatingStoreSummary(
                ModStarRatingStore.FILENAME,
                1_321_200,
                DateTime.UtcNow,
                17_070,
                2_988_000,
                new[]
                {
                    new SavedComboSummary(@"osu", @"Torii", @"DT", @"DT", 17_070, 17_070, true, true, 20260621, false, DateTime.UtcNow),
                    new SavedComboSummary(@"osu", @"Torii", @"HD", @"HD", 11_879, 17_070, false, true, 20260621, false, DateTime.UtcNow),
                    new SavedComboSummary(@"osu", @"Torii", @"RX", @"RX", 17_070, 17_070, true, false, 20260621, false, DateTime.UtcNow),
                    new SavedComboSummary(@"osu", @"Torii", @"DT(speed_change=1.25)", @"DT(1.25x)", 420, 17_070, false, false, 20250101, true, DateTime.UtcNow),
                });

            Child = popoverContainer = new PopoverContainer
            {
                RelativeSizeAxes = Axes.Both,
                Children = new Drawable[]
                {
                    new FillFlowContainer
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        AutoSizeAxes = Axes.Both,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 12),
                        Children = new Drawable[]
                        {
                            modernPill = new ModStarRatingStatusPill
                            {
                                Sheared = true,
                                ShowOnlyWhenActiveSweep = false,
                                StatusProvider = () => currentSnapshot,
                                StoreSummaryProvider = () => currentSummary,
                                SetIdlePausedAction = paused =>
                                {
                                    lastPausedArgument = paused;
                                    currentSnapshot = currentSnapshot with
                                    {
                                        IsIdlePausedByUser = paused,
                                        IdleState = paused ? IdlePrecalcState.PausedByUser : IdlePrecalcState.Idle,
                                    };
                                },
                                RequestManualSweepAction = () => manualSweepCalls++,
                            },
                            legacyPill = new ModStarRatingStatusPill
                            {
                                Sheared = false,
                                ShowOnlyWhenActiveSweep = true,
                                StatusProvider = () => currentSnapshot,
                                StoreSummaryProvider = () => currentSummary,
                                SetIdlePausedAction = paused => lastPausedArgument = paused,
                                RequestManualSweepAction = () => manualSweepCalls++,
                            },
                        },
                    },
                },
            };
        });

        [Test]
        public void TestPillStateLabelsCentrePivotAndLegacyVisibility()
        {
            AddAssert("native NoMod shows Exact and hides legacy pill", () =>
                modernPill.CurrentLabelText == @"Exact"
                && modernPill.IconOrigin == Anchor.Centre
                && legacyPill.Alpha == 0
                && !modernPill.TooltipText.ToString().Contains(@"osu", StringComparison.OrdinalIgnoreCase));

            AddStep("set Scanning (Preparing) and ActiveSweep (Calculating 38%)", () =>
            {
                currentSnapshot = currentSnapshot with
                {
                    CanonicalMods = @"DT",
                    DisplayModLabel = @"DT",
                    State = ModStarRatingState.Scanning,
                };
                modernPill.RefreshStatus();
                Assert.That(modernPill.CurrentLabelText, Is.EqualTo(@"Preparing"));

                currentSnapshot = currentSnapshot with
                {
                    State = ModStarRatingState.ActiveSweep,
                    CurrentDone = 6_487,
                    CurrentTotal = 17_070,
                };
                modernPill.RefreshStatus();
                legacyPill.RefreshStatus();
            });

            AddUntilStep("modern and legacy pills show Calculating 38% without mod combo name", () =>
                modernPill.CurrentLabelText == @"Calculating 38%"
                && legacyPill.CurrentLabelText == @"Calculating 38%"
                && legacyPill.Alpha > 0.9f
                && !modernPill.TooltipText.ToString().Contains(@"osu", StringComparison.OrdinalIgnoreCase));

            AddStep("set ExactCached with background Running", () =>
            {
                currentSnapshot = currentSnapshot with
                {
                    State = ModStarRatingState.ExactCached,
                    CurrentDone = 17_070,
                    CurrentTotal = 17_070,
                    IdleState = IdlePrecalcState.Running,
                    IdleRulesetShortName = @"osu",
                    IdleDisplayModLabel = @"HR",
                    IdleDone = 3_414,
                    IdleTotal = 17_070,
                };
                modernPill.RefreshStatus();
                legacyPill.RefreshStatus();
            });

            AddUntilStep("modern shows Exact and legacy hides", () =>
                modernPill.CurrentLabelText == @"Exact"
                && legacyPill.Alpha < 0.05f);

            AddStep("set Paused, SavedUnverified and LiveOnly", () =>
            {
                currentSnapshot = currentSnapshot with { State = ModStarRatingState.Paused, IdleState = IdlePrecalcState.PausedByUser };
                modernPill.RefreshStatus();
                Assert.That(modernPill.CurrentLabelText, Is.EqualTo(@"Paused"));

                currentSnapshot = currentSnapshot with { State = ModStarRatingState.SavedUnverified, SavedCountForCombo = 312, IdleState = IdlePrecalcState.Idle };
                modernPill.RefreshStatus();
                Assert.That(modernPill.CurrentLabelText, Is.EqualTo(@"Not ready"));

                currentSnapshot = currentSnapshot with { State = ModStarRatingState.LiveOnly };
                modernPill.RefreshStatus();
                Assert.That(modernPill.CurrentLabelText, Is.EqualTo(@"Live only"));
            });
        }

        [Test]
        public void TestPopoverLayoutTooltipSuppressionAndNoOsuText()
        {
            AddStep("set NotStarted DT state and open popover", () =>
            {
                currentSnapshot = currentSnapshot with
                {
                    CanonicalMods = @"DT",
                    DisplayModLabel = @"DT",
                    State = ModStarRatingState.NotStarted,
                    IdleState = IdlePrecalcState.Running,
                    IdleRulesetShortName = @"osu",
                    IdleDisplayModLabel = @"HR",
                    IdleDone = 3_414,
                    IdleTotal = 17_070,
                    QueuedNextLabel = @"HT",
                };
                modernPill.RefreshStatus();
                modernPill.TriggerClick();
            });

            ModStarRatingStatusPopover? popover = null;

            AddUntilStep("popover opens below pill and suppresses tooltip", () =>
            {
                popover = popoverContainer.ChildrenOfType<ModStarRatingStatusPopover>().FirstOrDefault();
                return popover != null
                       && popover.IsLoaded
                       && modernPill.IsPopoverOpen
                       && string.IsNullOrEmpty(modernPill.TooltipText.ToString());
            });

            AddAssert("popover uses BottomCentre anchor, Torii names, redesigned Saved Ratings, and zero osu text", () =>
            {
                Assert.That(popover!.AllowableAnchors.ToArray(), Is.EqualTo(new[] { Anchor.BottomCentre }));

                var texts = popover.ChildrenOfType<OsuSpriteText>().Select(t => t.Text.ToString()).ToList();

                Assert.That(texts.Any(t => t == @"Current Mod Ratings"), Is.True);
                Assert.That(texts.Any(t => t == @"DT · Torii"), Is.True);
                Assert.That(texts.Any(t => t == @"Used for difficulty sorting"), Is.True);
                Assert.That(texts.Any(t => t == @"Torii"), Is.True);
                Assert.That(texts.Any(t => t == @"Standard"), Is.True);
                Assert.That(texts.Any(t => t == @"Custom"), Is.True);
                Assert.That(texts.Any(t => t == @"Outdated"), Is.True);
                Assert.That(texts.Any(t => t.Contains(@"1.26 MB", StringComparison.Ordinal)), Is.True);
                Assert.That(texts.Any(t => t.Contains(@"osu", StringComparison.OrdinalIgnoreCase)), Is.False,
                    $"Found forbidden 'osu' text in popover: {string.Join(" | ", texts.Where(t => t.Contains(@"osu", StringComparison.OrdinalIgnoreCase)))}");

                return true;
            });

            AddStep("click Calculate now and Pause all calculations buttons", () =>
            {
                var buttons = popover!.ChildrenOfType<RoundedButton>().ToList();
                var calcBtn = buttons.First(b => b.Text.ToString() == @"Calculate now");
                var pauseBtn = buttons.First(b => b.Text.ToString() == @"Pause all calculations");

                calcBtn.TriggerClick();
                pauseBtn.TriggerClick();
            });

            AddAssert("callbacks invoked", () => manualSweepCalls == 1 && lastPausedArgument == true);

            AddStep("switch OverlayColourProvider scheme live", () =>
            {
                colourProvider.ChangeColourScheme(OverlayColourScheme.Blue);
                colourProvider.ChangeColourScheme(OverlayColourScheme.Purple);
            });
        }
    }
}
