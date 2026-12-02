// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using osu.Game.Beatmaps;
using osu.Game.Graphics.Carousel;
using osu.Game.Screens.Select.Filter;
using osu.Game.Utils;

namespace osu.Game.Screens.Select
{
    public class BeatmapCarouselFilterSorting : ICarouselFilter
    {
        public int BeatmapItemsCount { get; private set; }

        /// <summary>
        /// Used to sort by mod-adjusted star rating. When not set, an approximation is used for difficulty-altering mods.
        /// </summary>
        public BeatmapDifficultyCache? DifficultyCache { get; set; }

        /// <summary>
        /// Whether each filter operation's sort only becomes current once <see cref="CommitGeneration"/> is called with that operation's
        /// cancellation token, when its items are presented. Otherwise, every completed sort becomes current immediately.
        /// </summary>
        /// <remarks>
        /// Each operation has its own <see cref="SortGeneration"/>, which can only be found by that operation's own token.
        /// An operation which was superseded therefore can't replace, hide or be mistaken for the generation of the operation being presented,
        /// however late it finishes.
        /// </remarks>
        internal bool PublishOnCommit { get; init; }

        /// <summary>
        /// The mod-adjusted star ratings used by the current generation, for each beatmap whose star rating any filter of its operation used.
        /// </summary>
        public IReadOnlyDictionary<BeatmapInfo, double> LastEffectiveStarRatings => current.EffectiveStarRatings;

        /// <summary>
        /// Whether a generation is current. Not the case before the first commit, or after a commit which found no sort for the presented operation.
        /// </summary>
        internal bool HasCurrentGeneration => current != SortGeneration.NONE;

        /// <summary>
        /// The criteria of the current generation.
        /// </summary>
        internal FilterCriteria? CurrentCriteria => current.Criteria;

        /// <summary>
        /// The current generation. With <see cref="PublishOnCommit"/>, this is the generation of the displayed items, and only accessed on the update thread.
        /// </summary>
        private SortGeneration current = SortGeneration.NONE;

        /// <summary>
        /// With <see cref="PublishOnCommit"/>, the generations of operations which haven't been presented, by operation cancellation token.
        /// Each operation only ever adds or completes its own entry. Other entries are only ever removed, and only once their operation was cancelled.
        /// </summary>
        private readonly ConcurrentDictionary<CancellationToken, SortGeneration> operations = new ConcurrentDictionary<CancellationToken, SortGeneration>();

        internal bool TryGetLatestSortedStarRating(BeatmapInfo beatmap, out double stars)
            => current.TryGetLatestSortedStarRating(beatmap, out stars);

        /// <summary>
        /// Retrieves the star rating the current generation used for a beatmap (including corrections absorbed since), and the star rating the same
        /// criteria would use now. Both come from the same lookup key (beatmap, ruleset and the criteria's mods with their settings),
        /// so star ratings computed for other mods never make them differ.
        /// </summary>
        /// <remarks>
        /// The star rating is looked up again for the same beatmap model the generation's filters used, not the given one. Models reported by other
        /// consumers may be older or newer copies with another stored star rating, which only matters when the lookup falls back to it. Using the
        /// generation's own model means only a change in the cache can make the two differ, so a full filter always settles them.
        /// </remarks>
        /// <returns>Whether any filter of the current generation's operation used the beatmap's star rating.</returns>
        internal bool TryGetSortedAndCurrentStarRating(BeatmapInfo beatmap, out double sortedStars, out double currentStars)
        {
            var generation = current;

            if (generation.Lookup == null || !generation.TryGetUsedModel(beatmap, out var model) || !generation.TryGetLatestSortedStarRating(beatmap, out sortedStars))
            {
                sortedStars = currentStars = 0;
                return false;
            }

            currentStars = generation.Lookup(model);
            return true;
        }

        /// <summary>
        /// Retrieves the effective star rating lookup shared by every filter of one operation.
        /// Each beatmap's star rating is looked up once per operation, the first time any filter needs it, and all later uses in that operation
        /// (matching, sorting and grouping) get the same value. The values are kept with the operation's generation, so later corrections are compared
        /// with exactly the values its matching, ordering and grouping decisions used, including for beatmaps which matching excluded.
        /// </summary>
        /// <param name="criteria">The criteria of the operation. Only the first filter to ask creates the lookup with them.</param>
        /// <param name="operationToken">The cancellation token of the operation, as passed to each filter's <see cref="ICarouselFilter.Run"/>.</param>
        internal Func<BeatmapInfo, double> GetOperationStarRatingLookup(FilterCriteria criteria, CancellationToken operationToken)
            => getGeneration(criteria, operationToken).GetEffectiveStarRating;

