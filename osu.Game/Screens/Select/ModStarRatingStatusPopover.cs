// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Threading;
using osu.Game.Beatmaps;
using osu.Game.Graphics;
using osu.Game.Graphics.Containers;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterfaceV2;
using osu.Game.Overlays;
using osuTK;

namespace osu.Game.Screens.Select
{
    public sealed partial class ModStarRatingStatusPopover : OsuPopover
    {
        private const float max_saved_scroll_height = 165f;
        private const float saved_row_height = 28f;
        private const float saved_row_spacing = 4f;
        private const float saved_group_header_height = 18f;

        private readonly OverlayColourProvider colourProvider;
        private readonly Func<ModStarRatingStatusSnapshot> getSnapshot;
        private readonly Func<ModStarRatingStoreSummary> getSummary;
        private readonly Action<bool> setCalculationPaused;
        private readonly Action requestManualSweep;

        private readonly List<IDisposable> themeBindings = new List<IDisposable>();
        private readonly List<IDisposable> comboRowBindings = new List<IDisposable>();

        private OsuSpriteText currentHeaderDetail = null!;
        private OsuSpriteText currentSortContext = null!;
        private OsuSpriteText currentStatusText = null!;
        private Container currentProgressContainer = null!;
        private Box currentProgressBar = null!;
        private RoundedButton calculateNowButton = null!;

        private OsuSpriteText idleStatusText = null!;
        private OsuSpriteText idleQueueText = null!;
        private Container idleProgressContainer = null!;
        private Box idleProgressBar = null!;
        private RoundedButton pauseResumeButton = null!;
        private OsuSpriteText pauseHintText = null!;

        private OsuSpriteText savedHeaderFileSize = null!;
        private OsuSpriteText diskStatValue = null!;
        private OsuSpriteText mapsStatValue = null!;
        private OsuSpriteText memoryStatValue = null!;
        private OsuScrollContainer combosScroll = null!;
        private FillFlowContainer combosFlow = null!;
        private OsuSpriteText emptyCombosText = null!;

        private ScheduledDelegate? refreshDelegate;
        private ModStarRatingStatusSnapshot lastSnapshot;
        private int lastComboSignature = -1;
        private long lastFileBytes = -1;
        private int lastInternedCount = -1;
        private bool hasRenderedOnce;

        public ModStarRatingStatusPopover(
            OverlayColourProvider colourProvider,
            Anchor[] allowableAnchors,
            Func<ModStarRatingStatusSnapshot> getSnapshot,
            Func<ModStarRatingStoreSummary> getSummary,
            Action<bool> setCalculationPaused,
            Action requestManualSweep)
        {
            this.colourProvider = colourProvider;
            this.getSnapshot = getSnapshot;
            this.getSummary = getSummary;
            this.setCalculationPaused = setCalculationPaused;
            this.requestManualSweep = requestManualSweep;

            AllowableAnchors = allowableAnchors;
        }

        [BackgroundDependencyLoader]
        private void load()
        {
            Content.Padding = new MarginPadding(12);

            themeBindings.Add(Background.BindThemeColour(colourProvider, p => p.Background4));
            themeBindings.Add(Arrow.BindThemeColour(colourProvider, p => p.Background4));

            Child = new FillFlowContainer
            {
                Width = 350,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 8),
                Children = new Drawable[]
                {
                    // Section 1: Current Mod Ratings
                    createSectionCard(
                        @"Current Mod Ratings",
                        new Drawable[]
                        {
                            currentHeaderDetail = createBodyText(isSecondary: false, bold: true),
                            currentSortContext = createBodyText(isSecondary: true),
                            currentStatusText = createBodyText(isSecondary: false),
                            createProgressBar(out currentProgressContainer, out currentProgressBar, colourProvider.Highlight1),
                            calculateNowButton = new RoundedButton
                            {
                                RelativeSizeAxes = Axes.X,
                                Height = 28,
                                Text = @"Calculate now",
                                Action = () =>
                                {
                                    requestManualSweep();
                                    refresh();
                                },
                            },
                        }),

                    // Section 2: Background Calculation & Global Pause
                    createSectionCard(
                        @"Background Calculation",
                        new Drawable[]
                        {
                            idleStatusText = createBodyText(isSecondary: false),
                            idleQueueText = createBodyText(isSecondary: true),
                            createProgressBar(out idleProgressContainer, out idleProgressBar, colourProvider.Content2),
                            pauseResumeButton = new RoundedButton
                            {
                                RelativeSizeAxes = Axes.X,
                                Height = 28,
                                Text = @"Pause all calculations",
                                Action = () =>
                                {
                                    setCalculationPaused(!lastSnapshot.IsIdlePausedByUser);
                                    refresh();
                                },
                            },
                            pauseHintText = createBodyText(isSecondary: true),
                        }),

                    // Section 3: Redesigned Saved Ratings card
                    createSavedRatingsCard(),
                },
            };

