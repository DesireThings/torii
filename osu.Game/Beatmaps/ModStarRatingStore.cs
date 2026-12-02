// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using osu.Framework.Logging;
using osu.Framework.Platform;

namespace osu.Game.Beatmaps
{
    /// <summary>
    /// Private binary sidecar store (<c>torii-mod-stars.bin</c>) for mod-adjusted star ratings.
    /// Interns each beatmap content key once and stores exact <see cref="double"/> star ratings per canonical mod combo.
    /// </summary>
    public sealed class ModStarRatingStore
    {
        public const string FILENAME = @"torii-mod-stars.bin";
        public const int FORMAT_VERSION = 1;
        public const int MAX_CUSTOM_COMBOS = 24;

        private const uint header_magic = 0x52534D54; // "TMSR"
        private const uint end_magic = 0x444E4554;    // "TEND"

        private readonly Lock structureLock = new Lock();
        private readonly Lock saveLock = new Lock();

        private readonly ConcurrentDictionary<string, int> hashToId = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
        private readonly List<string> idToHash = new List<string>();
        private readonly Dictionary<(string Ruleset, string Mods), ComboTable> tables = new Dictionary<(string, string), ComboTable>();
        private readonly ConcurrentDictionary<string, long> invalidationEpochs = new ConcurrentDictionary<string, long>(StringComparer.Ordinal);

        private long hashStringBytes;
        private bool dirty;

        public double LastLoadMs { get; private set; }
        public bool WasCorruptOnLastLoad { get; private set; }
        public long LastSavedFileBytes { get; private set; }
        public DateTime? LastSavedUtc { get; private set; }
        internal volatile bool DeferSavesUntilLoaded;

        public int InternedBeatmapCount
        {
            get
            {
                lock (structureLock)
                    return idToHash.Count;
            }
        }

        public int ComboCount
        {
            get
            {
                lock (structureLock)
                    return tables.Count;
            }
        }

        public long EstimatedMemoryBytes
        {
            get
            {
                lock (structureLock)
                {
                    long bytes = hashStringBytes + (long)idToHash.Capacity * IntPtr.Size + (long)hashToId.Count * 48;

                    foreach (var table in tables.Values)
                    {
                        var stars = Volatile.Read(ref table.Stars);
                        bytes += (long)stars.Length * sizeof(double) + 128;
                    }

                    return bytes;
                }
            }
        }

        public long GetInvalidationEpoch(string contentKey)
            => invalidationEpochs.GetValueOrDefault(contentKey, 0);

        public void Invalidate(IBeatmapInfo oldBeatmap, IBeatmapInfo newBeatmap)
        {
            string oldKey = ModStarRatingKey.GetBeatmapContentKey(oldBeatmap);
            string newKey = ModStarRatingKey.GetBeatmapContentKey(newBeatmap);

            lock (structureLock)
            {
                invalidationEpochs.AddOrUpdate(oldKey, 1, static (_, v) => v + 1);
                if (!string.Equals(newKey, oldKey, StringComparison.Ordinal))
                    invalidationEpochs.AddOrUpdate(newKey, 1, static (_, v) => v + 1);

                if (hashToId.TryGetValue(oldKey, out int hashId))
                    clearHashIdLocked(hashId);

                if (!string.Equals(newKey, oldKey, StringComparison.Ordinal) && hashToId.TryGetValue(newKey, out int newHashId))
                    clearHashIdLocked(newHashId);
            }
        }

        private void clearHashIdLocked(int hashId)
        {
            foreach (var table in tables.Values)
            {
                lock (table.ResizeLock)
                {
                    if (hashId < table.Stars.Length && !double.IsNaN(table.Stars[hashId]))
                    {
                        table.Stars[hashId] = double.NaN;
                        table.EntryCount = Math.Max(0, table.EntryCount - 1);
                        dirty = true;
                    }
                }
            }
        }

