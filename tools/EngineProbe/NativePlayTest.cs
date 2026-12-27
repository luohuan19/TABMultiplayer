using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// An opt-in driver for an isolated authority test with a reserved seat.
// Produce ordinary HUD requests just as Bot.ProbeOrder does. No install
// hook, command dispatch, world initialization or changes to room rules.
internal sealed class NativePlayTest
{
    static readonly Type Center = G.T("ZX.Entities.CommandCenter"), Structure = G.T("ZX.Entities.Structure"),
        Army = G.T("ZX.Entities.HumanArmyUnit"), Build = G.T("ZX.Commands.Build"),
        Train = G.T("ZX.Commands.Train"), Technology = G.T("ZX.Commands.Technology"),
        Upgrade = G.T("ZX.Commands.Upgrade"), Pickable = G.T("ZX.Entities.PickableItem");
    static readonly MethodInfo Controller = G.M("ZX.Entities.ZXEntity::method_2"),
        Available = G.M("ZX.Components.CCommandable::get_AvailableCommands"),
        Current = G.M("ZX.Components.CCommandable::method_0"),
        Queue = G.M("ZX.Components.CCommandable::get_OrdersQueued"),
        Building = G.M("ZX.Entities.Structure::get_IsBeingBuilt"),
        Enabled = G.M("ZX.Commands.ZXCommand::vmethod_17"),
        Offered = G.M("ZX.Commands.ZXCommand::vmethod_18"),
        Product = G.M("ZX.Commands.CreateEntityCommand::get_EntityType"),
        Preview = G.M("ZX.Commands.CreateEntityCommand::get_Entity"),
        CheckArea = G.M("ZX.Entities.ZXEntity::vmethod_8"),
        CheckCell = G.M("ZX.Entities.ZXEntity::vmethod_7"),
        Area = G.M("ZX.Commands.ZXCommandTarget::method_6"),
        Supply = G.M("Class53::method_2"),
        Completed = G.M("ZX.ZXLevelState::get_OnlyOneExecutedCommandsFinished"),
        Upgraded = G.M("ZX.Entities.Structure::get_CreatedByUpgrading"),
        Enhancer = G.M("ZX.Entities.Building::get_EnhancerCellArea"),
        Taken = G.M("ZX.ZXLevelState::method_46", typeof(DXEntityTemplate)),
        Watched = G.M("Class52::method_17", typeof(Point)),
        CanSelect = G.M("ZX.Components.CSelectable::get_CanBeSelectedOnMap"),
        MayorGoal = G.M("ZX.ZXMayor::smethod_0"),
        Extension = G.M("ZX.GameSystems.ZXLevelExtension::smethod_0"),
        AllowMayors = G.M("ZX.GameSystems.ZXLevelExtension::get_AllowMayors"),
        Campaign = G.M("ZX.ZXCampaign::smethod_0");
    static readonly FieldInfo Sight = G.F("Class52::class52_0");
    static readonly string[] Technologies = { "TechWoodHouse", "TechFarms", "TechMarket" };

    sealed class Economy
    {
        static readonly Dictionary<string, MethodInfo> getters = new();
        internal readonly int Food, Workers, Energy, Gold, Wood, Stone, WoodRate, StoneRate;
        internal readonly int Population, Peak, Mayors, Goal;
        internal readonly Dictionary<int, int> Completed;

        internal Economy()
        {
            var state = Hud.LevelState();
            object Get(string member)
            {
                if (!getters.TryGetValue(member, out var method))
                    getters.Add(member, method = G.M("ZX.ZXLevelState::" + member));
                return method.Invoke(state, null);
            }
            Food = (int)Get("method_28");
            Workers = (int)Get("method_29");
            Energy = (int)Get("method_30");
            Gold = (int)Get("get_Gold");
            Wood = (int)Get("get_Wood");
            Stone = (int)Get("get_Stone");
            WoodRate = (int)Get("get_WoodProduction");
            StoneRate = (int)Get("get_StoneProduction");
            Population = (int)Get("method_23");
            Peak = (int)Get("get_MaxColonists");
            Mayors = ((IList)Get("get_MayorStates")).Count;
            object ext = Extension.Invoke(null, null);
            if (Mayors < 4 && ext != null && (bool)AllowMayors.Invoke(ext, null) && Campaign.Invoke(null, null) == null)
                Goal = (int)MayorGoal.Invoke(null, new object[] { Mayors + 1 });
            Completed = (Dictionary<int, int>)NativePlayTest.Completed.Invoke(state, null);
        }

