using System;
using System.Collections.Generic;
using System.Linq.Expressions;
using TABMP.Sim;

namespace TABMP.MP;

internal static class EntityChecks
{
    // The checksum buffer is pooled. Only the live prefix belongs to this
    // tick. Even equal adjacent IDs must go through the original comparer.
    internal static bool StrictlyOrdered(Checksum.Row[] rows, int count)
    {
        for (int i = 1; i < count; i++)
            if (rows[i - 1].Id >= rows[i].Id) return false;
        return true;
    }

    // The game type is known only after the game assembly loads. Compile
    // one CLR type test, keeping derived classes and null semantics intact.
    internal static Func<T, bool> TypeTest<T>(Type target) where T : class
    {
        var entity = Expression.Parameter(typeof(T));
        return Expression.Lambda<Func<T, bool>>(Expression.TypeIs(entity, target), entity).Compile();
    }

    // Most tiles have few units. Reuse one small histogram per coordinator
    // instead of allocating a comparer and sorting every colour by comparison.
    [ThreadStatic] static int[] offsets;

    // Rectangular CLR arrays are contiguous, with the last index varying
    // fastest. Read the same cells in the same order as foreach, without
    // computing two-dimensional bounds and offsets for every cell.
    internal static unsafe ulong Activity(int[,] grid)
    {
        const ulong prime = 1099511628211UL;
        const ulong square = unchecked(prime * prime);
        const ulong fourth = unchecked(square * square);
        const ulong eighth = unchecked(fourth * fourth);
        ulong hash = 1469598103934665603UL;
        int length = grid.Length;
        if (length == 0) return hash;
        int x = grid.GetLowerBound(0), y = grid.GetLowerBound(1);
        fixed (int* cells = &grid[x, y])
        {
            int i = 0;
            // Each quiet cell only multiplies the running hash. For eight
            // consecutive zeros the same wraparound product takes one multiply.
            // Keep the scalar path for unusual layouts and partial blocks.
            if (IntPtr.Size == 8 && x == 0 && y == 0 && ((ulong)cells & 7) == 0)
            {
                for (; i <= length - 8; i += 8)
                {
                    ulong* pairs = (ulong*)(cells + i);
                    if ((pairs[0] | pairs[1] | pairs[2] | pairs[3]) == 0)
                        hash = unchecked(hash * eighth);
                    else
                        for (int j = 0; j < 8; j++)
                            hash = unchecked((hash ^ (uint)cells[i + j]) * prime);
                }
            }
            for (; i < length; i++)
                hash = unchecked((hash ^ (uint)cells[i]) * prime);
        }
        return hash;
    }

    // Only permute the queue of jobs inside one colour. TilePhase assigns
    // IDs and commits writes in the original tiles[] order, independently of
    // this queue. Equal loads keep the initial rank as their tie breaker.
    internal static void ScheduleTiles(int[] order, TilePhase.Tile[] tiles, int count)
    {
        if (count > 64)
        {
            int largest = 0;
            for (int rank = 0; rank < count; rank++)
                largest = Math.Max(largest, tiles[rank].Count);
            if (largest < 512)
            {
                var bins = offsets ??= new int[512];
                Array.Clear(bins, 0, largest + 1);
                for (int rank = 0; rank < count; rank++)
                    bins[tiles[rank].Count]++;
                int next = 0;
                for (int size = largest; size >= 0; size--)
                {
                    int length = bins[size];
                    bins[size] = next;
                    next += length;
                }
                // RunPass supplies the full set of ranks [0,count). The
                // original tie breaker is ascending rank, not worker number.
                for (int rank = 0; rank < count; rank++)
                    order[bins[tiles[rank].Count]++] = rank;
                return;
            }
            Array.Sort(order, 0, count, Comparer<int>.Create((a, b) =>
            {
                int bySize = tiles[b].Count.CompareTo(tiles[a].Count);
                return bySize != 0 ? bySize : a.CompareTo(b);
            }));
            return;
        }
        for (int i = 1; i < count; i++)
        {
            int rank = order[i], size = tiles[rank].Count;
            int j = i;
            while (j > 0 && tiles[order[j - 1]].Count < size)
            {
                order[j] = order[j - 1];
                j--;
            }
            order[j] = rank;
        }
    }
}
