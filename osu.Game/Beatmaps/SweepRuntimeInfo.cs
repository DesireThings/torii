// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.Diagnostics;
using System.IO;
using System.Runtime;
using System.Runtime.InteropServices;

namespace osu.Game.Beatmaps
{
    public enum SweepRuntimeGcKind
    {
        Satori,
        StockServerGC,
        StockWorkstationGC,
    }

    public readonly record struct SweepRuntimeDetectionResult(
        SweepRuntimeGcKind Kind,
        bool IsSatori,
        bool IsServerGC,
        bool IsMultiCoreGcSafe,
        string CoreClrPath,
        double DetectMs);

    public static class SweepRuntimeInfo
    {
        private const int chunk_size = 64 * 1024;
        private static readonly byte[] satori_marker = "SatoriGC"u8.ToArray();

        private static readonly Lazy<SweepRuntimeDetectionResult> cached = new Lazy<SweepRuntimeDetectionResult>(detectCore);

        public static SweepRuntimeDetectionResult Current => cached.Value;

        /// <summary>
        /// Scans <paramref name="stream"/> in 64 KB chunks with overlap so an ASCII marker
        /// straddling a chunk boundary is still detected.
        /// </summary>
        public static bool ContainsAsciiMarker(Stream stream, ReadOnlySpan<byte> marker)
        {
            ArgumentNullException.ThrowIfNull(stream);

            if (marker.IsEmpty)
                return false;

            byte[] buffer = new byte[chunk_size + marker.Length - 1];
            int overlap = 0;

            while (true)
            {
                int bytesRead = stream.Read(buffer, overlap, chunk_size);
                if (bytesRead == 0)
                    return false;

                int total = overlap + bytesRead;

                if (buffer.AsSpan(0, total).IndexOf(marker) >= 0)
                    return true;

                int nextOverlap = Math.Min(total, marker.Length - 1);
                if (nextOverlap > 0)
                    Buffer.BlockCopy(buffer, total - nextOverlap, buffer, 0, nextOverlap);

                overlap = nextOverlap;
            }
        }

        private static SweepRuntimeDetectionResult detectCore()
        {
            long t0 = Stopwatch.GetTimestamp();
            string coreClrPath = findCoreClrPath();
            bool isSatori = false;

            if (!string.IsNullOrEmpty(coreClrPath) && File.Exists(coreClrPath))
            {
                try
                {
                    using FileStream fs = new FileStream(coreClrPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    isSatori = ContainsAsciiMarker(fs, satori_marker);
                }
                catch
                {
                    // Fall back to GCSettings if the runtime binary cannot be opened.
                }
            }

            bool isServer = GCSettings.IsServerGC;
            SweepRuntimeGcKind kind = isSatori
                ? SweepRuntimeGcKind.Satori
                : (isServer ? SweepRuntimeGcKind.StockServerGC : SweepRuntimeGcKind.StockWorkstationGC);
            bool isMultiCoreGcSafe = isSatori || isServer;
            double detectMs = Stopwatch.GetElapsedTime(t0).TotalMilliseconds;

            return new SweepRuntimeDetectionResult(kind, isSatori, isServer, isMultiCoreGcSafe, coreClrPath, detectMs);
        }

        private static string findCoreClrPath()
        {
            string expectedName = OperatingSystem.IsWindows()
                ? "coreclr.dll"
                : OperatingSystem.IsMacOS()
                    ? "libcoreclr.dylib"
                    : "libcoreclr.so";

            StringComparison comparison = OperatingSystem.IsWindows()
                ? StringComparison.OrdinalIgnoreCase
                : StringComparison.Ordinal;

            try
            {
                using Process proc = Process.GetCurrentProcess();

                foreach (ProcessModule module in proc.Modules)
                {
                    if (string.Equals(module.ModuleName, expectedName, comparison) && !string.IsNullOrEmpty(module.FileName))
                        return module.FileName;
                }
            }
            catch
            {
                // Process.Modules can fail in restricted environments; fall back to runtime dir.
            }

            return Path.Combine(RuntimeEnvironment.GetRuntimeDirectory(), expectedName);
        }
    }
}