        internal int Finished(int id) => Completed.TryGetValue(id, out int n) ? n : 0;
        public override string ToString() => $"population={Population} peak={Peak} mayors={Mayors} nextMayor={Goal} " +
            $"food={Food} workers={Workers} energy={Energy} gold={Gold} wood={Wood} stone={Stone} " +
            $"woodRate={WoodRate} stoneRate={StoneRate}";
    }

    sealed class Job
    {
        internal readonly DXEntity Owner;
        internal readonly Rectangle Site;
        internal readonly Type Output;
        internal readonly string Kind;
        internal readonly int Id, Command, Before;
        internal readonly long Started;
        internal bool Seen;

        internal Job(DXEntity owner, object command, Type output, long tick, Economy economy)
        {
            Owner = owner;
            Site = owner.CellArea;
            Output = output;
            Kind = EntityName(output ?? command.GetType());
            Id = (int)Hud.Cmd_ID.GetValue(command);
            Command = Hud.CommandId(command);
            Before = economy.Finished(Id);
            Started = tick;
        }

        internal bool Busy(long tick)
        {
            if (Owner.Disposed || !Owner.InScene) return false;
            var controller = Controller.Invoke(Owner, null);
            if (controller == null || Hud.CommandId(Current.Invoke(controller, null)) != Command) return false;
            if (!Seen) Log.Info($"NATIVE PLAY active tick={tick} owner={Owner.ID:X} kind={Kind}");
            Seen = true;
            return true;
        }
    }

    readonly HashSet<ulong> known = new();
    readonly HashSet<ulong> construction = new();
    readonly Dictionary<string, long> retry = new();
    readonly HashSet<Rectangle> refused = new();
    readonly HashSet<ulong> visited = new();
    long nextTick, placedAt, reportAt, pickupAt;
    int attempts, started, built, trains, trained, research, researched, upgrades, upgraded, pickups, taken;
    string placing;
    Rectangle pending;
    Job training, studying, upgrading;
    DXEntityTemplate pickup;
    ulong pickupId;
    int previousTaken;
    Economy economy;

    internal string Summary => $"build={attempts} started={started} completed={built} " +
        $"train={trains} trained={trained} tech={research} researched={researched} " +
        $"upgrade={upgrades} upgraded={upgraded} pickup={pickups} taken={taken} {economy}";

    static string EntityName(Type t) => (G.ReadableTypeName(t) ?? t.FullName).Split('.').Last();

    // Observe the effects of earlier requests separately from submission.
    // The dispatcher can refuse an otherwise valid click. A request on
    // its own is not evidence that the engine created or finished anything.
    void Observe(List<DXEntity> entities, long tick)
    {
        bool activeTrain = training?.Busy(tick) == true;
        bool activeUpgrade = upgrading?.Busy(tick) == true;
        bool activeStudy = studying?.Busy(tick) == true;
        foreach (var entity in entities)
        {
            bool added = known.Add(entity.ID);
            if (added && placing != null && Structure.IsInstanceOfType(entity) &&
                entity.CellArea == pending && EntityName(entity.GetType()) == placing)
            {
                construction.Add(entity.ID);
                Log.Info($"NATIVE PLAY started tick={tick} kind={placing} id={entity.ID:X}");
                started++;
                placing = null;
            }
            if (construction.Contains(entity.ID) && !(bool)Building.Invoke(entity, null))
            {
                construction.Remove(entity.ID);
                Log.Info($"NATIVE PLAY built tick={tick} kind={EntityName(entity.GetType())} id={entity.ID:X}");
                built++;
            }
            if (added && training?.Seen == true && training.Output.IsInstanceOfType(entity) &&
                Rectangle.Inflate(training.Site, 8, 8).Contains(DXWorldGrid.CellFromPoint(entity.Position)))
            {
                Log.Info($"NATIVE PLAY trained tick={tick} kind={training.Kind} id={entity.ID:X}");
                trained++;
                training = null;
            }
            if (added && upgrading != null && upgrading.Output.IsInstanceOfType(entity) &&
                entity.CellArea == upgrading.Site && (upgrading.Owner.Disposed || !upgrading.Owner.InScene) &&
                (bool)Upgraded.Invoke(entity, null))
            {
                Log.Info($"NATIVE PLAY upgraded tick={tick} kind={upgrading.Kind} id={entity.ID:X}");
                upgraded++;
                upgrading = null;
            }
        }
        if (studying != null && economy.Finished(studying.Id) > studying.Before)
        {
            Log.Info($"NATIVE PLAY researched tick={tick} kind={studying.Kind} command={studying.Id}");
            researched++;
            studying = null;
        }
        void Expire(ref Job job, bool active)
        {
            if (job == null || active || tick - job.Started < 300) return;
            Log.Info($"NATIVE PLAY unfinished tick={tick} kind={job.Kind} activeSeen={job.Seen}");
            job = null;
        }
        Expire(ref training, activeTrain);
        Expire(ref upgrading, activeUpgrade);
        Expire(ref studying, activeStudy);
        if (pickup != null)
        {
            if (DXGame.Current.GetEntityByID(pickupId) == null && TakenCount(pickup) > previousTaken)
            {
                taken++;
                Log.Info($"NATIVE PLAY taken tick={tick} id={pickupId:X}");
                pickup = null;
            }
            else if (tick - pickupAt > 900)
            {
                Log.Info($"NATIVE PLAY pickup unconfirmed tick={tick} id={pickupId:X}");
                pickup = null;
            }
        }
        if (placing != null && tick - placedAt >= 90)
        {
            Log.Info($"NATIVE PLAY not placed tick={tick} kind={placing} site={pending}");
            refused.Add(pending);
            placing = null;
        }
    }