        private SortGeneration getGeneration(FilterCriteria criteria, CancellationToken operationToken)
        {
            if (!PublishOnCommit)
                return new SortGeneration(criteria, operationToken, criteria.CreateEffectiveStarRatingLookup(DifficultyCache));

            // Operations which were superseded never present, so their star ratings needn't be kept while newer ones run.
            removeCancelledOperations();

            return operations.GetOrAdd(operationToken, token => new SortGeneration(criteria, token, criteria.CreateEffectiveStarRatingLookup(DifficultyCache)));
        }

        private void removeCancelledOperations()
        {
            foreach (var token in operations.Keys)
            {
                if (token.IsCancellationRequested)
                    operations.TryRemove(token, out _);
            }
        }

        /// <summary>
        /// Makes the generation of the operation with <paramref name="filterToken"/> current, as its items are being presented. Only used with <see cref="PublishOnCommit"/>.
        /// Generations of cancelled operations are discarded, as those are never presented.
        /// </summary>
        /// <returns>
        /// Whether that operation's sort was found. Otherwise no generation is current until the next successful commit,
        /// so nothing is compared with values which don't belong to the displayed items.
        /// </returns>
        internal bool CommitGeneration(CancellationToken filterToken)
        {
            operations.TryRemove(filterToken, out var generation);
            removeCancelledOperations();

            if (generation == null || !generation.IsSorted)
            {
                current = SortGeneration.NONE;
                return false;
            }

            current = generation;
            return true;
        }

        /// <summary>
        /// Picks up cached star corrections without rebuilding the carousel when its order is still valid.
        /// Star filtering and grouping must use the full pipeline because corrections may also change membership.
        /// Call only after filtering has completed and its results were presented.
        /// </summary>
        internal bool TryRefreshStarRatingsWithoutResort(IEnumerable<BeatmapInfo> changedBeatmaps)
        {
            // A newer operation which isn't presented yet might not include these corrections, and its generation replaces the current one once it is.
            foreach (var token in operations.Keys)
            {
                if (!token.IsCancellationRequested)
                    return false;
            }

            var generation = current;

            if (!generation.CanRefreshWithoutResort || !ReferenceEquals(getCriteria(), generation.Criteria))
                return false;

            // The current generation's own lookup, so these are the star ratings for its criteria, not another consumer's.
            var lookup = generation.Lookup!;
            var corrections = new Dictionary<BeatmapInfo, double>();
            var edges = new HashSet<int>();

            foreach (var beatmap in changedBeatmaps)
            {
                if (generation.Positions.TryGetValue(beatmap, out int index) && generation.TryGetLatestSortedStarRating(beatmap, out double previousStars))
                {
                    // The sorted model, for the same reason as in TryGetSortedAndCurrentStarRating().
                    double stars = lookup(generation.Beatmaps[index]);
                    if (stars != previousStars)
                    {
                        corrections[beatmap] = stars;
                        if (index > 0) edges.Add(index - 1);
                        if (index + 1 < generation.Beatmaps.Length) edges.Add(index);
                    }
                }
            }

            if (corrections.Count == 0)
                return true;

            double getStars(BeatmapInfo beatmap) => corrections.TryGetValue(beatmap, out double stars)
                ? stars
                : generation.TryGetLatestSortedStarRating(beatmap, out stars) ? stars : beatmap.StarRating;

            foreach (int edge in edges)
            {
                if (compare(generation.Beatmaps[edge], generation.Beatmaps[edge + 1], SortMode.Difficulty, false, getStars) > 0)
                    return false;
            }

            // Preserve the published sort snapshot. Only corrections are mutable, on the update thread after filtering.
            foreach (var (beatmap, stars) in corrections)
                generation.RefreshedStarRatings[beatmap] = stars;
            return true;
        }

        private readonly Func<FilterCriteria> getCriteria;

