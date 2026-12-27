using System.Buffers;
using LMP.Tests.Framework;
using static LMP.Core.Audio.Sources.CachingStreamSource;

namespace LMP.Tests.Unit;

/// <summary>Creates synthetic RAM blocks; rejected blocks always return their rented storage.</summary>
internal static class RamCacheFixture
{
    internal static void AddBlock(SlidingRamCache cache, long offset, int length, ReadOnlySpan<byte> payload = default)
    {
        if (!TryAddBlock(cache, offset, length, payload))
            TestAssert.Fail($"Failed to add RAM block [{offset}, {offset + length})");
    }

    internal static bool TryAddBlock(SlidingRamCache cache, long offset, int length, ReadOnlySpan<byte> payload = default)
    {
        if (!payload.IsEmpty && payload.Length != length)
            throw new ArgumentException("Expected one full RAM block of fixture data.", nameof(payload));

        byte[] rented = ArrayPool<byte>.Shared.Rent(length);
        payload.CopyTo(rented);
        var block = new RamRangeBlock(offset, rented, length);
        bool added = false;
        try { return added = cache.TryAdd(block); }
        finally { if (!added) block.Dispose(); }
    }
}