    static IEnumerable<object> Commands(DXEntity owner)
    {
        if ((bool)Building.Invoke(owner, null)) yield break;
        object control = Controller.Invoke(owner, null);
        if (control == null || Current.Invoke(control, null) != null ||
            (Queue.Invoke(control, null) is ICollection q && q.Count != 0)) yield break;
        if (!(Available.Invoke(control, null) is IEnumerable commands)) yield break;
        foreach (object cmd in commands)
            if (cmd != null) yield return cmd;
    }

    static bool Legal(object cmd, DXEntity owner)
    {
        object[] args = { owner };
        return (bool)Offered.Invoke(cmd, args) && (bool)Enabled.Invoke(cmd, args) &&
            ReferenceEquals(cmd, Hud.CommandFromId(Hud.CommandId(cmd), new[] { owner }));
    }

    static NetCommand Request(int player, DXEntity owner, object cmd, PointF pos, SizeF size)
    {
        var input = new HudSnapshot
        {
            Selection = new[] { owner.ID }, CommandId = Hud.CommandId(cmd),
            MousePoint = pos, MouseCell = DXWorldGrid.CellFromPoint(pos),
            Target = new Hud.Target { Pos = pos, Size = size }
        };
        byte[] data = input.Serialize();
        if (!AuthorityWire.ValidHud(CmdKind.HudExecute, data))
            throw new InvalidDataException("Invalid native test HUD request");
        return new NetCommand { Player = (byte)player, Kind = (ushort)CmdKind.HudExecute, Data = data };
    }

    static int TakenCount(DXEntityTemplate template) =>
        (int)Taken.Invoke(Hud.LevelState(), new object[] { template });