        public BeatmapCarouselFilterSorting(Func<FilterCriteria> getCriteria)
        {
            this.getCriteria = getCriteria;
        }

        public async Task<List<CarouselItem>> Run(IEnumerable<CarouselItem> items, CancellationToken cancellationToken) => await Task.Run(() =>
        {
            var criteria = getCriteria();

            bool groupedSets = BeatmapCarouselFilterGrouping.ShouldGroupBeatmapsTogether(criteria);

            BeatmapItemsCount = items.Count();

            // Star ratings adjusted for selected mods, looked up once per operation and shared with the operation's other filters.
            var generation = getGeneration(criteria, cancellationToken);
            generation.EnsureCapacity(BeatmapItemsCount);
            Func<BeatmapInfo, double> getEffectiveStarRating = generation.GetEffectiveStarRating;

            var list = items as List<CarouselItem> ?? items.ToList();

            list.Sort((a, b) =>
            {
                var ab = (BeatmapInfo)a.Model;
                var bb = (BeatmapInfo)b.Model;

                if (groupedSets)
                {
                    if (ab.BeatmapSet!.Equals(bb.BeatmapSet))
                        return compareDifficulty(ab, bb, getEffectiveStarRating);

                    // If we're grouping by sets, all fallback sorts need to be aggregates for the set.
                    return compare(ab, bb, criteria.Sort, aggregate: true, getEffectiveStarRating);
                }

                return compare(ab, bb, criteria.Sort, aggregate: false, getEffectiveStarRating);
            });

            // Never publish a cancelled generation's snapshot.
            cancellationToken.ThrowIfCancellationRequested();

            bool canRefreshStarRatingsWithoutResort = criteria.Sort == SortMode.Difficulty && criteria.Group == GroupMode.None
                                                      && !criteria.StarDifficulty.HasFilter && !criteria.UserStarDifficulty.HasFilter;

            // This only completes this operation's own generation. With PublishOnCommit, it becomes current only when this operation's items are presented.
            generation.SetSortedOrder(canRefreshStarRatingsWithoutResort ? list.Select(i => (BeatmapInfo)i.Model).ToArray() : null);

            if (!PublishOnCommit)
                current = generation;

            return list;
        }, cancellationToken).ConfigureAwait(false);

        /// <summary>
        /// One filter operation's criteria, the star ratings its filters used, and its sorted order. These only become current together.
        /// </summary>
        /// <remarks>
        /// Filters of one operation run one after another, so <see cref="GetEffectiveStarRating"/> is never used concurrently.
        /// After the operation's items are presented, the generation is only read, on the update thread.
        /// </remarks>
        private sealed class SortGeneration
        {
            public static readonly SortGeneration NONE = new SortGeneration(null, CancellationToken.None, null);

            public readonly FilterCriteria? Criteria;

            /// <summary>
            /// The cancellation token of the filter operation this generation belongs to.
            /// </summary>
            public readonly CancellationToken Token;

            /// <summary>
            /// The lookup for this generation's criteria, for reading their star ratings again later.
            /// </summary>
            public readonly Func<BeatmapInfo, double>? Lookup;

            /// <summary>
            /// The star rating each filter of the operation used, by beatmap, with the beatmap model it was looked up for.
            /// </summary>
            private readonly Dictionary<BeatmapInfo, UsedStarRating> usedStarRatings = new Dictionary<BeatmapInfo, UsedStarRating>();

            /// <summary>
            /// The star rating each filter of the operation used, by beatmap.
            /// </summary>
            public readonly IReadOnlyDictionary<BeatmapInfo, double> EffectiveStarRatings;

            /// <summary>
            /// Whether sorting completed for this operation.
            /// </summary>
            public bool IsSorted { get; private set; }

            /// <summary>
            /// Whether corrections can be checked against neighbouring beatmaps instead of sorting again. If so, <see cref="Beatmaps"/> holds the sorted order.
            /// </summary>
            public bool CanRefreshWithoutResort { get; private set; }

            public BeatmapInfo[] Beatmaps { get; private set; } = Array.Empty<BeatmapInfo>();
            public Dictionary<BeatmapInfo, int> Positions { get; private set; } = new Dictionary<BeatmapInfo, int>();