        public ComboTable? TryGetTable(ModComboKey key, int expectedCalcVersion)
        {
            if (!key.IsPersistable)
                return null;

            lock (structureLock)
            {
                if (!tables.TryGetValue((key.RulesetShortName, key.CanonicalMods), out var table))
                    return null;

                if (table.CalculatorVersion != expectedCalcVersion)
                    return null;

                Volatile.Write(ref table.LastUsedUtcTicks, DateTime.UtcNow.Ticks);
                return table;
            }
        }

        public bool TryGet(string contentKey, ModComboKey key, int expectedCalcVersion, out double stars)
        {
            var table = TryGetTable(key, expectedCalcVersion);
            if (table == null)
            {
                stars = 0;
                return false;
            }

            return TryGetFromTable(table, contentKey, out stars);
        }

        public bool TryGetFromTable(ComboTable table, string contentKey, out double stars)
        {
            if (!hashToId.TryGetValue(contentKey, out int hashId))
            {
                stars = 0;
                return false;
            }

            var array = Volatile.Read(ref table.Stars);
            if ((uint)hashId >= (uint)array.Length)
            {
                stars = 0;
                return false;
            }

            double val = array[hashId];
            if (double.IsNaN(val))
            {
                stars = 0;
                return false;
            }

            stars = val;
            return true;
        }

        public bool TrySet(string contentKey, ModComboKey key, int calcVersion, double stars, long expectedEpoch, bool isStandardPreset = false)
        {
            if (!key.IsPersistable || double.IsNaN(stars) || double.IsInfinity(stars))
                return false;

            if (GetInvalidationEpoch(contentKey) != expectedEpoch)
                return false;

            ComboTable table;
            int hashId;

            lock (structureLock)
            {
                if (GetInvalidationEpoch(contentKey) != expectedEpoch)
                    return false;

                hashId = internHashLocked(contentKey);
                table = getOrCreateTableLocked(key, calcVersion, isStandardPreset);

                lock (table.ResizeLock)
                {
                    if (hashId >= table.Stars.Length)
                        growTableArrayLocked(table, Math.Max(hashId + 1, Math.Max(64, table.Stars.Length * 2)));

                    bool wasMissing = double.IsNaN(table.Stars[hashId]);
                    table.Stars[hashId] = stars;
                    if (wasMissing)
                        table.EntryCount++;
                }

                Volatile.Write(ref table.LastUsedUtcTicks, DateTime.UtcNow.Ticks);
                dirty = true;
            }

            return true;
        }

