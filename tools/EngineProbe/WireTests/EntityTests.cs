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

        foreach (int count in new[] { 0, 1, 10, 64, 65, 441 })
        {
            var tiles = Enumerable.Range(0, count).Select(i => new TilePhase.Tile { Count = i * 17 % 9 }).ToArray();
            var original = tiles.ToArray();
            var order = Enumerable.Range(0, count).Append(-1).ToArray();
            var expected = order.Take(count).OrderByDescending(i => tiles[i].Count).Append(-1).ToArray();
            EntityChecks.ScheduleTiles(order, tiles, count);
            if (!order.SequenceEqual(expected) || !tiles.SequenceEqual(original))
                throw new Exception("Unexpected worker queue or changed tile ranks");
        }
    }
}