            /// <summary>
            /// Corrections absorbed without sorting again. Only modified on the update thread, and discarded with this generation.
            /// </summary>
            public readonly Dictionary<BeatmapInfo, double> RefreshedStarRatings = new Dictionary<BeatmapInfo, double>();

            public SortGeneration(FilterCriteria? criteria, CancellationToken token, Func<BeatmapInfo, double>? lookup)
            {
                Criteria = criteria;
                Token = token;
                Lookup = lookup;
                EffectiveStarRatings = new StarRatingsView(usedStarRatings);
            }

            public void EnsureCapacity(int capacity) => usedStarRatings.EnsureCapacity(capacity);

            public double GetEffectiveStarRating(BeatmapInfo beatmap)
            {
                ref var used = ref CollectionsMarshal.GetValueRefOrAddDefault(usedStarRatings, beatmap, out bool exists);
                if (!exists)
                    used = new UsedStarRating(beatmap, Lookup!(beatmap));

                return used.Stars;
            }

            /// <summary>
            /// Retrieves the beatmap model the operation's filters looked the beatmap's star rating up for.
            /// </summary>
            public bool TryGetUsedModel(BeatmapInfo beatmap, out BeatmapInfo model)
            {
                bool found = usedStarRatings.TryGetValue(beatmap, out var used);
                model = found ? used.Model : beatmap;
                return found;
            }

            public void SetSortedOrder(BeatmapInfo[]? refreshableOrder)
            {
                CanRefreshWithoutResort = refreshableOrder != null;
                Beatmaps = refreshableOrder ?? Array.Empty<BeatmapInfo>();

                Positions = new Dictionary<BeatmapInfo, int>(Beatmaps.Length);
                for (int i = 0; i < Beatmaps.Length; i++)
                    Positions[Beatmaps[i]] = i;

                IsSorted = true;
            }

            public bool TryGetLatestSortedStarRating(BeatmapInfo beatmap, out double stars)
                => RefreshedStarRatings.TryGetValue(beatmap, out stars) || EffectiveStarRatings.TryGetValue(beatmap, out stars);
        }

        private readonly record struct UsedStarRating(BeatmapInfo Model, double Stars);

        /// <summary>
        /// A read-only view of used star ratings by beatmap, without their models.
        /// </summary>
        private sealed class StarRatingsView : IReadOnlyDictionary<BeatmapInfo, double>
        {
            private readonly Dictionary<BeatmapInfo, UsedStarRating> used;

            public StarRatingsView(Dictionary<BeatmapInfo, UsedStarRating> used)
            {
                this.used = used;
            }

            public double this[BeatmapInfo key] => used[key].Stars;
            public IEnumerable<BeatmapInfo> Keys => used.Keys;
            public IEnumerable<double> Values => used.Values.Select(u => u.Stars);
            public int Count => used.Count;
            public bool ContainsKey(BeatmapInfo key) => used.ContainsKey(key);

            public bool TryGetValue(BeatmapInfo key, out double value)
            {
                bool found = used.TryGetValue(key, out var u);
                value = found ? u.Stars : 0;
                return found;
            }

            public IEnumerator<KeyValuePair<BeatmapInfo, double>> GetEnumerator()
                => used.Select(kvp => new KeyValuePair<BeatmapInfo, double>(kvp.Key, kvp.Value.Stars)).GetEnumerator();

            IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
        }