        public void Load(Storage storage, IReadOnlyDictionary<string, int> liveCalcVersions)
        {
            long startTicks = Stopwatch.GetTimestamp();
            WasCorruptOnLastLoad = false;

            try
            {
                if (!storage.Exists(FILENAME))
                {
                    LastSavedFileBytes = 0;
                    LastSavedUtc = null;
                    resetLocked();
                    return;
                }

                using var stream = storage.GetStream(FILENAME);
                if (stream == null)
                {
                    LastSavedFileBytes = 0;
                    LastSavedUtc = null;
                    resetLocked();
                    return;
                }

                long fileBytes = stream.CanSeek ? stream.Length : 0;

                using var reader = new BinaryReader(stream);

                uint magic = reader.ReadUInt32();
                int formatVersion = reader.ReadInt32();
                if (magic != header_magic || formatVersion != FORMAT_VERSION)
                {
                    markCorruptAndReset("invalid header or format version");
                    return;
                }

                int hashCount = reader.ReadInt32();
                if (hashCount < 0 || hashCount > 5_000_000)
                {
                    markCorruptAndReset($"invalid hash count {hashCount}");
                    return;
                }

                var loadedHashes = new List<string>(hashCount);
                long stringBytes = 0;

                for (int i = 0; i < hashCount; i++)
                {
                    string h = reader.ReadString();
                    loadedHashes.Add(h);
                    stringBytes += System.Text.Encoding.UTF8.GetByteCount(h) + 32;
                }

                int comboCount = reader.ReadInt32();
                if (comboCount < 0 || comboCount > 1024)
                {
                    markCorruptAndReset($"invalid combo count {comboCount}");
                    return;
                }

                var loadedTables = new Dictionary<(string, string), ComboTable>();
                bool droppedStale = false;

                for (int c = 0; c < comboCount; c++)
                {
                    string ruleset = reader.ReadString();
                    string mods = reader.ReadString();
                    int calcVersion = reader.ReadInt32();
                    long lastUsedTicks = reader.ReadInt64();
                    byte flags = reader.ReadByte();
                    bool isPreset = (flags & 1) != 0;
                    int entryCount = reader.ReadInt32();

                    if (entryCount < 0 || entryCount > hashCount)
                    {
                        markCorruptAndReset($"invalid entry count {entryCount}");
                        return;
                    }

                    bool versionMatches = liveCalcVersions.TryGetValue(ruleset, out int liveVersion) && liveVersion == calcVersion;
                    var arr = versionMatches ? createNaNArray(Math.Max(64, hashCount)) : null;
                    int validCount = 0;

                    for (int e = 0; e < entryCount; e++)
                    {
                        int hashIndex = reader.ReadInt32();
                        double star = reader.ReadDouble();

                        if ((uint)hashIndex >= (uint)hashCount)
                        {
                            markCorruptAndReset($"out-of-bounds hash index {hashIndex}");
                            return;
                        }

                        if (arr != null && !double.IsNaN(star) && !double.IsInfinity(star))
                        {
                            arr[hashIndex] = star;
                            validCount++;
                        }
                    }

                    if (!versionMatches || arr == null || validCount == 0)
                    {
                        droppedStale = true;
                        continue;
                    }

                    loadedTables[(ruleset, mods)] = new ComboTable(ruleset, mods, calcVersion, isPreset, lastUsedTicks, arr, validCount);
                }

                uint endMagic = reader.ReadUInt32();
                if (endMagic != end_magic)
                {
                    markCorruptAndReset("missing end magic");
                    return;
                }

                lock (structureLock)
                {
                    hashToId.Clear();
                    idToHash.Clear();
                    tables.Clear();

                    for (int i = 0; i < loadedHashes.Count; i++)
                    {
                        idToHash.Add(loadedHashes[i]);
                        hashToId[loadedHashes[i]] = i;
                    }

                    foreach (var kvp in loadedTables)
                        tables[kvp.Key] = kvp.Value;

                    hashStringBytes = stringBytes;
                    dirty = droppedStale;
                }

                LastSavedFileBytes = fileBytes;
            }
            catch (Exception e)
            {
                markCorruptAndReset(e.Message);
            }
            finally
            {
                DeferSavesUntilLoaded = false;
                LastLoadMs = Stopwatch.GetElapsedTime(startTicks).TotalMilliseconds;
            }
        }

        public void Save(Storage storage)
        {
            if (DeferSavesUntilLoaded)
                return;

            lock (saveLock)
            {
                List<string> hashSnapshot;
                List<(ComboTable Table, double[] StarsSnapshot)> tableSnapshots;

                lock (structureLock)
                {
                    if (!dirty && storage.Exists(FILENAME))
                        return;

                    hashSnapshot = new List<string>(idToHash);
                    tableSnapshots = new List<(ComboTable, double[])>(tables.Count);

                    foreach (var table in tables.Values)
                    {
                        lock (table.ResizeLock)
                        {
                            if (table.EntryCount == 0)
                                continue;

                            var copy = (double[])table.Stars.Clone();
                            tableSnapshots.Add((table, copy));
                        }
                    }

                    dirty = false;
                }

                try
                {
                    using var stream = storage.CreateFileSafely(FILENAME);
                    using var buffered = new BufferedStream(stream, 65536);
                    using var writer = new BinaryWriter(buffered);

                    writer.Write(header_magic);
                    writer.Write(FORMAT_VERSION);
                    writer.Write(hashSnapshot.Count);

                    foreach (string hash in hashSnapshot)
                        writer.Write(hash);

                    writer.Write(tableSnapshots.Count);

                    foreach (var (table, starsCopy) in tableSnapshots)
                    {
                        writer.Write(table.RulesetShortName);
                        writer.Write(table.CanonicalMods);
                        writer.Write(table.CalculatorVersion);
                        writer.Write(Volatile.Read(ref table.LastUsedUtcTicks));
                        writer.Write((byte)(table.IsStandardPreset ? 1 : 0));

                        int limit = Math.Min(hashSnapshot.Count, starsCopy.Length);
                        int nonNaNCount = 0;

                        for (int i = 0; i < limit; i++)
                        {
                            if (!double.IsNaN(starsCopy[i]))
                                nonNaNCount++;
                        }

                        writer.Write(nonNaNCount);

                        for (int i = 0; i < limit; i++)
                        {
                            double val = starsCopy[i];
                            if (!double.IsNaN(val))
                            {
                                writer.Write(i);
                                writer.Write(val);
                            }
                        }
                    }

                    writer.Write(end_magic);
                    writer.Flush();
                    buffered.Flush();

                    LastSavedFileBytes = stream.CanSeek ? stream.Position : LastSavedFileBytes;
                    LastSavedUtc = DateTime.UtcNow;
                }
                catch (Exception e)
                {
                    Logger.Log($"[ModStarRatingStore] Failed to save {FILENAME}: {e.Message}");
                }
            }
        }