            pauseHintText.Text = @"Stops or resumes both current and background calculations for this session.";
            emptyCombosText.Text = @"No saved mod ratings yet.";

            themeBindings.Add(currentProgressBar.BindThemeColour(colourProvider, p => p.Highlight1));
            themeBindings.Add(idleProgressBar.BindThemeColour(colourProvider, p => p.Content2));
            themeBindings.Add(calculateNowButton.BindThemeColour(colourProvider, (b, p) => b.BackgroundColour = p.Highlight1));
            themeBindings.Add(pauseResumeButton.BindThemeColour(colourProvider, (b, p) => b.BackgroundColour = p.Background2));
        }

        private Container createSavedRatingsCard()
        {
            var cardBackground = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = colourProvider.Background3,
            };
            themeBindings.Add(cardBackground.BindThemeColour(colourProvider, p => p.Background3));

            var titleText = new OsuSpriteText
            {
                Anchor = Anchor.CentreLeft,
                Origin = Anchor.CentreLeft,
                Text = @"Saved Ratings",
                Font = OsuFont.Style.Body.With(weight: FontWeight.SemiBold),
                Colour = colourProvider.Content1,
            };
            themeBindings.Add(titleText.BindThemeColour(colourProvider, p => p.Content1));

            var fileBadgeBg = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = colourProvider.Background4,
            };
            themeBindings.Add(fileBadgeBg.BindThemeColour(colourProvider, p => p.Background4));

            savedHeaderFileSize = new OsuSpriteText
            {
                Anchor = Anchor.Centre,
                Origin = Anchor.Centre,
                Font = OsuFont.Style.Caption2.With(weight: FontWeight.SemiBold),
                Colour = colourProvider.Content2,
                Padding = new MarginPadding { Horizontal = 7, Vertical = 2 },
            };
            themeBindings.Add(savedHeaderFileSize.BindThemeColour(colourProvider, p => p.Content2));

            var headerRow = new Container
            {
                RelativeSizeAxes = Axes.X,
                Height = 20,
                Children = new Drawable[]
                {
                    titleText,
                    new Container
                    {
                        Anchor = Anchor.CentreRight,
                        Origin = Anchor.CentreRight,
                        AutoSizeAxes = Axes.Both,
                        CornerRadius = 4,
                        Masking = true,
                        Children = new Drawable[]
                        {
                            fileBadgeBg,
                            savedHeaderFileSize,
                        },
                    },
                },
            };

            var statsGrid = new GridContainer
            {
                RelativeSizeAxes = Axes.X,
                Height = 36,
                ColumnDimensions = new[]
                {
                    new Dimension(),
                    new Dimension(GridSizeMode.Absolute, 5),
                    new Dimension(),
                    new Dimension(GridSizeMode.Absolute, 5),
                    new Dimension(),
                },
                Content = new[]
                {
                    new[]
                    {
                        createStatTile(@"On disk", out diskStatValue),
                        Empty(),
                        createStatTile(@"Maps", out mapsStatValue),
                        Empty(),
                        createStatTile(@"Memory", out memoryStatValue),
                    },
                },
            };

            emptyCombosText = createBodyText(isSecondary: true);

            combosScroll = new OsuScrollContainer
            {
                RelativeSizeAxes = Axes.X,
                Height = saved_row_height,
                Child = combosFlow = new FillFlowContainer
                {
                    RelativeSizeAxes = Axes.X,
                    AutoSizeAxes = Axes.Y,
                    Direction = FillDirection.Vertical,
                    Spacing = new Vector2(0, saved_row_spacing),
                },
            };

            var footerHint = createBodyText(isSecondary: true);
            footerHint.Font = OsuFont.Style.Caption2;
            footerHint.Text = $@"{ModStarRatingStore.FILENAME} · Speed in Settings → Torii · Reset in Maintenance";

            return new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                CornerRadius = 8,
                Masking = true,
                Children = new Drawable[]
                {
                    cardBackground,
                    new FillFlowContainer
                    {
                        RelativeSizeAxes = Axes.X,
                        AutoSizeAxes = Axes.Y,
                        Direction = FillDirection.Vertical,
                        Spacing = new Vector2(0, 7),
                        Padding = new MarginPadding(10),
                        Children = new Drawable[]
                        {
                            headerRow,
                            statsGrid,
                            emptyCombosText,
                            combosScroll,
                            footerHint,
                        },
                    },
                },
            };
        }

        private Container createStatTile(string labelText, out OsuSpriteText valueText)
        {
            var bg = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = colourProvider.Background4,
            };
            themeBindings.Add(bg.BindThemeColour(colourProvider, p => p.Background4));

            var title = new OsuSpriteText
            {
                Anchor = Anchor.TopCentre,
                Origin = Anchor.TopCentre,
                Text = labelText,
                Font = OsuFont.Style.Caption2,
                Colour = colourProvider.Content2,
            };
            themeBindings.Add(title.BindThemeColour(colourProvider, p => p.Content2));

            valueText = new OsuSpriteText
            {
                Anchor = Anchor.BottomCentre,
                Origin = Anchor.BottomCentre,
                Font = OsuFont.Style.Caption1.With(weight: FontWeight.SemiBold),
                Colour = colourProvider.Content1,
            };
            themeBindings.Add(valueText.BindThemeColour(colourProvider, p => p.Content1));

            return new Container
            {
                RelativeSizeAxes = Axes.Both,
                CornerRadius = 6,
                Masking = true,
                Children = new Drawable[]
                {
                    bg,
                    new Container
                    {
                        RelativeSizeAxes = Axes.Both,
                        Padding = new MarginPadding { Horizontal = 6, Vertical = 4 },
                        Children = new Drawable[] { title, valueText },
                    },
                },
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();
            refresh();
        }

        protected override void UpdateState(ValueChangedEvent<Visibility> state)
        {
            base.UpdateState(state);

            if (state.NewValue == Visibility.Visible)
            {
                refresh();
                refreshDelegate ??= Scheduler.AddDelayed(refresh, 500, true);
            }
            else
            {
                refreshDelegate?.Cancel();
                refreshDelegate = null;
            }
        }

        private Container createSectionCard(string title, Drawable[] children)
        {
            var cardBackground = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = colourProvider.Background3,
            };
            themeBindings.Add(cardBackground.BindThemeColour(colourProvider, p => p.Background3));

            var titleText = new OsuSpriteText
            {
                Text = title,
                Font = OsuFont.Style.Body.With(weight: FontWeight.SemiBold),
                Colour = colourProvider.Content1,
            };
            themeBindings.Add(titleText.BindThemeColour(colourProvider, p => p.Content1));

            var flow = new FillFlowContainer
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                Direction = FillDirection.Vertical,
                Spacing = new Vector2(0, 6),
                Padding = new MarginPadding(10),
                Child = titleText,
            };
            flow.AddRange(children);

            return new Container
            {
                RelativeSizeAxes = Axes.X,
                AutoSizeAxes = Axes.Y,
                CornerRadius = 8,
                Masking = true,
                Children = new Drawable[]
                {
                    cardBackground,
                    flow,
                },
            };
        }

        private OsuSpriteText createBodyText(bool isSecondary, bool bold = false)
        {
            var text = new TruncatingSpriteText
            {
                RelativeSizeAxes = Axes.X,
                Font = bold ? OsuFont.Style.Caption1.With(weight: FontWeight.SemiBold) : OsuFont.Style.Caption1,
                Colour = isSecondary ? colourProvider.Content2 : colourProvider.Content1,
            };

            themeBindings.Add(text.BindThemeColour(colourProvider, isSecondary ? p => p.Content2 : p => p.Content1));
            return text;
        }

        private Container createProgressBar(out Container container, out Box bar, Colour4 initialColour)
        {
            var track = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = colourProvider.Background5,
            };
            themeBindings.Add(track.BindThemeColour(colourProvider, p => p.Background5));

            bar = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Width = 0,
                Colour = initialColour,
            };

            return container = new Container
            {
                RelativeSizeAxes = Axes.X,
                Height = 5,
                CornerRadius = 2.5f,
                Masking = true,
                Children = new Drawable[] { track, bar },
            };
        }

        private void refresh()
        {
            if (IsDisposed)
                return;

            var s = getSnapshot();
            if (!hasRenderedOnce || !s.Equals(lastSnapshot))
            {
                lastSnapshot = s;
                applySnapshot(s);
            }

            var summary = getSummary();
            int comboSig = computeComboSignature(summary);
            if (!hasRenderedOnce || summary.FileBytes != lastFileBytes || summary.InternedBeatmapCount != lastInternedCount || comboSig != lastComboSignature)
            {
                lastFileBytes = summary.FileBytes;
                lastInternedCount = summary.InternedBeatmapCount;
                lastComboSignature = comboSig;
                applySummary(summary);
            }

            hasRenderedOnce = true;
        }

        private void applySnapshot(ModStarRatingStatusSnapshot s)
        {
            currentHeaderDetail.Text = $@"{s.DisplayModLabel} · {s.RulesetDisplayName}";

            string sortContext = s.SortUsesEffectiveStars
                ? @"Used for difficulty sorting"
                : @"Not currently sorting by difficulty";

            if (s.RulesetSupportsConverts)
                sortContext += s.AllowConverted ? @" · Including converted maps" : @" · Mode maps only";

            currentSortContext.Text = sortContext;

            currentStatusText.Text = s.State switch
            {
                ModStarRatingState.Scanning => @"Preparing library list...",
                ModStarRatingState.ActiveSweep => formatProgress(@"Calculating", s.CurrentDone, s.CurrentTotal),
                ModStarRatingState.ExactCached => $@"Exact ({s.CurrentTotal:N0} / {s.CurrentTotal:N0} maps ready)",
                ModStarRatingState.ExactNative => @"Exact (using built-in star ratings)",
                ModStarRatingState.Paused =>
                    s.CurrentDone > 0 && s.CurrentTotal > 0
                        ? $@"Paused ({s.CurrentDone:N0} / {s.CurrentTotal:N0} maps saved)"
                        : @"Paused before finishing",
                ModStarRatingState.SavedUnverified => $@"Saved: {s.SavedCountForCombo:N0} maps (remaining uncalculated)",
                ModStarRatingState.NotStarted => @"Not calculated yet",
                ModStarRatingState.LiveOnly => @"Live only (unseeded mod cannot be saved)",
                _ => @"Unavailable",
            };

            if (s.ActiveProgressFraction is { } activeFraction)
            {
                currentProgressContainer.Show();
                currentProgressBar.ResizeWidthTo((float)activeFraction, 150, Easing.OutQuint);
            }
            else
            {
                currentProgressContainer.Hide();
            }

            if (s.State == ModStarRatingState.Paused)
            {
                calculateNowButton.Text = @"Resume calculation";
                calculateNowButton.Show();
            }
            else if (s.State is ModStarRatingState.NotStarted or ModStarRatingState.SavedUnverified)
            {
                calculateNowButton.Text = @"Calculate now";
                calculateNowButton.Show();
            }
            else
            {
                calculateNowButton.Hide();
            }

            idleStatusText.Text = s.IdleState switch
            {
                IdlePrecalcState.Running => formatProgress($@"Calculating in background: {s.IdleDisplayModLabel}", s.IdleDone, s.IdleTotal),
                IdlePrecalcState.PausedByUser => @"Paused — all star rating calculations are stopped for this session.",
                IdlePrecalcState.PausedByActiveSweep => @"Focused on current mods (background queue resumes automatically)",
                IdlePrecalcState.PausedByGameplay => @"Paused automatically during gameplay.",
                IdlePrecalcState.Idle => $@"All standard mod combinations for {s.RulesetDisplayName} are up to date.",
                _ => @"Background calculation disabled.",
            };

            if (!string.IsNullOrEmpty(s.QueuedNextLabel) && s.IdleState == IdlePrecalcState.Running)
            {
                idleQueueText.Text = $@"Next in queue: {s.QueuedNextLabel}";
                idleQueueText.Show();
            }
            else
            {
                idleQueueText.Hide();
            }

            if (s.IdleProgressFraction is { } idleFraction)
            {
                idleProgressContainer.Show();
                idleProgressBar.ResizeWidthTo((float)idleFraction, 150, Easing.OutQuint);
            }
            else
            {
                idleProgressContainer.Hide();
            }

            pauseResumeButton.Text = s.IsIdlePausedByUser ? @"Resume all calculations" : @"Pause all calculations";
        }

        private void applySummary(ModStarRatingStoreSummary summary)
        {
            string fileFormatted = FormatBytes(summary.FileBytes);
            savedHeaderFileSize.Text = fileFormatted;
            diskStatValue.Text = fileFormatted;
            mapsStatValue.Text = $@"{summary.InternedBeatmapCount:N0}";
            memoryStatValue.Text = FormatBytes(summary.EstimatedMemoryBytes);

            foreach (var b in comboRowBindings)
                b.Dispose();
            comboRowBindings.Clear();
            combosFlow.Clear();

            if (summary.Combos.Count == 0)
            {
                emptyCombosText.Show();
                combosScroll.Hide();
                return;
            }

            emptyCombosText.Hide();
            combosScroll.Show();

            float totalContentHeight = 0f;
            int groupCount = 0;

            foreach (var group in summary.Combos.GroupBy(c => c.RulesetDisplayName))
            {
                groupCount++;
                var groupHeader = new OsuSpriteText
                {
                    Font = OsuFont.Style.Caption2.With(weight: FontWeight.SemiBold),
                    Colour = colourProvider.Content2,
                    Text = group.Key,
                    Margin = new MarginPadding { Top = groupCount == 1 ? 0 : 4, Left = 2 },
                };
                comboRowBindings.Add(groupHeader.BindThemeColour(colourProvider, p => p.Content2));
                combosFlow.Add(groupHeader);
                totalContentHeight += saved_group_header_height + (groupCount == 1 ? 0 : 4) + saved_row_spacing;

                foreach (var combo in group)
                {
                    combosFlow.Add(createSavedComboRow(combo));
                    totalContentHeight += saved_row_height + saved_row_spacing;
                }
            }

            combosScroll.Height = Math.Min(max_saved_scroll_height, Math.Max(saved_row_height, totalContentHeight - saved_row_spacing));
        }

        private Container createSavedComboRow(SavedComboSummary combo)
        {
            var rowBg = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = colourProvider.Background4,
            };
            comboRowBindings.Add(rowBg.BindThemeColour(colourProvider, p => p.Background4));

            var modLabel = new OsuSpriteText
            {
                Anchor = Anchor.CentreLeft,
                Origin = Anchor.CentreLeft,
                Font = OsuFont.Style.Caption1.With(weight: FontWeight.SemiBold),
                Colour = colourProvider.Content1,
                Text = combo.DisplayModLabel,
            };
            comboRowBindings.Add(modLabel.BindThemeColour(colourProvider, p => p.Content1));

            string tagText = combo.IsStale
                ? @"Outdated"
                : (combo.IsStandardPreset ? @"Standard" : @"Custom");

            var tagBg = new Box
            {
                RelativeSizeAxes = Axes.Both,
                Colour = combo.IsStale ? Colour4.OrangeRed.Opacity(0.25f) : colourProvider.Background2,
            };
            if (!combo.IsStale)
                comboRowBindings.Add(tagBg.BindThemeColour(colourProvider, p => p.Background2));

            var tagLabel = new OsuSpriteText
            {
                Anchor = Anchor.Centre,
                Origin = Anchor.Centre,
                Font = OsuFont.Style.Caption2,
                Colour = combo.IsStale ? Colour4.OrangeRed : colourProvider.Content2,
                Text = tagText,
                Padding = new MarginPadding { Horizontal = 5, Vertical = 1 },
            };
            if (!combo.IsStale)
                comboRowBindings.Add(tagLabel.BindThemeColour(colourProvider, p => p.Content2));

            var leftFlow = new FillFlowContainer
            {
                Anchor = Anchor.CentreLeft,
                Origin = Anchor.CentreLeft,
                AutoSizeAxes = Axes.Both,
                Direction = FillDirection.Horizontal,
                Spacing = new Vector2(6, 0),
                Children = new Drawable[]
                {
                    modLabel,
                    new Container
                    {
                        Anchor = Anchor.CentreLeft,
                        Origin = Anchor.CentreLeft,
                        AutoSizeAxes = Axes.Both,
                        CornerRadius = 3,
                        Masking = true,
                        Children = new Drawable[] { tagBg, tagLabel },
                    },
                },
            };

            Drawable rightContent;

            if (combo.IsComplete)
            {
                var checkIcon = new SpriteIcon
                {
                    Anchor = Anchor.CentreLeft,
                    Origin = Anchor.CentreLeft,
                    Size = new Vector2(10),
                    Icon = FontAwesome.Solid.Check,
                    Colour = colourProvider.Highlight1,
                };
                comboRowBindings.Add(checkIcon.BindThemeColour(colourProvider, p => p.Highlight1));

                var countText = new OsuSpriteText
                {
                    Anchor = Anchor.CentreLeft,
                    Origin = Anchor.CentreLeft,
                    Font = OsuFont.Style.Caption1,
                    Colour = colourProvider.Content1,
                    Text = $@"{combo.EntryCount:N0}",
                };
                comboRowBindings.Add(countText.BindThemeColour(colourProvider, p => p.Content1));

                rightContent = new FillFlowContainer
                {
                    Anchor = Anchor.CentreRight,
                    Origin = Anchor.CentreRight,
                    AutoSizeAxes = Axes.Both,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(4, 0),
                    Children = new Drawable[] { checkIcon, countText },
                };
            }
            else if (combo.TotalEligible > 0)
            {
                int pct = (int)Math.Floor(combo.EntryCount * 100.0 / combo.TotalEligible);
                var partialText = new OsuSpriteText
                {
                    Anchor = Anchor.CentreRight,
                    Origin = Anchor.CentreRight,
                    Font = OsuFont.Style.Caption2,
                    Colour = colourProvider.Content2,
                    Text = $@"{combo.EntryCount:N0} / {combo.TotalEligible:N0} ({pct}%)",
                };
                comboRowBindings.Add(partialText.BindThemeColour(colourProvider, p => p.Content2));
                rightContent = partialText;
            }
            else
            {
                var countText = new OsuSpriteText
                {
                    Anchor = Anchor.CentreRight,
                    Origin = Anchor.CentreRight,
                    Font = OsuFont.Style.Caption1,
                    Colour = colourProvider.Content2,
                    Text = $@"{combo.EntryCount:N0}",
                };
                comboRowBindings.Add(countText.BindThemeColour(colourProvider, p => p.Content2));
                rightContent = countText;
            }

            var children = new List<Drawable>
            {
                rowBg,
                new Container
                {
                    RelativeSizeAxes = Axes.Both,
                    Padding = new MarginPadding { Horizontal = 8 },
                    Children = new Drawable[] { leftFlow, rightContent },
                },
            };

            if (!combo.IsComplete && combo.TotalEligible > 0)
            {
                float frac = Math.Clamp((float)combo.EntryCount / combo.TotalEligible, 0, 1);
                var rowProgress = new Box
                {
                    Anchor = Anchor.BottomLeft,
                    Origin = Anchor.BottomLeft,
                    RelativeSizeAxes = Axes.X,
                    Height = 2f,
                    Width = frac,
                    Colour = colourProvider.Highlight1,
                };
                comboRowBindings.Add(rowProgress.BindThemeColour(colourProvider, p => p.Highlight1));
                children.Add(rowProgress);
            }

            return new Container
            {
                RelativeSizeAxes = Axes.X,
                Height = saved_row_height,
                CornerRadius = 5,
                Masking = true,
                Children = children,
            };
        }

        private static string formatProgress(string prefix, int done, int total)
        {
            int pct = total > 0 ? (int)Math.Floor(done * 100.0 / total) : 0;
            return $@"{prefix}: {done:N0} / {total:N0} ({pct}%)";
        }

        private static int computeComboSignature(ModStarRatingStoreSummary summary)
        {
            var hc = new HashCode();
            hc.Add(summary.Combos.Count);
            foreach (var c in summary.Combos)
            {
                hc.Add(c.RulesetShortName);
                hc.Add(c.CanonicalMods);
                hc.Add(c.EntryCount);
                hc.Add(c.TotalEligible);
                hc.Add(c.IsComplete);
                hc.Add(c.IsStale);
            }
            return hc.ToHashCode();
        }

        internal static string FormatBytes(long bytes)
        {
            if (bytes < 1024)
                return $@"{bytes} B";
            if (bytes < 1024 * 1024)
                return $@"{(bytes / 1024.0).ToString(@"0.0", CultureInfo.InvariantCulture)} KB";
            return $@"{(bytes / (1024.0 * 1024.0)).ToString(@"0.00", CultureInfo.InvariantCulture)} MB";
        }

        protected override void Dispose(bool isDisposing)
        {
            if (isDisposing)
            {
                refreshDelegate?.Cancel();
                refreshDelegate = null;

                foreach (var binding in comboRowBindings)
                    binding.Dispose();
                comboRowBindings.Clear();

                foreach (var binding in themeBindings)
                    binding.Dispose();
                themeBindings.Clear();
            }

            base.Dispose(isDisposing);
        }
    }
}
