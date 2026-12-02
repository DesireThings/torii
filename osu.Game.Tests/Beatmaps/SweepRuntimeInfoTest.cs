// Copyright (c) ppy Pty Ltd <contact@ppy.sh>. Licensed under the MIT Licence.
// See the LICENCE file in the repository root for full licence text.

using System;
using System.IO;
using NUnit.Framework;
using osu.Game.Beatmaps;

namespace osu.Game.Tests.Beatmaps
{
    [TestFixture]
    public class SweepRuntimeInfoTest
    {
        private static readonly byte[] marker = "SatoriGC"u8.ToArray();

        [TestCase(0)]
        [TestCase(1024)]
        [TestCase(65536 - 4)] // Straddles 64 KB chunk boundary.
        [TestCase(65536 - 1)] // Straddles with 1 byte in first chunk.
        [TestCase(131072 - 8)] // Exact end of 128 KB stream.
        public void TestContainsAsciiMarkerFindsAtStartMiddleEndAndAcross64KBoundary(int offset)
        {
            byte[] data = new byte[131072];
            Buffer.BlockCopy(marker, 0, data, offset, marker.Length);

            using var ms = new MemoryStream(data);
            Assert.That(SweepRuntimeInfo.ContainsAsciiMarker(ms, marker), Is.True);
        }

        [Test]
        public void TestContainsAsciiMarkerAbsent()
        {
            byte[] data = new byte[131072];
            Array.Fill(data, (byte)'A');

            using var ms = new MemoryStream(data);
            Assert.That(SweepRuntimeInfo.ContainsAsciiMarker(ms, marker), Is.False);
        }

        [Test]
        public void TestCurrentDetectionReturnsConsistentResult()
        {
            var info = SweepRuntimeInfo.Current;
            Assert.That(info.CoreClrPath, Is.Not.Null.And.Not.Empty);
            Assert.That(info.DetectMs, Is.GreaterThanOrEqualTo(0));
            Assert.That(Enum.IsDefined(info.Kind), Is.True);
            Assert.That(info.IsMultiCoreGcSafe, Is.EqualTo(info.IsSatori || info.IsServerGC));
        }
    }
}
