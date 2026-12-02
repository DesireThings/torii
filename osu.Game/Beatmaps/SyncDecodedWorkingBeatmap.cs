// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using osu.Framework.Audio.Track;
using osu.Framework.Graphics.Textures;
using osu.Game.Beatmaps.Formats;
using osu.Game.IO;
using osu.Game.Rulesets;
using osu.Game.Rulesets.Mods;
using osu.Game.Rulesets.UI;
using osu.Game.Skinning;
using osu.Game.Storyboards;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Lightweight <see cref="IWorkingBeatmap"/> for background difficulty sweeps.
    /// Implements <see cref="IWorkingBeatmap"/> directly without inheriting <see cref="WorkingBeatmap"/>,
    /// avoiding <c>TaskCreationOptions.LongRunning</c> thread-per-beatmap overhead.
    /// </summary>
    internal sealed class SyncDecodedWorkingBeatmap : IWorkingBeatmap
    {
        internal readonly record struct BeatmapSweepMeta(Guid Id, int OnlineID, double StarRating, RulesetInfo Ruleset, string Hash, string MD5Hash);

        private readonly IBeatmap beatmap;
        private readonly Ruleset? preloadedRuleset;

        public SyncDecodedWorkingBeatmap(IBeatmap beatmap, BeatmapSweepMeta meta, Ruleset? preloadedRuleset = null)
        {
            this.beatmap = beatmap;
            this.preloadedRuleset = preloadedRuleset;

            var bi = beatmap.BeatmapInfo;
            bi.ID = meta.Id;
            bi.OnlineID = meta.OnlineID;
            bi.StarRating = meta.StarRating;
            bi.Ruleset = meta.Ruleset;
            bi.Hash = meta.Hash;
            bi.MD5Hash = meta.MD5Hash;
        }

        public SyncDecodedWorkingBeatmap(IBeatmap beatmap, BeatmapInfo sourceInfo, Ruleset? preloadedRuleset = null)
        {
            this.beatmap = beatmap;
            this.preloadedRuleset = preloadedRuleset;

            var bi = beatmap.BeatmapInfo;
            bi.ID = sourceInfo.ID;
            bi.UserSettings = sourceInfo.UserSettings;
            bi.BeatmapSet = sourceInfo.BeatmapSet;
            bi.Status = sourceInfo.Status;
            bi.OnlineID = sourceInfo.OnlineID;
            bi.OnlineMD5Hash = sourceInfo.OnlineMD5Hash;
            bi.LastLocalUpdate = sourceInfo.LastLocalUpdate;
            bi.LastOnlineUpdate = sourceInfo.LastOnlineUpdate;
            bi.LastPlayed = sourceInfo.LastPlayed;
            bi.EditorTimestamp = sourceInfo.EditorTimestamp;
            bi.StarRating = sourceInfo.StarRating;
            bi.Ruleset = sourceInfo.Ruleset;
            bi.Hash = sourceInfo.Hash;
            bi.MD5Hash = sourceInfo.MD5Hash;
        }

        public static SyncDecodedWorkingBeatmap? DecodeFromStream(Stream stream, BeatmapSweepMeta meta, Ruleset? preloadedRuleset = null)
        {
            Beatmap decoded;
            using (var reader = new LineBufferedReader(stream))
                decoded = Decoder.GetDecoder<Beatmap>(reader).Decode(reader);

            return new SyncDecodedWorkingBeatmap(decoded, meta, preloadedRuleset);
        }

        public static SyncDecodedWorkingBeatmap? DecodeFromStream(Stream stream, BeatmapInfo sourceInfo, Ruleset? preloadedRuleset = null)
        {
            Beatmap decoded;
            using (var reader = new LineBufferedReader(stream))
                decoded = Decoder.GetDecoder<Beatmap>(reader).Decode(reader);

            return new SyncDecodedWorkingBeatmap(decoded, sourceInfo, preloadedRuleset);
        }

        public IBeatmapInfo BeatmapInfo => beatmap.BeatmapInfo;
        public bool BeatmapLoaded => true;
        public bool TrackLoaded => false;
        public IBeatmap Beatmap => beatmap;

        public IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod>? mods = null)
            => GetPlayableBeatmap(ruleset, mods ?? Array.Empty<Mod>(), CancellationToken.None);

        public IBeatmap GetPlayableBeatmap(IRulesetInfo ruleset, IReadOnlyList<Mod> mods, CancellationToken token)
        {
            Ruleset? rulesetInstance = preloadedRuleset != null && preloadedRuleset.RulesetInfo.Equals(ruleset)
                ? preloadedRuleset
                : ruleset.CreateInstance();

            if (rulesetInstance == null)
                throw new RulesetLoadException("Creating ruleset instance failed when attempting to create playable beatmap.");

            IBeatmapConverter converter = rulesetInstance.CreateBeatmapConverter(beatmap);

            if (beatmap.HitObjects.Count > 0 && !converter.CanConvert())
                throw new BeatmapInvalidForRulesetException($"{nameof(Beatmaps.Beatmap)} can not be converted for the ruleset (ruleset: {ruleset.InstantiationInfo}, converter: {converter}).");

            foreach (var mod in mods.OfType<IApplicableToBeatmapConverter>())
            {
                token.ThrowIfCancellationRequested();
                mod.ApplyToBeatmapConverter(converter);
            }

            IBeatmap converted = converter.Convert(token);

            foreach (var mod in mods.OfType<IApplicableAfterBeatmapConversion>())
            {
                token.ThrowIfCancellationRequested();
                mod.ApplyToBeatmap(converted);
            }

            if (mods.Any(m => m is IApplicableToDifficulty))
            {
                foreach (var mod in mods.OfType<IApplicableToDifficulty>())
                {
                    token.ThrowIfCancellationRequested();
                    mod.ApplyToDifficulty(converted.Difficulty);
                }
            }

            var processor = rulesetInstance.CreateBeatmapProcessor(converted);

            if (processor != null)
            {
                foreach (var mod in mods.OfType<IApplicableToBeatmapProcessor>())
                    mod.ApplyToBeatmapProcessor(processor);

                processor.PreProcess();
            }

            foreach (var obj in converted.HitObjects)
            {
                token.ThrowIfCancellationRequested();
                obj.ApplyDefaults(converted.ControlPointInfo, converted.Difficulty, token);
            }

            foreach (var mod in mods.OfType<IApplicableToHitObject>())
            {
                foreach (var obj in converted.HitObjects)
                {
                    token.ThrowIfCancellationRequested();
                    mod.ApplyToHitObject(obj);
                }
            }

            processor?.PostProcess();

            foreach (var mod in mods.OfType<IApplicableToBeatmap>())
            {
                token.ThrowIfCancellationRequested();
                mod.ApplyToBeatmap(converted);
            }

            return converted;
        }

        public Texture GetBackground() => throw new NotSupportedException();
        public Texture GetPanelBackground() => throw new NotSupportedException();
        public Waveform Waveform => throw new NotSupportedException();
        public Storyboard Storyboard => throw new NotSupportedException();
        public ISkin Skin => throw new NotSupportedException();
        public Track Track => throw new NotSupportedException();
        public Track LoadTrack() => throw new NotSupportedException();
        public Stream GetStream(string storagePath) => throw new NotSupportedException();
        public void BeginAsyncLoad() { }
        public void CancelAsyncLoad() { }
        public void PrepareTrackForPreview(bool looping, double? offsetFromPreviewPoint = null) { }
    }
}
