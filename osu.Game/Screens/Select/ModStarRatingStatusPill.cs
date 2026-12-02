// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Extensions;
using osu.Framework.Extensions.Color4Extensions;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Cursor;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Graphics.UserInterface;
using osu.Framework.Input.Events;
using osu.Framework.Localisation;
using osu.Framework.Threading;
using osu.Game.Beatmaps;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Overlays;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osuTK;

namespace osu.Game.Screens.Select
{
    public sealed partial class ModStarRatingStatusPill : OsuClickableContainer, IHasPopover, IHasTooltip
    {
        public bool Sheared { get; init; } = true;

        /// <summary>
        /// When true (Legacy Song Select), the pill is hidden unless an active sweep is running.
        /// </summary>
        public bool ShowOnlyWhenActiveSweep { get; init; }

        public Func<ModStarRatingStatusSnapshot>? StatusProvider { get; init; }
        public Func<ModStarRatingStoreSummary>? StoreSummaryProvider { get; init; }
        public Action<bool>? SetIdlePausedAction { get; init; }
        public Action? RequestManualSweepAction { get; init; }

        public LocalisableString TooltipText => isPopoverOpen ? default : tooltipText;

        internal ModStarRatingStatusSnapshot CurrentSnapshot { get; private set; } = ModStarRatingStatusSnapshot.Empty;
        internal string CurrentLabelText => label.Text.ToString();
        internal Anchor IconOrigin => icon.Origin;
        internal bool IsPopoverOpen => isPopoverOpen;

        [Resolved(canBeNull: true)]
        private BeatmapDifficultyCache? difficultyCache { get; set; }

        [Resolved]
        private OverlayColourProvider colourProvider { get; set; } = null!;

        [Resolved(canBeNull: true)]
        private IBindable<RulesetInfo>? boundRuleset { get; set; }

        [Resolved(canBeNull: true)]
        private IBindable<IReadOnlyList<Mod>>? boundMods { get; set; }

        private RulesetInfo? criteriaRuleset;
        private IReadOnlyList<Mod>? criteriaMods;
        private bool allowConverted;
        private bool sortUsesEffectiveStars;

        private Container shearedContainer = null!;
        private Box background = null!;
        private Box hoverLayer = null!;
        private Box progressFill = null!;
        private FillFlowContainer contentFlow = null!;
        private SpriteIcon icon = null!;
        private OsuSpriteText label = null!;
        private Circle idleDot = null!;

        private readonly List<IDisposable> themeBindings = new List<IDisposable>();
        private ScheduledDelegate? pollDelegate;
        private LocalisableString tooltipText;
        private bool hasInitialSnapshot;
        private bool isSpinning;
        private bool isPopoverOpen;

