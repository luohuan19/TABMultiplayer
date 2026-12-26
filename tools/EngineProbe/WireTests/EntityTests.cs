using System;
using System.Linq;
using TABMP.MP;
using TABMP.Sim;

// The production row also contains type and position data. The ordering
// decision must depend solely on the ID, without reading past the live count.
namespace TABMP.Sim
{
    internal static class Checksum
    {
        internal struct Row { internal ulong Id; }
    }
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

    internal static void Run()
    {
        foreach (var grid in new[] {new int[0,3], new int[3,0], new int[362,362],
            new[,] {{-1,0,int.MaxValue},{int.MinValue,5,-7}},
            (int[,])Array.CreateInstance(typeof(int), new[] { 3, 2 }, new[] { 2, -3 })})
        {
            ulong hash = 1469598103934665603UL;
            foreach (int cell in grid) hash = unchecked((hash ^ (uint)cell) * 1099511628211UL);
            if (EntityChecks.Activity(grid) != hash) throw new Exception("Activity order changed");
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