    // A nearby, visible resource can be collected by a normal right click.
    // Do not move an army across the map, reveal fog, or grant the pickup.
    NetCommand Collect(List<DXEntity> entities, List<DXEntity> items, long tick, int player)
    {
        if (pickup != null || pickups >= 6 || items.Count == 0) return null;
        var sight = Sight.GetValue(null);
        if (sight == null) return null;
        foreach (var item in items.OrderBy(e => e.ID))
        {
            if (item.Template == null || visited.Contains(item.ID)) continue;
            string kind = EntityName(item.GetType());
            if (kind != "PickableGold" && kind != "PickableWood" && kind != "PickableStone" &&
                kind != "PickableIron" && kind != "PickableFood" && kind != "PickableEnergy") continue;
            var cell = DXWorldGrid.CellFromPoint(item.Position);
            if (!DXWorldGrid.ExistCell(cell) || !(bool)Watched.Invoke(sight, new object[] { cell })) continue;
            var selector = item.Components?.FirstOrDefault(c => CanSelect.DeclaringType.IsInstanceOfType(c));
            if (selector != null && !(bool)CanSelect.Invoke(selector, null)) continue;
            DXEntity nearest = null;
            float min = 100;
            foreach (var unit in entities)
            {
                if (!Army.IsInstanceOfType(unit)) continue;
                float x = item.Position.X - unit.Position.X, y = item.Position.Y - unit.Position.Y;
                float distance = x * x + y * y;
                if (distance >= min) continue;
                object controller = Controller.Invoke(unit, null);
                if (controller == null || Current.Invoke(controller, null) != null ||
                    (Queue.Invoke(controller, null) is ICollection orders && orders.Count != 0)) continue;
                nearest = unit;
                min = distance;
            }
            if (nearest == null) continue;
            byte[] data = new HudSnapshot {
                Selection = new[] { nearest.ID }, CommandId = -1, MouseEntity = item.ID,
                MousePoint = item.Position, MouseCell = cell
            }.Serialize();
            if (!AuthorityWire.ValidHud(CmdKind.HudRightClick, data))
                throw new InvalidDataException("Invalid native pickup request");
            pickup = item.Template;
            pickupId = item.ID;
            previousTaken = TakenCount(pickup);
            pickupAt = tick;
            pickups++;
            visited.Add(item.ID);
            Log.Info($"NATIVE PLAY pickup tick={tick} kind={kind} unit={nearest.ID:X} id={item.ID:X}");
            return new NetCommand { Player = (byte)player, Kind = (ushort)CmdKind.HudRightClick, Data = data };
        }
        return null;
    }

    // Missing workers, power or food can block any of the three projects.
    // Expand housing while saving enough income for the next project. All
    // budgets here are priorities; affordability is always checked in-game.
    IEnumerable<string> Plan(Dictionary<string, int> counts, long tick)
    {
        int Count(string name) => counts.TryGetValue(name, out int count) ? count : 0;
        int homes = Count("TentHouse") + Count("CottageHouse") + Count("StoneHouse");
        int food = Count("HunterCottage") + Count("FishermanCottage") + Count("Farm");
        if (homes == 0) yield return "TentHouse";
        if (Count("Sawmill") == 0) yield return "Sawmill";
        if (homes < 4 || economy.Workers < 3) yield return "TentHouse";
        if (economy.Energy < 6) yield return "MillWood";
        if (economy.Food < 8 || (homes >= 3 && food == 0))
        {
            yield return "Farm";
            yield return "HunterCottage";
            yield return "FishermanCottage";
        }
        if (Count("Quarry") == 0) yield return "Quarry";
        if (Count("WoodWorkshop") == 0) yield return "WoodWorkshop";
        if (Count("SoldiersCenter") == 0) yield return "SoldiersCenter";
        if (Count("Market") == 0 && homes >= 5) yield return "Market";
        if (Count("Sawmill") == 1 && economy.WoodRate < 10 && homes >= 5) yield return "Sawmill";
        if (Count("EnergyWoodTower") < 5 && (retry.Count != 0 || homes >= 8)) yield return "EnergyWoodTower";
        bool saving = researched == 0 || upgraded == 0 || trained == 0;
        if (homes < 8 || (homes < 60 && economy.Gold >= (saving && tick < 9000 ? 450 : 100)))
            yield return "TentHouse";
    }

    static PointF CenterOf(Rectangle area) =>
        new PointF(area.Left + area.Width * .5f, area.Top + area.Height * .5f);

