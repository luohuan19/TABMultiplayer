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

    // Only permute the queue of jobs inside one colour. TilePhase assigns
    // IDs and commits writes in the original tiles[] order, independently of
    // this queue. Equal loads keep the initial rank as their tie breaker.
    internal static void ScheduleTiles(int[] order, TilePhase.Tile[] tiles, int count)
    {
        if (count > 64)
        {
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
