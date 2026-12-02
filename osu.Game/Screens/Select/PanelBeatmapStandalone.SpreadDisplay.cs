// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.Linq;
using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Graphics.Containers;
using osu.Framework.Graphics.Shapes;
using osu.Framework.Graphics.Sprites;
using osu.Framework.Input.Events;
using osu.Game.Beatmaps;
using osu.Game.Configuration;
using osu.Game.Graphics;
using osu.Game.Graphics.Sprites;
using osu.Game.Graphics.UserInterface;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osuTK;

namespace osu.Game.Screens.Select
{
    public partial class PanelBeatmapStandalone
    {
        public partial class SpreadDisplay : OsuAnimatedButton
        {
            public Bindable<BeatmapInfo?> Beatmap { get; } = new Bindable<BeatmapInfo?>();
            public Bindable<StarDifficulty> StarDifficulty { get; } = new Bindable<StarDifficulty>();
            public BindableBool Selected { get; } = new BindableBool();

            protected override Colour4 DimColour => Colour4.White;

            private readonly IBindable<BeatmapSetInfo?> scopedBeatmapSet = new Bindable<BeatmapSetInfo?>();
            private readonly Bindable<bool> showConvertedBeatmaps = new Bindable<bool>();

            private const double transition_duration = 200;

            [Resolved]
            private ISongSelect? songSelect { get; set; }

            [Resolved]
            private Bindable<RulesetInfo> ruleset { get; set; } = null!;

            [Resolved]
            private OsuColour colours { get; set; } = null!;

            [Resolved(CanBeNull = true)]
            private BeatmapDifficultyCache? difficultyCache { get; set; }

            [Resolved(CanBeNull = true)]
            private IBindable<IReadOnlyList<Mod>>? mods { get; set; }

            private FillFlowContainer preceding = null!;
            public Circle Current { get; private set; } = null!;
            private FillFlowContainer succeeding = null!;

            private OsuSpriteText countText = null!;
            private SpriteIcon icon = null!;

            public SpreadDisplay()
            {
                AutoSizeAxes = Axes.X;
                RelativeSizeAxes = Axes.Y;
                Content.CornerRadius = 5;

                Action = () =>
                {
                    if (Beatmap.Value != null)
                        songSelect?.ScopeToBeatmapSet(Beatmap.Value.BeatmapSet!);
                };
            }

            [BackgroundDependencyLoader]
            private void load(OsuConfigManager configManager)
            {
                Add(new FillFlowContainer
                {
                    AutoSizeAxes = Axes.Both,
                    Anchor = Anchor.CentreLeft,
                    Origin = Anchor.CentreLeft,
                    Direction = FillDirection.Horizontal,
                    Spacing = new Vector2(5),
                    Padding = new MarginPadding { Horizontal = 5 },
                    Children = new Drawable[]
                    {
                        new FillFlowContainer
                        {
                            AutoSizeAxes = Axes.Both,
                            Direction = FillDirection.Horizontal,
                            Spacing = new Vector2(2),
                            Children = new Drawable[]
                            {
                                preceding = new FillFlowContainer
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    AutoSizeAxes = Axes.Both,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(1),
                                    Alpha = 0.5f,
                                },
                                Current = new Circle
                                {
                                    Size = new Vector2(7, 12),
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                },
                                succeeding = new FillFlowContainer
                                {
                                    Anchor = Anchor.CentreLeft,
                                    Origin = Anchor.CentreLeft,
                                    AutoSizeAxes = Axes.Both,
                                    Direction = FillDirection.Horizontal,
                                    Spacing = new Vector2(1),
                                    Alpha = 0.5f,
                                }
                            }
                        },
                        countText = new OsuSpriteText
                        {
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            Font = OsuFont.Style.Caption2,
                        },
                        icon = new SpriteIcon
                        {
                            Size = new Vector2(12),
                            Anchor = Anchor.CentreLeft,
                            Origin = Anchor.CentreLeft,
                            Icon = FontAwesome.Solid.Eye,
                            Alpha = 0,
                        }
                    }
                });

                if (songSelect != null)
                    scopedBeatmapSet.BindTo(songSelect.ScopedBeatmapSet);

                configManager.BindWith(OsuSetting.ShowConvertedBeatmaps, showConvertedBeatmaps);
            }

            protected override void LoadComplete()
            {
                base.LoadComplete();

                Beatmap.BindValueChanged(_ => updateBeatmap());
                StarDifficulty.BindValueChanged(_ => updateBeatmap());
                mods?.BindValueChanged(_ => updateBeatmap());
                showConvertedBeatmaps.BindValueChanged(_ => updateBeatmap());
                scopedBeatmapSet.BindValueChanged(_ => updateBeatmap(), true);
                Selected.BindValueChanged(_ => updateEnabled());
                scopedBeatmapSet.BindDisabledChanged(_ => updateEnabled(), true);
                Enabled.BindValueChanged(_ => updateAppearance(), true);
                FinishTransforms(true);
            }