    // Use the same non-world preview object as the native build cursor.
    // Reject live entities. Restore its cursor pose even if a rule throws.
    // Scan only in-bounds sites, using the game's footprint and area rules.
    Rectangle Site(DXEntity center, object cmd, string kind, int radiusLimit, List<DXEntity> homes)
    {
        var preview = (DXEntity)Preview.Invoke(cmd, null);
        if (preview == null || preview.Disposed ||
            (preview.ID != 0 && ReferenceEquals(DXGame.Current.GetEntityByID(preview.ID), preview)))
        {
            Log.Info($"NATIVE PLAY skip kind={kind} no separate preview");
            return Rectangle.Empty;
        }
        Size size = preview.CellSize;
        if (size.Width < 1 || size.Width > 16 || size.Height < 1 || size.Height > 16)
            return Rectangle.Empty;
        string resource = kind == "Sawmill" ? "Wood" : kind == "Quarry" ? "Stone" :
            kind == "HunterCottage" || kind == "FishermanCottage" || kind == "Farm" ? "Food" : null;
        var score = resource == null ? null : G.M("ZX.ZXResourcesCost::get_" + resource);
        object map = score == null ? null : G.F("Class53::class53_0").GetValue(null);
        Point origin = DXWorldGrid.CellFromPoint(center.Position);
        PointF saved = preview.Position;
        Rectangle best = Rectangle.Empty;
        int rating = 0, aligned = 0, areas = 0, sites = 0;
        try
        {
            for (int radius = 3; radius <= radiusLimit; radius++)
                for (int y = -radius; y <= radius; y++)
                    for (int x = -radius; x <= radius; x++)
                    {
                        if (Math.Max(Math.Abs(x), Math.Abs(y)) != radius) continue;
                        var area = new Rectangle(origin.X + x - size.Width / 2, origin.Y + y - size.Height / 2,
                            size.Width, size.Height);
                        if (refused.Contains(area) || !DXWorldGrid.ExistCell(area.Location) ||
                            !DXWorldGrid.ExistCell(new Point(area.Right - 1, area.Bottom - 1))) continue;
                        PointF pos = CenterOf(area);
                        preview.Position = pos;
                        if (preview.CellArea != area) continue;
                        aligned++;
                        if (!(bool)CheckArea.Invoke(preview, new object[] { (int)pos.X, (int)pos.Y })) continue;
                        areas++;
                        bool valid = true;
                        for (int j = area.Top; j < area.Bottom && valid; j++)
                            for (int i = area.Left; i < area.Right && valid; i++)
                                valid = (bool)CheckCell.Invoke(preview, new object[] { i, j });
                        if (!valid) continue;
                        var target = Hud.MakeTarget(new Hud.Target { Pos = pos, Size = size });
                        if ((Rectangle)Area.Invoke(target, null) != area ||
                            Builds.SiteHasPlayerStructure(target, center, out _)) continue;
                        sites++;
                        int value;
                        if (score != null)
                            value = Convert.ToInt32(score.Invoke(Supply.Invoke(map, new object[] { area, preview }), null));
                        else if (kind == "EnergyWoodTower") value = radius;
                        else if (kind == "Market")
                        {
                            var coverage = (Rectangle)Enhancer.Invoke(preview, null);
                            value = homes.Count(h => coverage.Contains(h.CellArea));
                        }
                        else return area;
                        if (value > rating) { best = area; rating = value; }
                    }
        }
        finally { preview.Position = saved; }
        Log.Info($"NATIVE PLAY survey kind={kind} aligned={aligned} areas={areas} sites={sites} yield={rating}");
        return best;
    }

    NetCommand Project(List<DXEntity> entities, long tick, int player)
    {
        // Sort by a stable gameplay priority, then by entity and command ID.
        // A legal command may still be refused when it reaches the HUD.
        var options = new List<(int Priority, DXEntity Owner, object Command, Type Output)>();
        foreach (var b in entities)
        {
            if (!Structure.IsInstanceOfType(b)) continue;
            string building = EntityName(b.GetType());
            if (building != "WoodWorkshop" && building != "SoldiersCenter" && building != "TentHouse") continue;
            foreach (var cmd in Commands(b))
            {
                if (Technology.IsInstanceOfType(cmd) && studying == null)
                {
                    int index = Array.IndexOf(Technologies, EntityName(cmd.GetType()));
                    if (index >= 0 && economy.Finished((int)Hud.Cmd_ID.GetValue(cmd)) == 0)
                        options.Add((index == 0 ? 0 : 3 + index, b, cmd, null));
                }
                else if (Upgrade.IsInstanceOfType(cmd) && upgrading == null &&
                    (upgraded == 0 || economy.Gold >= 350 && economy.Wood >= 25))
                {
                    var type = Product.Invoke(cmd, null) as Type;
                    if (type != null && EntityName(type) == "CottageHouse")
                        options.Add((upgraded == 0 ? 1 : 6, b, cmd, type));
                }
                else if (Train.IsInstanceOfType(cmd) && training == null && trained == 0)
                {
                    var type = Product.Invoke(cmd, null) as Type;
                    if (type != null && Army.IsAssignableFrom(type))
                        options.Add((EntityName(type) == "Ranger" ? 2 : 3, b, cmd, type));
                }
            }
        }
        foreach (var option in options.OrderBy(o => o.Priority).ThenBy(o => o.Owner.ID).ThenBy(o => Hud.CommandId(o.Command)))
        {
            if (!Legal(option.Command, option.Owner)) continue;
            var job = new Job(option.Owner, option.Command, option.Output, tick, economy);
            string action;
            if (option.Output == null) { studying = job; research++; action = "tech"; }
            else if (Upgrade.IsInstanceOfType(option.Command)) { upgrading = job; upgrades++; action = "upgrade"; }
            else { training = job; trains++; action = "train"; }
            Log.Info($"NATIVE PLAY {action} tick={tick} kind={job.Kind} command={job.Id} owner={option.Owner.ID:X}");
            return Request(player, option.Owner, option.Command, option.Owner.Position, SizeF.Empty);
        }
        return null;
    }