        public void Clear(bool deleteFile = false, Storage? storage = null)
        {
            DeferSavesUntilLoaded = false;
            resetLocked();

            if (deleteFile && storage != null)
            {
                try
                {
                    if (storage.Exists(FILENAME))
                        storage.Delete(FILENAME);

                    LastSavedFileBytes = 0;
                    LastSavedUtc = null;
                }
                catch
                {
                }
            }
        }

        public ModStarRatingStoreSummary GetSummary(
            IReadOnlyDictionary<string, int>? liveCalcVersions,
            Func<string, string, int>? getTotalEligible = null,
            Func<string, string, bool>? isComboMarkedComplete = null)
        {
            lock (structureLock)
            {
                var combos = new List<SavedComboSummary>(tables.Count);

                foreach (var table in tables.Values)
                {
                    if (table.EntryCount == 0)
                        continue;

                    bool isStale = liveCalcVersions != null
                                   && (!liveCalcVersions.TryGetValue(table.RulesetShortName, out int liveVersion) || liveVersion != table.CalculatorVersion);

                    long ticks = Volatile.Read(ref table.LastUsedUtcTicks);
                    DateTime lastUsed = ticks > 0 ? new DateTime(ticks, DateTimeKind.Utc) : DateTime.MinValue;

                    int totalEligible = getTotalEligible?.Invoke(table.RulesetShortName, table.CanonicalMods) ?? 0;
                    bool isComplete = !isStale && (
                        (isComboMarkedComplete?.Invoke(table.RulesetShortName, table.CanonicalMods) ?? false)
                        || (totalEligible > 0 && table.EntryCount >= totalEligible));

                    combos.Add(new SavedComboSummary(
                        table.RulesetShortName,
                        ModStarRatingKey.FormatRulesetDisplayName(table.RulesetShortName),
                        table.CanonicalMods,
                        ModStarRatingKey.FormatDisplayLabel(table.CanonicalMods),
                        table.EntryCount,
                        totalEligible,
                        isComplete,
                        table.IsStandardPreset,
                        table.CalculatorVersion,
                        isStale,
                        lastUsed));
                }

                combos.Sort((a, b) =>
                {
                    int rulesetCmp = string.Compare(a.RulesetShortName, b.RulesetShortName, StringComparison.Ordinal);
                    if (rulesetCmp != 0)
                        return rulesetCmp;

                    int presetCmp = b.IsStandardPreset.CompareTo(a.IsStandardPreset);
                    if (presetCmp != 0)
                        return presetCmp;

                    return string.Compare(a.CanonicalMods, b.CanonicalMods, StringComparison.Ordinal);
                });

                long memBytes = hashStringBytes + (long)idToHash.Capacity * IntPtr.Size + (long)hashToId.Count * 48;

                foreach (var table in tables.Values)
                {
                    var stars = Volatile.Read(ref table.Stars);
                    memBytes += (long)stars.Length * sizeof(double) + 128;
                }

                return new ModStarRatingStoreSummary(
                    FILENAME,
                    LastSavedFileBytes,
                    LastSavedUtc,
                    idToHash.Count,
                    memBytes,
                    combos);
            }
        }

