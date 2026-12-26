using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Text;
using System.Threading;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// A separate projection for the shared-base spectator. Full Checksum rows,
// engine IDs, fog, terrain and unknown types must never enter the output queue.
internal sealed class SpectatorFeed : IDisposable
{
    const string Army = "Ranger SoldierRegular Sniper Lucifer Titan Thanatos Mutant";
    const string Buildings = "CommandCenter TentHouse CottageHouse StoneHouse HunterCottage FishermanCottage " +
        "Farm AdvancedFarm Quarry AdvancedQuarry Sawmill OilPlatform WareHouse Bank Market PowerPlant " +
        "MillWood MillIron EnergyWoodTower EnergyIronTower SoldiersCenter EngineersCenter WoodWorkshop " +
        "StoneWorkshop Foundry Ballista Executor ShockingTower LookoutTower RadarTower WatchTowerStone " +
        "WatchTowerWood GateStone GateWood WallStone WallWood TrapBlades TrapStakes TrapMine " +
        "TheAcademy TheCrystalPalace TheGreatTelescope TheInn TheSpire TheTransmutator TheVictorious";
    readonly Dictionary<Type, (string kind, bool building)> allowed = new();
    readonly HashSet<int> candidates = new();
    readonly PropertyInfo infected;
    readonly BlockingCollection<Frame> output = new BlockingCollection<Frame>(8);
    readonly Thread writer;
    volatile Exception failure;
    int alias, published;
    bool finished;
    readonly PointF origin;
    readonly double ax, ay, bx, by, determinant;
    Dictionary<ulong, (DXEntity entity, int alias)> previous = new(), next = new();

    struct Unit
    {
        internal int Id;
        internal string Kind;
        internal bool Building;
        internal double X, Y;
        internal int? Hp, Max;
    }

    sealed class Frame
    {
        internal int Tick;
        internal int?[] Stocks;
        internal List<Unit> Units = new List<Unit>();
    }

    internal SpectatorFeed(string directory, long ticks)
    {
        if (ticks < 1 || ticks > 1800 || Colonies.On || Ownership.On)
            throw new InvalidDataException("Spectator requires a shared base and 1..1800 ticks");
        var building = G.T("ZX.Entities.Building");
        infected = building.GetProperty("Infected", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public);
        if (infected?.PropertyType != typeof(bool)) throw new InvalidDataException("Unknown building infection state");
        Register(Army, G.T("ZX.Entities.HumanArmyUnit"), false);
        Register(Buildings, building, true);

        // The game's two tile axes need not be horizontal and vertical.
        origin = DXWorldGrid.PointFromCell_Center(new Point(0, 0));
        var east = DXWorldGrid.PointFromCell_Center(new Point(1, 0));
        var south = DXWorldGrid.PointFromCell_Center(new Point(0, 1));
        ax = east.X - origin.X;
        ay = east.Y - origin.Y;
        bx = south.X - origin.X;
        by = south.Y - origin.Y;
        determinant = ax * by - ay * bx;
        if (!(Math.Abs(determinant) > 1e-9)) throw new InvalidDataException("Invalid world grid");
        string path = Path.Combine(directory, "spectator.jsonl");
        writer = new Thread(() => Write(path)) { Name = "Colony view writer", IsBackground = true };
        writer.Start();
    }

    void Register(string names, Type parent, bool building)
    {
        foreach (string name in names.Split(' '))
        {
            Type type;
            try { type = G.T("ZX.Entities." + name); }
            catch (MissingMemberException) { continue; }
            if (!parent.IsAssignableFrom(type)) continue;
            allowed.Add(type, (name, building));
            candidates.Add(Checksum.StableHash(G.NeutralTypeName(type)));
        }
    }

