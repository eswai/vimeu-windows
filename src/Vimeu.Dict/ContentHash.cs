using System.Runtime.CompilerServices;

namespace Vimeu.Dict;

/// <summary>
/// 64-bit hash stamped into the dictionary header over the file body.
/// FNV-1a followed by SplitMix64 finalizer (identical to macOS vimeu).
/// </summary>
public static class ContentHash
{
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong Hash(ReadOnlySpan<byte> bytes)
    {
        ulong h = 0xcbf2_9ce4_8422_2325UL;
        unchecked
        {
            for (int i = 0; i < bytes.Length; i++)
            {
                h ^= bytes[i];
                h *= 0x0000_0100_0000_01b3UL;
            }
        }
        return FinalizeHash(h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static unsafe ulong Hash(byte* ptr, long length)
    {
        ulong h = 0xcbf2_9ce4_8422_2325UL;
        unchecked
        {
            for (long i = 0; i < length; i++)
            {
                h ^= ptr[i];
                h *= 0x0000_0100_0000_01b3UL;
            }
        }
        return FinalizeHash(h);
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    public static ulong FinalizeHash(ulong x)
    {
        unchecked
        {
            ulong z = x + 0x9e37_79b9_7f4a_7c15UL;
            z = (z ^ (z >> 30)) * 0xbf58_476d_1ce4_e5b9UL;
            z = (z ^ (z >> 27)) * 0x94d0_49bb_1331_11ebUL;
            return z ^ (z >> 31);
        }
    }
}