        private void markCorruptAndReset(string reason)
        {
            WasCorruptOnLastLoad = true;
            LastSavedFileBytes = 0;
            LastSavedUtc = null;
            Logger.Log($"[ModStarRatingStore] Resetting corrupt {FILENAME}: {reason}");
            resetLocked();
        }

        private void resetLocked()
        {
            lock (structureLock)
            {
                hashToId.Clear();
                idToHash.Clear();
                tables.Clear();
                hashStringBytes = 0;
                dirty = false;
            }
        }

        private int internHashLocked(string contentKey)
        {
            if (hashToId.TryGetValue(contentKey, out int existing))
                return existing;

            int id = idToHash.Count;
            idToHash.Add(contentKey);
            hashToId[contentKey] = id;
            hashStringBytes += System.Text.Encoding.UTF8.GetByteCount(contentKey) + 32;
            return id;
        }

        private ComboTable getOrCreateTableLocked(ModComboKey key, int calcVersion, bool isStandardPreset)
        {
            var dictKey = (key.RulesetShortName, key.CanonicalMods);

            if (tables.TryGetValue(dictKey, out var existing))
            {
                if (existing.CalculatorVersion == calcVersion)
                {
                    if (isStandardPreset)
                        existing.IsStandardPreset = true;

                    return existing;
                }

                // Version changed in-session: replace stale table.
                tables.Remove(dictKey);
            }

            if (!isStandardPreset)
            {
                int customCount = tables.Values.Count(t => !t.IsStandardPreset);
                while (customCount >= MAX_CUSTOM_COMBOS)
                {
                    var oldest = tables
                                 .Where(kvp => !kvp.Value.IsStandardPreset)
                                 .OrderBy(kvp => Volatile.Read(ref kvp.Value.LastUsedUtcTicks))
                                 .FirstOrDefault();

                    if (oldest.Value == null)
                        break;

                    tables.Remove(oldest.Key);
                    customCount--;
                }
            }

            int initialCap = Math.Max(64, idToHash.Count);
            var created = new ComboTable(key.RulesetShortName, key.CanonicalMods, calcVersion, isStandardPreset, DateTime.UtcNow.Ticks, createNaNArray(initialCap), 0);
            tables[dictKey] = created;
            return created;
        }

        private static void growTableArrayLocked(ComboTable table, int newLength)
        {
            var newArr = new double[newLength];
            Array.Copy(table.Stars, newArr, table.Stars.Length);
            Array.Fill(newArr, double.NaN, table.Stars.Length, newLength - table.Stars.Length);
            Volatile.Write(ref table.Stars, newArr);
        }

        private static double[] createNaNArray(int length)
        {
            var arr = new double[length];
            Array.Fill(arr, double.NaN);
            return arr;
        }

        public sealed class ComboTable
        {
            public readonly string RulesetShortName;
            public readonly string CanonicalMods;
            public readonly int CalculatorVersion;
            public readonly Lock ResizeLock = new Lock();

            public bool IsStandardPreset;
            public long LastUsedUtcTicks;
            public double[] Stars;
            public int EntryCount;

            public ComboTable(string rulesetShortName, string canonicalMods, int calculatorVersion, bool isStandardPreset, long lastUsedUtcTicks, double[] stars, int entryCount)
            {
                RulesetShortName = rulesetShortName;
                CanonicalMods = canonicalMods;
                CalculatorVersion = calculatorVersion;
                IsStandardPreset = isStandardPreset;
                LastUsedUtcTicks = lastUsedUtcTicks;
                Stars = stars;
                EntryCount = entryCount;
            }
        }
    }
}