        private static int compare(BeatmapInfo a, BeatmapInfo b, SortMode sort, bool aggregate, Func<BeatmapInfo, double> getEffectiveStarRating)
        {
            int comparison;

            switch (sort)
            {
                case SortMode.Artist:
                    comparison = OrdinalSortByCaseStringComparer.DEFAULT.Compare(a.BeatmapSet!.Metadata.Artist, b.BeatmapSet!.Metadata.Artist);
                    if (comparison == 0)
                        goto case SortMode.Title;
                    break;

                case SortMode.Title:
                    comparison = OrdinalSortByCaseStringComparer.DEFAULT.Compare(a.BeatmapSet!.Metadata.Title, b.BeatmapSet!.Metadata.Title);
                    break;

                case SortMode.Author:
                    comparison = OrdinalSortByCaseStringComparer.DEFAULT.Compare(a.BeatmapSet!.Metadata.Author.Username, b.BeatmapSet!.Metadata.Author.Username);
                    break;

                case SortMode.Source:
                    comparison = OrdinalSortByCaseStringComparer.DEFAULT.Compare(a.BeatmapSet!.Metadata.Source, b.BeatmapSet!.Metadata.Source);
                    break;

                case SortMode.Difficulty:
                    comparison = getEffectiveStarRating(a).CompareTo(getEffectiveStarRating(b));
                    if (comparison == 0)
                        comparison = a.StarRating.CompareTo(b.StarRating);
                    break;

                case SortMode.DateAdded:
                    comparison = b.BeatmapSet!.DateAdded.CompareTo(a.BeatmapSet!.DateAdded);
                    break;

                case SortMode.DateRanked:
                    comparison = Nullable.Compare(b.BeatmapSet!.DateRanked, a.BeatmapSet!.DateRanked);
                    break;

                case SortMode.DateSubmitted:
                    comparison = Nullable.Compare(b.BeatmapSet!.DateSubmitted, a.BeatmapSet!.DateSubmitted);
                    break;

                case SortMode.LastPlayed:
                    if (aggregate)
                        comparison = compareUsingAggregateMax(b, a, static b => (b.LastPlayed ?? DateTimeOffset.MinValue).ToUnixTimeSeconds());
                    else
                        comparison = Nullable.Compare(b.LastPlayed, a.LastPlayed);
                    break;

                case SortMode.BPM:
                    if (aggregate)
                        comparison = compareUsingAggregateMax(a, b, static b => b.BPM);
                    else
                        comparison = a.BPM.CompareTo(b.BPM);
                    break;

                case SortMode.Length:
                    if (aggregate)
                        comparison = compareUsingAggregateMax(a, b, static b => b.Length);
                    else
                        comparison = a.Length.CompareTo(b.Length);
                    break;

                default:
                    throw new ArgumentOutOfRangeException();
            }

            // If the initial sort could not differentiate, attempt to use Title then DateAdded to order sets in a stable fashion.
            if (comparison == 0)
                comparison = OrdinalSortByCaseStringComparer.DEFAULT.Compare(a.BeatmapSet!.Metadata.Title, b.BeatmapSet!.Metadata.Title);

            // The directionality of this matches the current SortMode.DateAdded, but we may want to reconsider if that becomes a user decision (ie. asc / desc).
            if (comparison == 0)
                comparison = b.BeatmapSet!.DateAdded.CompareTo(a.BeatmapSet!.DateAdded);

            // If both failed to break the tie, fallback to our internal GUID for stability.
            // This basically means it's a stable random sort.
            if (comparison == 0)
                comparison = b.BeatmapSet!.ID.CompareTo(a.BeatmapSet!.ID);

            // Difficulties from the same set can still tie. The sort is unstable, so break that tie by GUID too,
            // otherwise tied difficulties could swap places between filter runs.
            if (comparison == 0)
                comparison = b.ID.CompareTo(a.ID);

            return comparison;
        }

        private static int compareDifficulty(BeatmapInfo a, BeatmapInfo b, Func<BeatmapInfo, double> getEffectiveStarRating)
        {
            int comparison = a.Ruleset.CompareTo(b.Ruleset);

            if (comparison == 0)
                comparison = getEffectiveStarRating(a).CompareTo(getEffectiveStarRating(b));

            if (comparison == 0)
                comparison = a.StarRating.CompareTo(b.StarRating);

            // See the equivalent fallback in compare().
            if (comparison == 0)
                comparison = b.ID.CompareTo(a.ID);

            return comparison;
        }

        private static int compareUsingAggregateMax(BeatmapInfo a, BeatmapInfo b, Func<BeatmapInfo, double> func)
        {
            var aMatchedBeatmaps = a.BeatmapSet!.Beatmaps.Where(bb => !bb.Hidden);
            var bMatchedBeatmaps = b.BeatmapSet!.Beatmaps.Where(bb => !bb.Hidden);

            bool aAny = aMatchedBeatmaps.Any();
            bool bAny = bMatchedBeatmaps.Any();

            if (!aAny && !bAny) return 0;
            if (!aAny) return -1;
            if (!bAny) return 1;

            return aMatchedBeatmaps.Max(func).CompareTo(bMatchedBeatmaps.Max(func));
        }
    }
}