    internal void Publish(DXGame game, int tick)
    {
        if (failure != null) throw new InvalidDataException("Spectator writer failed", failure);
        var snapshot = Checksum.Get(tick);
        if (snapshot == null || snapshot.Tick != published || tick != published || Colonies.On || Ownership.On)
            throw new InvalidDataException("Invalid spectator boundary");
        var frame = new Frame { Tick = tick, Stocks = SpectatorStats.Resources() };
        next.Clear();
        for (int i = 0; i < snapshot.Count; i++)
        {
            ref var row = ref snapshot.Buf[i];
            // Hash is only an optimization, never an authorization check.
            if (!candidates.Contains(row.Type)) continue;
            var entity = game.GetEntityByID(row.Id);
            if (entity == null || entity.Disposed || entity.ID != row.Id || Engine.FreeingToPool(entity) ||
                !allowed.TryGetValue(entity.GetType(), out var model) || !Ownership.IsPlayers(entity) ||
                (model.building && !Equals(infected.GetValue(entity), false))) continue;
            var point = entity.Position;
            double dx = point.X - origin.X, dy = point.Y - origin.Y;
            double x = (dx * by - dy * bx) / determinant;
            double y = (dy * ax - dx * ay) / determinant;
            if (!(Math.Abs(x) <= 4096 && Math.Abs(y) <= 4096)) continue;
            if (frame.Units.Count >= 4096) throw new InvalidDataException("Spectator unit limit exceeded");
            int id = previous.TryGetValue(row.Id, out var old) && ReferenceEquals(old.entity, entity)
                ? old.alias : ++alias;
            next.Add(row.Id, (entity, id));
            var health = SpectatorStats.Health(entity);
            frame.Units.Add(new Unit { Id = id, Kind = model.kind, Building = model.building,
                X = x, Y = y, Hp = health.hp, Max = health.max });
        }
        (previous, next) = (next, previous);
        if (tick == 0)
        {
            Log.Info($"SPECTATOR initial units={frame.Units.Count} grid={ax},{ay},{bx},{by}");
            if (frame.Units.Count == 0) throw new InvalidDataException("No confirmed colony entities");
        }
        // Rendering, network clients and disk never run on the simulation thread.
        if (!output.TryAdd(frame)) throw new InvalidDataException("Spectator output queue exhausted");
        published++;
    }

    static string Number(int? value) => value?.ToString(CultureInfo.InvariantCulture) ?? "null";

    void Write(string path)
    {
        try
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.Read);
            using var text = new StreamWriter(file, new UTF8Encoding(false)) { NewLine = "\n" };
            string[] stocks = { "gold", "wood", "stone", "iron", "oil", "food", "energy" };
            var line = new StringBuilder(2048);
            long total = 0;
            foreach (var frame in output.GetConsumingEnumerable())
            {
                line.Clear();
                line.Append("{\"tick\":").Append(frame.Tick);
                for (int i = 0; i < stocks.Length; i++)
                    line.Append(",\"").Append(stocks[i]).Append("\":").Append(Number(frame.Stocks[i]));
                line.Append(",\"units\":[");
                bool first = true;
                foreach (var unit in frame.Units)
                {
                    if (!first) line.Append(',');
                    first = false;
                    // Kind comes only from the ASCII constants above.
                    line.Append("{\"id\":").Append(unit.Id).Append(",\"kind\":\"").Append(unit.Kind)
                        .Append("\",\"x\":").Append(unit.X.ToString("0.#####", CultureInfo.InvariantCulture))
                        .Append(",\"y\":").Append(unit.Y.ToString("0.#####", CultureInfo.InvariantCulture))
                        .Append(",\"hp\":").Append(Number(unit.Hp)).Append(",\"max\":").Append(Number(unit.Max))
                        .Append(",\"building\":").Append(unit.Building ? "true}" : "false}");
                }
                line.Append("]}");
                total += line.Length + 1;
                if (line.Length + 1 > 1024 * 1024 || total > 64 * 1024 * 1024)
                    throw new InvalidDataException("Spectator output exceeds the capture budget");
                text.WriteLine(line.ToString());
                text.Flush();
            }
        }
        catch (Exception ex) { failure = ex; }
    }

    public void Dispose()
    {
        if (finished) return;
        finished = true;
        output.CompleteAdding();
        if (!writer.Join(10000)) throw new TimeoutException("Spectator writer timeout");
        output.Dispose();
        previous.Clear();
        next.Clear();
        if (failure != null) throw new InvalidDataException("Spectator writer failed", failure);
    }
}
