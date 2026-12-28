using System;
using System.Linq;
using TABMP.MP;
using TABMP.Sim;

// Only the fields used by the isolated entity and view tests.
namespace TABMP.Sim
{
    internal static class TilePhase
    {
        internal sealed class Tile { internal int Count; }
    }
}

internal static class EntityTests
{
    class Entity { }
    class Unit : Entity { }
    sealed class Worker : Unit { }

    static void CheckActivity(int[,] grid)
    {
        ulong hash = 1469598103934665603UL;
        foreach (int cell in grid) hash = unchecked((hash ^ (uint)cell) * 1099511628211UL);
        if (EntityChecks.Activity(grid) != hash) throw new Exception("Activity order changed");
    }

    internal static void Run()
    {
        foreach (var grid in new[] {new int[0,3], new int[3,0], new int[362,362],
            new[,] {{-1,0,int.MaxValue},{int.MinValue,5,-7}}})
            CheckActivity(grid);
        // Move a single active cell through every half of each word and tail.
        // Reuse the same array so previous ticks cannot mask changed activity.
        for (int n = 1; n <= 33; n++)
        {
            var grid = new int[1,n];
            for (int i = 0; i < n; i++)
            {
                grid[0,i] = (i & 1) == 0 ? int.MinValue : int.MaxValue;
                CheckActivity(grid);
                grid[0,i] = 0;
            }
            CheckActivity(grid);
        }
        var random = new Random(2107);
        foreach (var grid in new[] { new int[37,53], new int[362,362],
            (int[,])Array.CreateInstance(typeof(int), new[] { 13, 17 }, new[] { 2, -3 }) })
        foreach (int percent in new[] { 1, 10, 50, 100, 0 })
        {
            for (int x = grid.GetLowerBound(0); x <= grid.GetUpperBound(0); x++)
            for (int y = grid.GetLowerBound(1); y <= grid.GetUpperBound(1); y++)
                grid[x,y] = random.Next(100) < percent ? random.Next(int.MinValue, int.MaxValue) : 0;
            CheckActivity(grid);
        }
        var rows = new Checksum.Row[5];
        rows[1].Id = 1;
        rows[2].Id = 1UL << 63;
        rows[3].Id = ulong.MaxValue;
        for (int count = 0; count < rows.Length; count++)
            if (!EntityChecks.StrictlyOrdered(rows, count)) throw new Exception("Ordered prefix rejected");
        foreach (var id in new[] { 0UL, 1UL, ulong.MaxValue })
        {
            rows[2].Id = id;
            if (EntityChecks.StrictlyOrdered(rows, 4)) throw new Exception("Disorder or tie missed");
        }
        var test = EntityChecks.TypeTest<Entity>(typeof(Unit));
        foreach (var entity in new Entity[] { null, new Entity(), new Unit(), new Worker() })
            if (test(entity) != typeof(Unit).IsInstanceOfType(entity))
                throw new Exception("Entity type classification differs");

        foreach (int max in new[] { 0, 8, 511, 512, 4096, 1, 511 })
        foreach (int count in new[] { 0, 1, 10, 64, 65, 441, 4096 })
        {
            var tiles = Enumerable.Range(0, count).Select(i =>
                new TilePhase.Tile { Count = i == 0 ? max : i * 17 % (max + 1) }).ToArray();
            var original = tiles.ToArray();
            var order = Enumerable.Range(0, count).Append(-1).ToArray();
            var expected = order.Take(count).OrderByDescending(i => tiles[i].Count).Append(-1).ToArray();
            EntityChecks.ScheduleTiles(order, tiles, count);
            if (!order.SequenceEqual(expected) || !tiles.SequenceEqual(original))
                throw new Exception("Unexpected worker queue or changed tile ranks");
        }
    }
}
