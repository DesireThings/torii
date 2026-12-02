// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using osu.Framework.Allocation;
using osu.Framework.Bindables;
using osu.Framework.Graphics;
using osu.Framework.Localisation;
using osu.Game.Configuration;
using osu.Game.Overlays.Settings.Entries;

namespace osu.Game.Overlays.Settings.Sections.Torii
{
    public partial class ToriiStarRatingSettings : SettingsSubsection
    {
        protected override LocalisableString Header => "Star Rating Calculation";

        private Bindable<StarRatingCalculationPerformanceMode> performanceMode = null!;
        private Drawable customThreadsItem = null!;

        [BackgroundDependencyLoader]
        private void load(OsuConfigManager config)
        {
            performanceMode = config.GetBindable<StarRatingCalculationPerformanceMode>(OsuSetting.ToriiStarRatingPerformanceMode);

            Children = new Drawable[]
            {
                CreateItem(new EnumDropdownEntry<StarRatingCalculationPerformanceMode>
                {
                    Caption = "Calculation mode",
                    HintText = "Controls how background threads calculate mod-adjusted star ratings. Standard (recommended) automatically scales worker threads to your CPU and memory when supported by the runtime, falling back to a single thread otherwise, and yields during heavy frames.",
                    Current = performanceMode,
                    Keywords = new[] { @"star", @"rating", @"mod", @"calculation", @"threads", @"cpu", @"performance", @"sort" },
                }),
                customThreadsItem = CreateItem(new SliderEntry<int>
                {
                    Caption = "Custom calculation threads",
                    HintText = "Number of worker threads used when Calculation mode is set to Custom. Higher values speed up full-library sweeps when supported by the runtime, using more CPU and memory; otherwise 1 thread is recommended.",
                    Current = config.GetBindable<int>(OsuSetting.ToriiStarRatingCustomThreads),
                    KeyboardStep = 1,
                    Keywords = new[] { @"star", @"rating", @"threads", @"custom", @"cpu", @"performance" },
                }),
            };
        }

        protected override void LoadComplete()
        {
            base.LoadComplete();

            performanceMode.BindValueChanged(v =>
            {
                bool isCustom = v.NewValue == StarRatingCalculationPerformanceMode.Custom;
                customThreadsItem.FadeTo(isCustom ? 1 : 0, 200, Easing.OutQuint);
                if (isCustom)
                    customThreadsItem.Show();
                else
                    customThreadsItem.Hide();
            }, true);
        }
    }
}
