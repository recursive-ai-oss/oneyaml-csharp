using System.Buffers;
using System.Numerics;

namespace OneYaml.Tests;

/// <summary>
/// Buffers come from the shared pool, which a garbage collection may empty at any time, so what one call allocates
/// depends on what the process did before it. A measurement starts from a pool that holds two arrays of every size
/// up to twice the budget. Anything larger than that is still allocated, and counted.
/// </summary>
internal static class WarmPools
{
    public static void Fill(long budget)
    {
        int largest = (int)BitOperations.RoundUpToPowerOf2((uint)Math.Min(2 * budget, 1 << 28));
        for (int size = 16; size <= largest; size *= 2)
        {
            byte[] first = ArrayPool<byte>.Shared.Rent(size);
            byte[] second = ArrayPool<byte>.Shared.Rent(size);
            ArrayPool<byte>.Shared.Return(first);
            ArrayPool<byte>.Shared.Return(second);
        }
    }
}