        public ModStarRatingStatusPill()
        {
            Height = 30f;
            AutoSizeAxes = Axes.X;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            Action = this.ShowPopover;

            Child = shearedContainer = new Container
            {
                AutoSizeAxes = Axes.X,
                RelativeSizeAxes = Axes.Y,
                CornerRadius = Sheared ? 5f : 6f,
                Masking = true,
                BorderThickness = 1.5f,
                BorderColour = colourProvider.Background3,
                Shear = Sheared ? OsuGame.SHEAR : Vector2.Zero,
                Children = new Drawable[]
                {
                    background = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = colourProvider.Background4,
                    },
                    hoverLayer = new Box
                    {
                        RelativeSizeAxes = Axes.Both,
                        Colour = colourProvider.Light4,
                        Alpha = 0,
                    },
                    progressFill = new Box
                    {
                        Anchor = Anchor.BottomLeft,
                        Origin = Anchor.BottomLeft,
                        RelativeSizeAxes = Axes.X,
                        Height = 2.5f,
                        Width = 0,
                        Alpha = 0,
                        Colour = colourProvider.Highlight1,
                    },
                    contentFlow = new FillFlowContainer
                    {
                        Anchor = Anchor.Centre,
                        Origin = Anchor.Centre,
                        AutoSizeAxes = Axes.Both,
                        Direction = FillDirection.Horizontal,
                        Spacing = new Vector2(5, 0),
                        Padding = new MarginPadding { Horizontal = 11 },
                        Shear = Sheared ? -OsuGame.SHEAR : Vector2.Zero,
                        Children = new Drawable[]
                        {
                            new Container
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Size = new Vector2(13),
                                Child = icon = new SpriteIcon
                                {
                                    Anchor = Anchor.Centre,
                                    Origin = Anchor.Centre,
                                    Size = new Vector2(13),
                                    Icon = FontAwesome.Solid.CheckCircle,
                                    Colour = colourProvider.Content2,
                                },
                            },
                            label = new OsuSpriteText
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Font = OsuFont.Style.Caption1.With(weight: FontWeight.SemiBold),
                                Colour = colourProvider.Content1,
                            },
                            idleDot = new Circle
                            {
                                Anchor = Anchor.CentreLeft,
                                Origin = Anchor.CentreLeft,
                                Size = new Vector2(6),
                                Alpha = 0,
                                Colour = colourProvider.Highlight1,
                            },
                        },
                    },
                },
            };

            themeBindings.Add(background.BindThemeColour(colourProvider, p => p.Background4));
            themeBindings.Add(hoverLayer.BindThemeColour(colourProvider, p => p.Light4));
            themeBindings.Add(label.BindThemeColour(colourProvider, p => p.Content1));
            themeBindings.Add(shearedContainer.BindThemeColour(colourProvider, (d, p) =>
            {
                bool isActive = CurrentSnapshot.State is ModStarRatingState.Scanning or ModStarRatingState.ActiveSweep;
                d.BorderColour = isActive ? p.Highlight1 : p.Background3;
            }));
            themeBindings.Add(icon.BindThemeColour(colourProvider, (d, p) =>
            {
                bool isActive = CurrentSnapshot.State is ModStarRatingState.Scanning or ModStarRatingState.ActiveSweep;
                d.Colour = isActive ? p.Highlight1 : p.Content2;
            }));
            themeBindings.Add(progressFill.BindThemeColour(colourProvider, (d, p) =>
            {
                bool isActive = CurrentSnapshot.State is ModStarRatingState.Scanning or ModStarRatingState.ActiveSweep;
                d.Colour = isActive ? p.Highlight1 : p.Content2.Opacity(0.65f);
            }));
            themeBindings.Add(idleDot.BindThemeColour(colourProvider, p => p.Highlight1));
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            if (difficultyCache != null)
                difficultyCache.ModStarRatingStateChanged += onStateChanged;

            if (ShowOnlyWhenActiveSweep)
                Alpha = 0;

            RefreshStatus();
        }

        public void UpdateCriteria(FilterCriteria? criteria)
        {
            criteriaRuleset = criteria?.Ruleset;
            criteriaMods = criteria?.Mods;
            allowConverted = criteria?.AllowConvertedBeatmaps ?? false;
            sortUsesEffectiveStars = criteria != null && (criteria.Sort == Filter.SortMode.Difficulty
                                                          || criteria.Group == Filter.GroupMode.Difficulty
                                                          || criteria.UserStarDifficulty.HasFilter);

            if (IsLoaded)
                RefreshStatus();
        }

        public void RefreshStatus()
        {
            var next = getSnapshot();
            bool changed = !hasInitialSnapshot || !next.Equals(CurrentSnapshot);
            CurrentSnapshot = next;
            hasInitialSnapshot = true;

            if (changed)
                applySnapshot(next);

            ensurePolling(next.IsAnyWorkRunning);
        }

        private ModStarRatingStatusSnapshot getSnapshot()
        {
            if (StatusProvider != null)
                return StatusProvider();

            var ruleset = criteriaRuleset ?? boundRuleset?.Value;
            var mods = criteriaMods ?? boundMods?.Value;

            return difficultyCache?.GetModStarRatingStatus(ruleset, mods, allowConverted, sortUsesEffectiveStars)
                   ?? ModStarRatingStatusSnapshot.Empty;
        }

        private ModStarRatingStoreSummary getStoreSummary()
        {
            if (StoreSummaryProvider != null)
                return StoreSummaryProvider();

            return difficultyCache?.GetModStarRatingStoreSummary() ?? ModStarRatingStoreSummary.Empty;
        }

        private void setIdlePaused(bool paused)
        {
            if (SetIdlePausedAction != null)
            {
                SetIdlePausedAction(paused);
                RefreshStatus();
                return;
            }

            difficultyCache?.SetCalculationPaused(paused);
        }

        private void requestManualSweep()
        {
            if (RequestManualSweepAction != null)
            {
                RequestManualSweepAction();
                RefreshStatus();
                return;
            }

            var ruleset = criteriaRuleset ?? boundRuleset?.Value;
            var mods = criteriaMods ?? boundMods?.Value;
            difficultyCache?.RequestManualSweep(ruleset, mods, allowConverted);
        }

        private void onStateChanged()
        {
            if (IsDisposed)
                return;

            Schedule(RefreshStatus);
        }

        private void ensurePolling(bool running)
        {
            if (running)
            {
                pollDelegate ??= Scheduler.AddDelayed(RefreshStatus, 300, true);
            }
            else
            {
                pollDelegate?.Cancel();
                pollDelegate = null;
            }
        }

        private void applySnapshot(ModStarRatingStatusSnapshot s)
        {
            bool isActive = s.State is ModStarRatingState.Scanning or ModStarRatingState.ActiveSweep;
            bool isBgRunning = s.IdleState == IdlePrecalcState.Running;

            if (ShowOnlyWhenActiveSweep)
            {
                Enabled.Value = isActive;
                this.FadeTo(isActive ? 1 : 0, 200, Easing.OutQuint);
            }

            shearedContainer.BorderColour = isActive ? colourProvider.Highlight1 : colourProvider.Background3;
            icon.Colour = isActive ? colourProvider.Highlight1 : colourProvider.Content2;

            switch (s.State)
            {
                case ModStarRatingState.Scanning:
                    icon.Icon = FontAwesome.Solid.Sync;
                    startSpin();
                    label.Text = @"Preparing";
                    break;

                case ModStarRatingState.ActiveSweep:
                    icon.Icon = FontAwesome.Solid.Sync;
                    startSpin();
                    int pct = s.CurrentTotal > 0 ? (int)Math.Floor(s.CurrentDone * 100.0 / s.CurrentTotal) : 0;
                    label.Text = $@"Calculating {pct}%";
                    break;

                case ModStarRatingState.ExactCached:
                case ModStarRatingState.ExactNative:
                    stopSpin();
                    icon.Icon = FontAwesome.Solid.CheckCircle;
                    label.Text = @"Exact";
                    break;

                case ModStarRatingState.Paused:
                    stopSpin();
                    icon.Icon = FontAwesome.Solid.PauseCircle;
                    label.Text = @"Paused";
                    break;

                case ModStarRatingState.SavedUnverified:
                case ModStarRatingState.NotStarted:
                    stopSpin();
                    icon.Icon = FontAwesome.Regular.Clock;
                    label.Text = @"Not ready";
                    break;

                case ModStarRatingState.LiveOnly:
                    stopSpin();
                    icon.Icon = FontAwesome.Solid.Bolt;
                    label.Text = @"Live only";
                    break;

                default:
                    stopSpin();
                    icon.Icon = FontAwesome.Solid.Database;
                    label.Text = string.Empty;
                    break;
            }

            bool hasText = !string.IsNullOrEmpty(label.Text.ToString());
            contentFlow.Padding = hasText ? new MarginPadding { Horizontal = 11 } : new MarginPadding { Horizontal = 9 };
            contentFlow.Spacing = hasText ? new Vector2(5, 0) : Vector2.Zero;
            label.Alpha = hasText ? 1 : 0;

            bool showBgDot = isBgRunning && s.State is ModStarRatingState.ExactCached or ModStarRatingState.ExactNative;
            if (showBgDot)
            {
                if (idleDot.Alpha == 0)
                    idleDot.FadeTo(1, 200).Then().FadeTo(0.35f, 700, Easing.InOutSine).Loop();
            }
            else
            {
                idleDot.ClearTransforms();
                idleDot.Alpha = 0;
            }

            if (isActive && s.ActiveProgressFraction is { } activeFraction)
            {
                progressFill.Colour = colourProvider.Highlight1;
                progressFill.Alpha = 1;
                progressFill.ResizeWidthTo((float)activeFraction, 150, Easing.OutQuint);
            }
            else if (isBgRunning && s.IdleProgressFraction is { } idleFraction)
            {
                progressFill.Colour = colourProvider.Content2.Opacity(0.65f);
                progressFill.Alpha = 1;
                progressFill.ResizeWidthTo((float)idleFraction, 150, Easing.OutQuint);
            }
            else
            {
                progressFill.Alpha = 0;
                progressFill.Width = 0;
            }

            tooltipText = buildTooltip(s);
        }

        private void startSpin()
        {
            if (isSpinning)
                return;

            isSpinning = true;
            icon.Spin(1200, RotationDirection.Clockwise);
        }

        private void stopSpin()
        {
            if (!isSpinning)
                return;

            isSpinning = false;
            icon.ClearTransforms();
            icon.Rotation = 0;
        }

        private static string buildTooltip(ModStarRatingStatusSnapshot s)
        {
            string primary = s.State switch
            {
                ModStarRatingState.Scanning =>
                    @"Preparing to calculate current mod ratings... Click for details.",
                ModStarRatingState.ActiveSweep =>
                    $@"Calculating current mod ratings for {s.DisplayModLabel}: {s.CurrentDone:N0} / {s.CurrentTotal:N0} maps ({(s.CurrentTotal > 0 ? (int)Math.Floor(s.CurrentDone * 100.0 / s.CurrentTotal) : 0)}%). Click for details.",
                ModStarRatingState.ExactCached =>
                    $@"Current mod ratings are exact ({s.CurrentTotal:N0} maps). Click for details.",
                ModStarRatingState.ExactNative =>
                    @"Using built-in star ratings (exact). Click for details.",
                ModStarRatingState.Paused =>
                    s.CurrentDone > 0 && s.CurrentTotal > 0
                        ? $@"Star rating calculation is paused ({s.CurrentDone:N0} / {s.CurrentTotal:N0} maps saved). Click to resume."
                        : @"Star rating calculation is paused. Click to resume.",
                ModStarRatingState.SavedUnverified =>
                    $@"Current mod ratings are not fully calculated yet ({s.SavedCountForCombo:N0} maps saved). Click for details.",
                ModStarRatingState.NotStarted =>
                    @"Current mod ratings have not been calculated yet. Click to start.",
                ModStarRatingState.LiveOnly =>
                    @"These mods are calculated live for visible maps only and cannot be saved.",
                _ => @"Mod star rating status. Click for details.",
            };

            if (s.IdleState == IdlePrecalcState.Running && !string.IsNullOrEmpty(s.IdleDisplayModLabel)
                && s.State is not (ModStarRatingState.Scanning or ModStarRatingState.ActiveSweep))
            {
                int bgPct = s.IdleTotal > 0 ? (int)Math.Floor(s.IdleDone * 100.0 / s.IdleTotal) : 0;
                return $@"{primary} Calculating {s.IdleDisplayModLabel} in background ({bgPct}%).";
            }

            return primary;
        }

        protected override bool OnHover(HoverEvent e)
        {
            hoverLayer.FadeTo(0.15f, 150, Easing.OutQuint);
            return base.OnHover(e);
        }

        protected override void OnHoverLost(HoverLostEvent e)
        {
            hoverLayer.FadeOut(200, Easing.OutQuint);
            base.OnHoverLost(e);
        }

        public Popover GetPopover()
        {
            var anchors = ShowOnlyWhenActiveSweep
                ? new[] { Anchor.TopCentre }
                : new[] { Anchor.BottomCentre };

            var popover = new ModStarRatingStatusPopover(
                colourProvider,
                anchors,
                getSnapshot,
                getStoreSummary,
                setIdlePaused,
                requestManualSweep);

            popover.State.BindValueChanged(v => isPopoverOpen = v.NewValue == Visibility.Visible, true);
            return popover;
        }

        protected override void Dispose(bool isDisposing)
        {
            if (isDisposing)
            {
                pollDelegate?.Cancel();
                pollDelegate = null;

                if (difficultyCache != null)
                    difficultyCache.ModStarRatingStateChanged -= onStateChanged;

                foreach (var binding in themeBindings)
                    binding.Dispose();

                themeBindings.Clear();
            }

            base.Dispose(isDisposing);
        }
    }
}