            private void updateBeatmap()
            {
                if (Beatmap.Value == null || scopedBeatmapSet.Value != null)
                {
                    this.FadeOut(transition_duration, Easing.OutQuint);
                    return;
                }

                preceding.Clear();
                succeeding.Clear();

                double getEffectiveStars(BeatmapInfo b)
                    => difficultyCache?.GetEffectiveStarRating(b, ruleset.Value, mods?.Value) ?? b.StarRating;

                double currentStars = StarDifficulty.Value.Stars > 0 ? StarDifficulty.Value.Stars : getEffectiveStars(Beatmap.Value);

                var otherDifficulties = Beatmap.Value.BeatmapSet!.Beatmaps
                                               .Except([Beatmap.Value])
                                               .Where(b => b.AllowGameplayWithRuleset(ruleset.Value, showConvertedBeatmaps.Value))
                                               .Select(b => (Beatmap: b, Stars: getEffectiveStars(b)))
                                               .OrderBy(x => x.Stars)
                                               .ThenBy(x => x.Beatmap.StarRating)
                                               .ThenBy(x => x.Beatmap.ID)
                                               .ToList();
                this.FadeTo(otherDifficulties.Count > 0 ? 1 : 0, transition_duration, Easing.OutQuint);

                if (otherDifficulties.Count == 0)
                    return;

                const int max_difficulties_total = 11;

                int startIndex;
                int endIndex;

                if (otherDifficulties.Count <= max_difficulties_total)
                {
                    startIndex = 0;
                    endIndex = otherDifficulties.Count - 1;
                }
                else
                {
                    var starList = otherDifficulties.Select(x => x.Stars).ToList();
                    startIndex = starList.BinarySearch(currentStars);
                    if (startIndex < 0)
                        startIndex = ~startIndex - 1;

                    startIndex = Math.Clamp(startIndex - max_difficulties_total / 2, 0, otherDifficulties.Count - 1);
                    endIndex = Math.Clamp(startIndex + max_difficulties_total, 0, otherDifficulties.Count - 1);
                }

                for (int i = startIndex; i <= endIndex; i++)
                {
                    var other = otherDifficulties[i];
                    int cmp = other.Stars.CompareTo(currentStars);
                    if (cmp == 0)
                        cmp = other.Beatmap.StarRating.CompareTo(Beatmap.Value.StarRating);
                    if (cmp == 0)
                        cmp = other.Beatmap.ID.CompareTo(Beatmap.Value.ID);

                    var target = cmp < 0 ? preceding : succeeding;

                    // Torii: FastCircle draws without masking, so consecutive dots share one draw call.
                    var circle = new FastCircle
                    {
                        Size = new Vector2(5, 10),
                        Anchor = Anchor.CentreLeft,
                        Origin = Anchor.CentreLeft,
                        Colour = colours.ForStarDifficulty(other.Stars)
                    };
                    target.Add(circle);
                    target.SetLayoutPosition(circle, (float)other.Stars);
                }

                int countNotShown = otherDifficulties.Count - (preceding.Count + succeeding.Count);
                countText.Alpha = countNotShown > 0 ? 1 : 0;
                countText.Text = $@"+{countNotShown}";

                if (startIndex > 0)
                {
                    for (int i = 0; i < preceding.Count; ++i)
                    {
                        var dot = preceding[i];
                        dot.Alpha = (1 + 4 * (float)(i + 1) / preceding.Count) / 5;
                    }
                }

                if (endIndex < otherDifficulties.Count - 1)
                {
                    for (int i = 0; i < succeeding.Count; ++i)
                    {
                        var dot = succeeding[i];
                        dot.Alpha = (1 + 4 * (float)(succeeding.Count - i) / succeeding.Count) / 5;
                    }
                }
            }

            protected override bool OnMouseDown(MouseDownEvent e)
            {
                if (!Enabled.Value)
                    return false;

                base.OnMouseDown(e);
                return true;
            }

            protected override bool OnClick(ClickEvent e)
            {
                if (!Enabled.Value)
                    return false;

                return base.OnClick(e);
            }

            protected override bool OnHover(HoverEvent e)
            {
                updateAppearance();
                return base.OnHover(e);
            }

            protected override void OnHoverLost(HoverLostEvent e)
            {
                updateAppearance();
                base.OnHoverLost(e);
            }

            private void updateEnabled()
            {
                Enabled.Value = Selected.Value && !scopedBeatmapSet.Disabled;
            }

            private void updateAppearance()
            {
                bool isInteractable = Enabled.Value && IsHovered;

                HoverColour = isInteractable ? Colour4.White.Opacity(0.1f) : Colour4.Transparent;
                preceding.FadeTo(isInteractable ? 1 : 0.5f, transition_duration, Easing.OutQuint);
                succeeding.FadeTo(isInteractable ? 1 : 0.5f, transition_duration, Easing.OutQuint);
                icon.FadeTo(isInteractable ? 1 : 0, transition_duration, Easing.OutQuint);
            }
        }
    }
}