    internal NetCommand Next(long tick, int player)
    {
        if (tick < 1 || tick < nextTick || Mayors.RoomRound != 0) return null;
        if (!ReplayClock.Native || ReplayClock.NativeSeat || Ownership.On || SimContext.InSim ||
            player != 1 || Environment.GetEnvironmentVariable("TABMP_PROBE_PLAY") != "1" ||
            !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("TABMP_CLOUD_STORAGE")))
            throw new InvalidOperationException("Native play test requires a dedicated shared authority test room");
        nextTick = tick + 30;
        var entities = new List<DXEntity>();
        var items = new List<DXEntity>();
        foreach (DXEntity e in Engine.Entities(DXGame.Current))
        {
            if (e == null || e.Disposed || !e.InScene) continue;
            if ((Structure.IsInstanceOfType(e) || Army.IsInstanceOfType(e)) && Ownership.IsPlayers(e)) entities.Add(e);
            else if (pickup == null && pickups < 6 && Pickable.IsInstanceOfType(e)) items.Add(e);
        }
        entities.Sort((a, b) => a.ID.CompareTo(b.ID));
        var previous = economy;
        economy = new Economy();
        Observe(entities, tick);
        if (previous == null || tick >= reportAt || previous.Mayors != economy.Mayors ||
            (previous.Goal > 0 && previous.Population < previous.Goal && economy.Population >= previous.Goal))
        {
            reportAt = tick + 600;
            Log.Info($"NATIVE PLAY progress tick={tick} {Summary}");
        }
        var center = entities.FirstOrDefault(e => Center.IsInstanceOfType(e));
        if (center == null) return null;
        var request = Collect(entities, items, tick, player) ?? Project(entities, tick, player);
        if (request != null || placing != null) return request;
        var groups = entities.GroupBy(e => EntityName(e.GetType())).ToDictionary(g => g.Key, g => g.ToList());
        var counts = groups.ToDictionary(g => g.Key, g => g.Value.Count);
        int range = 14 + (counts.TryGetValue("EnergyWoodTower", out int towers) ? Math.Min(8, towers * 3) : 0);
        var homes = groups.Where(g => g.Key == "TentHouse" || g.Key == "CottageHouse" || g.Key == "StoneHouse")
            .SelectMany(g => g.Value).ToList();
        var options = Commands(center).Where(c => Build.IsInstanceOfType(c) && Hud.IsPlacement(c)).ToList();
        foreach (string kind in Plan(counts, tick).Distinct())
        {
            if (retry.TryGetValue(kind, out long after) && tick < after) continue;
            if (groups.TryGetValue(kind, out var existing) &&
                existing.Count(e => construction.Contains(e.ID)) >= (kind == "TentHouse" ? 3 : 1)) continue;
            object cmd = options.FirstOrDefault(c => Product.Invoke(c, null) is Type t && EntityName(t) == kind);
            if (cmd == null || !Legal(cmd, center)) continue;
            Rectangle area = Site(center, cmd, kind, range, homes);
            if (area.IsEmpty) { retry[kind] = tick + 450; continue; }
            retry.Remove(kind);
            attempts++;
            placing = kind;
            pending = area;
            placedAt = tick;
            Log.Info($"NATIVE PLAY build tick={tick} kind={kind} site={area}");
            return Request(player, center, cmd, CenterOf(area), area.Size);
        }
        if (tick % 900 < 30)
            Log.Info($"NATIVE PLAY waiting tick={tick} options={options.Count} {Summary}");
        return null;
    }
}
