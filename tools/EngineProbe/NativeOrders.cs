using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

// Per entity lifetime. Replicate the data consumed by the game's HUD and
// visual components. The command setters can cancel orders and refund costs,
// so no command or queue operation is dispatched on a display replica.
internal sealed class NativeOrders
{
    const int Current = 1, Queue = 2, Progress = 4, Rally = 8, Completed = 16, Targeting = 32, Hiring = 64;
    const int MaxOrders = 256, MaxPath = 512, MaxCompleted = 4096, Absent = ushort.MaxValue;
    const string Entity = "ZX.Entities.ZXEntity", Controller = "ZX.Components.CCommandable",
        Job = "ZX.Components.CBuilder", Route = "ZX.Components.CRallyPoint",
        Order = "ZX.Commands.ZXOrder", Building = "ZX.Entities.Building", Inn = "ZX.Entities.TheInn";

    readonly DXEntity actor;
    // The controller can change at runtime. Only this constructor's exact
    // type check can exclude an actor from all subsequent queue reads.
    internal bool Tracked => actor != null;
    readonly int allowed;
    State state;
    int mask;
    bool reading;

    // Most tracked entities are zombies. Exclude them before touching their
    // components or allocating any queue, target, path or progress storage.
    internal NativeOrders(DXEntity actor)
    {
        if (actor == null) throw new ArgumentNullException(nameof(actor));
        if (!Controllable(actor)) return;
        this.actor = actor;
        allowed = Current | Queue | Progress | Rally | Targeting;
        if (BuildingType.IsInstanceOfType(actor))
        {
            allowed |= Completed;
            if (InnType.IsInstanceOfType(actor)) allowed |= Hiring;
        }
    }

    struct Item
    {
        public int Id;
        public Hud.Target Target;
    }

    sealed class State
    {
        internal bool Active;
        internal object Command;
        internal Func<object, int> ReadSetting;
        internal int RawId, Setting, SlotId;
        internal Hud.Target Target;
        internal Item[] Items;
        internal bool HasJob;
        internal float Factor;
        internal int MaxLife, Repaired;
        internal byte Style;
        internal PointF[] Path;
        internal int Mode;
        internal int[] Done;
        internal bool ExtraAttack;
        internal int Priority, Range;
        internal Offers Mercenaries;
    }

    // The inn changes its clocks even while the available recruits stay
    // the same. Keep that frequent delta independent of the slot list.
    // Preserve repeated templates and empty slots at their exact indexes.
    sealed class Offers
    {
        const int Unchanged = Absent - 1, MaxSlots = 256;
        static readonly FieldInfo Built = G.F(Inn + "::int_3"), Active = G.F(Inn + "::int_4"),
            Slots = G.F(Inn + "::list_5");
        static readonly Func<object, int> GetBuilt = Get<int>(Built), GetActive = Get<int>(Active);
        static readonly Func<object, List<DXEntityTemplate>> GetSlots = Get<List<DXEntityTemplate>>(Slots);
        static readonly Action<object, int, int> SetClocks = ClockWriter();
        static readonly MethodInfo CurrentHud = G.M("Class54::smethod_1"), Refresh = G.M("Class54::method_51");

        static Action<object, int, int> ClockWriter()
        {
            var owner = Expression.Parameter(typeof(object));
            var inn = Expression.Convert(owner, InnType);
            var built = Expression.Parameter(typeof(int));
            var active = Expression.Parameter(typeof(int));
            return Expression.Lambda<Action<object, int, int>>(Expression.Block(
                Expression.Assign(Expression.Field(inn, Built), built),
                Expression.Assign(Expression.Field(inn, Active), active)), owner, built, active).Compile();
        }

        int built, active;
        ulong[] ids;
        bool changed;

        internal bool Capture(DXEntity owner)
        {
            int start = GetBuilt(owner), time = GetActive(owner);
            bool clocks = start != built || time != active;
            built = start;
            active = time;
            var slots = GetSlots(owner);
            changed = slots?.Count != ids?.Length;
            if (slots == null) ids = null;
            else
            {
                int count = slots.Count;
                Check(count <= MaxSlots, "too many inn offers");
                if (changed) ids = count == 0 ? Array.Empty<ulong>() : new ulong[count];
                for (int i = 0; i < count; i++)
                {
                    var template = slots[i];
                    ulong id = template?.ID ?? 0;
                    Check(template == null || id != 0, "missing mercenary template ID");
                    if (ids[i] == id) continue;
                    changed = true;
                    ids[i] = id;
                }
            }
            return changed || clocks;
        }

        internal void Write(BinaryWriter writer, bool full)
        {
            writer.Write(built);
            writer.Write(active);
            if (!full && !changed) { writer.Write((ushort)Unchanged); return; }
            writer.Write((ushort)(ids?.Length ?? Absent));
            if (ids != null) foreach (ulong id in ids) writer.Write(id);
        }

        internal readonly struct Update
        {
            readonly int built, active;
            readonly bool replace;
            readonly List<DXEntityTemplate> slots;

            internal Update(BinaryReader reader, bool full)
            {
                built = reader.ReadInt32();
                active = reader.ReadInt32();
                int count = reader.ReadUInt16();
                replace = count != Unchanged;
                slots = null;
                Check(replace || !full, "missing initial inn offers");
                if (!replace || count == Absent) return;
                Check(count <= MaxSlots, "invalid inn offer count");
                slots = new List<DXEntityTemplate>(count);
                for (int i = 0; i < count; i++)
                {
                    ulong id = reader.ReadUInt64();
                    if (id == 0) { slots.Add(null); continue; }
                    Check(DXProject.Current.EntityTemplates.TryGetValue(id, out var local) &&
                        local != null && local.ID == id, "unknown mercenary template");
                    slots.Add(local);
                }
            }

            internal void Apply(DXEntity owner)
            {
                SetClocks(owner, built, active);
                if (!replace) return;
                var current = GetSlots(owner);
                if (current == null || slots == null)
                {
                    if (current == slots) return;
                    Slots.SetValue(owner, slots);
                }
                else
                {
                    int i = 0;
                    while (i < current.Count && i < slots.Count && ReferenceEquals(current[i], slots[i])) i++;
                    if (i == current.Count && i == slots.Count) return;
                    // Keep the list referenced by the native HUD. No hiring
                    // callbacks, random roster generation or resource changes.
                    current.Clear();
                    current.AddRange(slots);
                }
                var hud = CurrentHud.Invoke(null, null);
                if (hud != null) Refresh.Invoke(hud, null);
            }
        }
    }

    static void Check(bool valid, string error)
    {
        if (!valid) throw new InvalidDataException("Native orders: " + error);
    }

    static bool Same(in Hud.Target a, in Hud.Target b) =>
        a.Entity == b.Entity && a.Pos == b.Pos && a.Size == b.Size && a.Origin == b.Origin;

    static void Validate(PointF p) =>
        Check(Math.Abs(p.X) <= 1000000 && Math.Abs(p.Y) <= 1000000, "invalid point");

    static void Validate(in Hud.Target t)
    {
        Validate(t.Pos);
        Validate(t.Origin);
        Validate(new PointF(t.Size.Width, t.Size.Height));
    }

    static void Validate(float factor, int max, int repaired) =>
        Check(factor >= 0 && factor <= 1 && max >= 0 && repaired >= 0, "invalid progress");

    static void Put(BinaryWriter w, in Hud.Target t)
    {
        Validate(t);
        w.Write(t.Entity);
        w.Write(t.Pos.X); w.Write(t.Pos.Y);
        w.Write(t.Size.Width); w.Write(t.Size.Height);
        w.Write(t.Origin.X); w.Write(t.Origin.Y);
    }

    static Hud.Target Target(BinaryReader r)
    {
        var t = new Hud.Target {
            Entity = r.ReadUInt64(), Pos = new PointF(r.ReadSingle(), r.ReadSingle()),
            Size = new SizeF(r.ReadSingle(), r.ReadSingle()), Origin = new PointF(r.ReadSingle(), r.ReadSingle())
        };
        Validate(t);
        return t;
    }

    // Queue entries are ZXOrder value types. Their raw IDCommand is distinct
    // from the slot-aware id used to capture player input.
    bool CaptureQueue(IList list)
    {
        if (list == null)
        {
            bool removed = state.Items != null;
            state.Items = null;
            return removed;
        }
        lock (list)
        {
            int count = list.Count;
            Check(count <= MaxOrders, "oversized queue");
            var items = state.Items;
            bool changed = items == null || count != items.Length;
            if (changed) items = state.Items = count == 0 ? Array.Empty<Item>() : new Item[count];
            for (int i = 0; i < count; i++)
            {
                var order = QueueItem(list, i);
                if (items[i].Id == order.Id && Same(items[i].Target, order.Target)) continue;
                items[i] = order;
                changed = true;
            }
            return changed;
        }
    }

    static bool Copy<T>(List<T> values, ref T[] snapshot, int max, Func<T, T, bool> same) where T : struct
    {
        if (values == null)
        {
            bool removed = snapshot != null;
            snapshot = null;
            return removed;
        }
        lock (values)
        {
            Check(values.Count <= max, "oversized list");
            if (snapshot == null || values.Count != snapshot.Length)
            {
                snapshot = values.ToArray();
                return true;
            }
            bool changed = false;
            for (int i = 0; i < snapshot.Length; i++)
                if (!same(snapshot[i], values[i])) { snapshot[i] = values[i]; changed = true; }
            return changed;
        }
    }

    void Components(out DXComponent builder, out DXComponent rally)
    {
        builder = rally = null;
        var list = actor.Components;
        if (list == null) return;
        for (int i = 0; i < list.Count; i++)
        {
            var component = list[i];
            if (component == null) continue;
            if (component.GetType() == BuilderType) builder = component;
            else if (component.GetType() == RallyType) rally = component;
        }
    }

    internal bool Capture(bool full)
    {
        if (actor == null) return false;
        if (reading) throw new InvalidOperationException("Cannot capture a private view");
        mask = 0;
        object controller = Player(actor) ? Commands(actor) : null;
        if (controller == null)
        {
            // A fresh checkpoint taken during this gap carries no order
            // baseline. When control returns, every seat needs a full record,
            // even if only a progress field changed in the interim.
            state = null;
            return false;
        }
        if (full || state == null) mask = allowed;
        var s = state ??= new State();
        object command = Command(controller);
        bool replaced = !ReferenceEquals(command, s.Command);
        if (replaced) s.ReadSetting = command == null ? null : SettingReader(command.GetType());
        int raw = command == null ? 0 : RawCommandId(command);
        int setting = s.ReadSetting?.Invoke(command) ?? 0;
        // Slots can change on the same command object. Cache both IDs here
        // so checkpoints never inspect live commands or publish queue bindings.
        if (replaced || raw != s.RawId || setting != s.Setting)
        {
            mask |= Current;
            s.Command = command;
            s.RawId = raw;
            s.Setting = setting;
            s.SlotId = command == null ? 0 : Hud.CommandId(command);
        }
        bool active = Active(controller);
        var target = CommandTarget(controller);
        if (active != s.Active || !Same(s.Target, target))
        {
            mask |= Current;
            s.Active = active;
            s.Target = target;
        }
        if (CaptureQueue(Orders(controller))) mask |= Queue;
        Components(out var builder, out var rally);
        if (s.HasJob != (builder != null)) mask |= Progress;
        s.HasJob = builder != null;
        if (builder != null)
        {
            float factor = Factor(builder);
            int max = MaxLife(builder), repaired = LifeRepaired(builder);
            byte style = StyleId(Style(builder));
            if (factor != s.Factor || max != s.MaxLife || repaired != s.Repaired || style != s.Style)
                mask |= Progress;
            s.Factor = factor; s.MaxLife = max; s.Repaired = repaired; s.Style = style;
        }
        int mode = rally == null ? 0 : RallyMode(rally);
        if (Copy(rally == null ? null : RallyPath(rally), ref s.Path, MaxPath, (a, b) => a == b) || mode != s.Mode)
            mask |= Rally;
        s.Mode = mode;
        if ((allowed & Completed) != 0 && Copy(Finished(actor), ref s.Done, MaxCompleted, (a, b) => a == b))
            mask |= Completed;
        bool extra = ExtraAttack(actor);
        int priority = Priority(actor), range = RangeBonus(actor);
        if (s.ExtraAttack != extra || s.Priority != priority || s.Range != range) mask |= Targeting;
        s.ExtraAttack = extra; s.Priority = priority; s.Range = range;
        if ((allowed & Hiring) != 0 && (s.Mercenaries ??= new Offers()).Capture(actor)) mask |= Hiring;
        return mask != 0;
    }

    internal void Write(BinaryWriter writer)
    {
        if (reading || mask == 0) throw new InvalidOperationException("Missing native order changes");
        WriteCore(writer, mask);
    }

    // An actor losing its controller drops the baseline in Capture. It
    // must not send an old queue to a returning seat during that interval.
    internal bool HasBaseline => state != null && !reading;

    internal void WriteCheckpoint(BinaryWriter writer)
    {
        if (!HasBaseline) throw new InvalidOperationException("Missing native order baseline");
        WriteCore(writer, allowed);
    }

    void WriteCore(BinaryWriter writer, int mask)
    {
        var s = state;
        writer.Write((byte)mask);
        if ((mask & Current) != 0)
        {
            bool targeted = !Same(s.Target, default);
            writer.Write((byte)((s.Active ? 1 : 0) | (s.Command != null ? 2 : 0) | (targeted ? 4 : 0)));
            if (s.Command != null)
            {
                writer.Write(s.RawId);
                writer.Write(s.SlotId);
            }
            if (targeted) Put(writer, s.Target);
        }
        if ((mask & Queue) != 0)
        {
            writer.Write((ushort)(s.Items?.Length ?? Absent));
            if (s.Items != null)
                foreach (var item in s.Items) { writer.Write(item.Id); Put(writer, item.Target); }
        }
        if ((mask & Progress) != 0)
        {
            writer.Write(s.HasJob);
            if (s.HasJob)
            {
                Validate(s.Factor, s.MaxLife, s.Repaired);
                writer.Write(s.Factor);
                writer.Write(s.MaxLife);
                writer.Write(s.Repaired);
                writer.Write(s.Style);
            }
        }
        if ((mask & Rally) != 0)
        {
            writer.Write((ushort)(s.Path?.Length ?? Absent));
            if (s.Path != null)
            {
                writer.Write(s.Mode);
                foreach (var p in s.Path) { Validate(p); writer.Write(p.X); writer.Write(p.Y); }
            }
        }
        if ((mask & Completed) != 0)
        {
            writer.Write((ushort)(s.Done?.Length ?? Absent));
            if (s.Done != null) foreach (int id in s.Done) writer.Write(id);
        }
        if ((mask & Targeting) != 0)
        {
            writer.Write(s.ExtraAttack);
            writer.Write(s.Priority);
            writer.Write(s.Range);
        }
        if ((mask & Hiring) != 0) s.Mercenaries.Write(writer, mask == allowed);
    }

    static object Registered(int id)
    {
        object cmd = FindCommand(id);
        Check(cmd != null && Hud.CommandType.IsInstanceOfType(cmd) && RawCommandId(cmd) == id,
            "unregistered order");
        return cmd;
    }

    static int Count(BinaryReader r, int max)
    {
        int n = r.ReadUInt16();
        Check(n == Absent || n <= max, "invalid list length");
        return n;
    }

    static object EnumValue(FieldInfo field, int id)
    {
        object value = Enum.ToObject(field.FieldType, id);
        Check(Enum.IsDefined(field.FieldType, value) && Convert.ToInt32(value) == id, "invalid command option");
        return value;
    }

    // Assign only known local data types. The target stores an IDEntity
    // in a new DXEntityRef, so it can refer to a later birth in this frame.
    internal void Read(BinaryReader reader)
    {
        Check(actor != null && Player(actor) && state == null, "unsupported order owner");
        object controller = Commands(actor);
        Check(controller != null, "missing command component");
        int changes = reader.ReadByte();
        Check(changes != 0 && (changes & ~allowed) == 0 && (reading || changes == allowed), "invalid order mask");
        bool active = false, hasJob = false;
        object cmd = null, style = null, mode = null;
        Hud.Target target = default;
        bool extra = false;
        object priority = null;
        int range = 0;
        IList orders = null;
        float factor = 0;
        int max = 0, repaired = 0;
        List<PointF> path = null;
        List<int> done = null;
        if ((changes & Current) != 0)
        {
            byte flags = reader.ReadByte();
            Check(flags <= 7, "unknown command flags");
            active = (flags & 1) != 0;
            if ((flags & 2) != 0)
            {
                int raw = reader.ReadInt32(), id = reader.ReadInt32();
                cmd = Hud.CommandFromId(id, new[] { actor });
                if (cmd == null || RawCommandId(cmd) != raw) cmd = Registered(raw);
                Check(Hud.CommandId(cmd) == id, "unknown command slot");
            }
            if ((flags & 4) != 0) target = Target(reader);
        }
        if ((changes & Queue) != 0)
        {
            int n = Count(reader, MaxOrders);
            if (n != Absent)
            {
                orders = CreateOrders(n);
                for (int i = 0; i < n; i++)
                {
                    int id = reader.ReadInt32();
                    Registered(id);
                    AppendOrder(orders, id, Target(reader));
                }
            }
        }
        if ((changes & Progress) != 0)
        {
            byte present = reader.ReadByte();
            Check(present <= 1, "invalid job presence");
            hasJob = present != 0;
            if (hasJob)
            {
                factor = reader.ReadSingle();
                max = reader.ReadInt32();
                repaired = reader.ReadInt32();
                Validate(factor, max, repaired);
                int index = reader.ReadByte();
                Check(index < Styles.Length || index == byte.MaxValue, "unknown progress meter");
                if (index < Styles.Length) style = Styles[index]();
            }
        }
        if ((changes & Rally) != 0)
        {
            int n = Count(reader, MaxPath);
            if (n != Absent)
            {
                mode = EnumValue(ModeField, reader.ReadInt32());
                path = new List<PointF>(n);
                for (int i = 0; i < n; i++)
                {
                    var point = new PointF(reader.ReadSingle(), reader.ReadSingle());
                    Validate(point);
                    path.Add(point);
                }
            }
        }
        if ((changes & Completed) != 0)
        {
            int n = Count(reader, MaxCompleted);
            if (n != Absent)
            {
                done = new List<int>(n);
                for (int i = 0; i < n; i++)
                {
                    int id = reader.ReadInt32();
                    Registered(id);
                    done.Add(id);
                }
            }
        }
        if ((changes & Targeting) != 0)
        {
            byte useExtra = reader.ReadByte();
            Check(useExtra <= 1, "invalid attack mode");
            extra = useExtra != 0;
            priority = EnumValue(PriorityField, reader.ReadInt32());
            range = reader.ReadInt32();
            Check(range >= -1000000 && range <= 1000000, "invalid range bonus");
        }
        var offers = (changes & Hiring) != 0 ? new Offers.Update(reader, changes == allowed) : default;
        // Stage the entire record before changing the private HUD. Do not
        // call CCommandable.set_IDCommand, queue methods or completion code.
        if ((changes & Current) != 0)
        {
            AssignCurrent(controller, cmd, active, target);
        }
        if ((changes & Queue) != 0) QueueField.SetValue(controller, orders);
        if ((changes & Completed) != 0) DoneField.SetValue(actor, done);
        if ((changes & Targeting) != 0)
        {
            ExtraField.SetValue(actor, extra);
            PriorityField.SetValue(actor, priority);
            RangeField.SetValue(actor, range);
        }
        if ((changes & (Progress | Rally)) != 0)
        {
            Components(out var builder, out var rally);
            if ((changes & Progress) != 0 && Ensure(BuilderType, builder, hasJob) is DXComponent job)
            {
                FactorField.SetValue(job, factor);
                MaxField.SetValue(job, max);
                RepairedField.SetValue(job, repaired);
                StyleField.SetValue(job, style);
            }
            if ((changes & Rally) != 0 && Ensure(RallyType, rally, path != null) is DXComponent route)
            {
                ModeField.SetValue(route, mode);
                PathField.SetValue(route, path);
            }
        }
        if ((changes & Hiring) != 0) offers.Apply(actor);
        reading = true;
    }

    DXComponent Ensure(Type type, DXComponent existing, bool present)
    {
        if (present && existing == null)
        {
            existing = (DXComponent)Activator.CreateInstance(type);
            actor.AddComponent(existing);
        }
        if (!present && existing != null) actor.RemoveComponent(existing);
        return present ? existing : null;
    }

    // Resolve against the build-specific name map once. No field name, type
    // token, method or object graph is selected by the network.
    static readonly Type BuilderType = G.T(Job), RallyType = G.T(Route), OrderType = G.T(Order),
        BuildingType = G.T(Building), InnType = G.T(Inn);
    static readonly FieldInfo CommandField = G.F(Controller + "::zxcommand_0"),
        ActiveField = G.F(Controller + "::bool_0"), TargetField = G.F(Controller + "::zxcommandTarget_0"),
        QueueField = G.F(Controller + "::list_2"), IdField = G.F(Order + "::int_0"),
        OrderTargetField = G.F(Order + "::zxcommandTarget_0"), DoneField = G.F(Building + "::list_3"),
        FactorField = G.F(Job + "::float_0"), MaxField = G.F(Job + "::int_0"),
        RepairedField = G.F(Job + "::int_1"), StyleField = G.F(Job + "::style_0"),
        ModeField = G.F(Route + "::tmode_0"), PathField = G.F(Route + "::list_0"),
        ExtraField = G.F(Entity + "::bool_1"), PriorityField = G.F(Entity + "::zxtargetPriorityType_0"),
        RangeField = G.F(Entity + "::int_1");
    static readonly Func<object>[] Styles = MeterStyles();
    static readonly Func<object, bool> Controllable = Filter();
    static readonly Func<object, int> Team = Get<int>(G.F(Entity + "::zxteamType_0"));
    static readonly int PlayerId = Convert.ToInt32(Enum.Parse(G.T("ZX.ZXTeamType"), "Player"));
    static bool Player(object actor) => Team(actor) == PlayerId;
    static readonly Func<object, object> Commands = Get<object>(G.F(Entity + "::ccommandable_0")),
        Command = Get<object>(CommandField), Style = Get<object>(StyleField);
    static readonly Func<object, bool> Active = Get<bool>(ActiveField);
    static readonly Func<object, bool> ExtraAttack = Get<bool>(ExtraField);
    static readonly Func<object, int> Priority = Get<int>(PriorityField), RangeBonus = Get<int>(RangeField);
    static readonly Func<object, IList> Orders = Get<IList>(QueueField);
    static readonly Func<object, List<int>> Finished = Get<List<int>>(DoneField);
    static readonly Func<object, List<PointF>> RallyPath = Get<List<PointF>>(PathField);
    static readonly Func<object, int> RallyMode = Get<int>(ModeField),
        MaxLife = Get<int>(MaxField), LifeRepaired = Get<int>(RepairedField);
    static readonly Func<object, float> Factor = Get<float>(FactorField);
    static readonly Func<object, Hud.Target> CommandTarget = ReadTarget();
    static readonly Func<IList, int, Item> QueueItem = ReadItem();

    static Func<object, bool> Filter()
    {
        var obj = Expression.Parameter(typeof(object));
        return Expression.Lambda<Func<object, bool>>(Expression.AndAlso(
            Expression.TypeIs(obj, G.T(Entity)),
            Expression.Not(Expression.TypeIs(obj, G.T("ZX.Entities.Zombie")))), obj).Compile();
    }

    static Func<object, T> Get<T>(FieldInfo field)
    {
        var obj = Expression.Parameter(typeof(object));
        var access = Expression.Field(Expression.Convert(obj, field.DeclaringType), field);
        return Expression.Lambda<Func<object, T>>(Expression.Convert(access, typeof(T)), obj).Compile();
    }

    // Index List<ZXOrder> directly. IList.get_Item would box every order
    // on every authority tick, even while training a long, unchanged queue.
    static Func<IList, int, Item> ReadItem()
    {
        var list = Expression.Parameter(typeof(IList));
        var index = Expression.Parameter(typeof(int));
        var order = Expression.Variable(OrderType);
        var get = Expression.Property(Expression.Convert(list, QueueField.FieldType), "Item", index);
        var item = Expression.MemberInit(Expression.New(typeof(Item)),
            Expression.Bind(typeof(Item).GetField(nameof(Item.Id)), Expression.Field(order, IdField)),
            Expression.Bind(typeof(Item).GetField(nameof(Item.Target)), TargetValue(Expression.Field(order, OrderTargetField))));
        var body = Expression.Block(new[] { order }, Expression.Assign(order, get), item);
        return Expression.Lambda<Func<IList, int, Item>>(body, list, index).Compile();
    }

    static Func<object, Hud.Target> ReadTarget()
    {
        var obj = Expression.Parameter(typeof(object));
        var t = Expression.Field(Expression.Convert(obj, TargetField.DeclaringType), TargetField);
        return Expression.Lambda<Func<object, Hud.Target>>(TargetValue(t), obj).Compile();
    }

    static Expression TargetValue(Expression t) =>
        Expression.MemberInit(Expression.New(typeof(Hud.Target)),
            Expression.Bind(typeof(Hud.Target).GetField(nameof(Hud.Target.Entity)),
                Expression.Property(Expression.Field(t, Hud.T_EntityRef), Hud.Ref_IDEntity)),
            Expression.Bind(typeof(Hud.Target).GetField(nameof(Hud.Target.Pos)), Expression.Field(t, Hud.T_Pos)),
            Expression.Bind(typeof(Hud.Target).GetField(nameof(Hud.Target.Size)), Expression.Field(t, Hud.T_Size)),
            Expression.Bind(typeof(Hud.Target).GetField(nameof(Hud.Target.Origin)), Expression.Field(t, Hud.T_Origin)));

    // Group orders often change hundreds of targets on one display frame.
    // Use the same members as Hud.MakeTarget without boxing the two structs,
    // and add each queue entry directly to the staged List<ZXOrder>. Neither
    // path calls the game's command setters (which can refund a production job).
    static readonly Func<object, int> RawCommandId = IdReader();
    static readonly Func<int, object> FindCommand = RegistryReader();
    static readonly Func<int, IList> CreateOrders = QueueFactory();
    static readonly Action<IList, int, Hud.Target> AppendOrder = QueueWriter();
    static readonly Action<object, object, bool, Hud.Target> AssignCurrent = CurrentWriter();

    static Func<object, int> IdReader()
    {
        var cmd = Expression.Parameter(typeof(object));
        var id = Expression.Property(Expression.Convert(cmd, Hud.Cmd_ID.DeclaringType), Hud.Cmd_ID);
        return Expression.Lambda<Func<object, int>>(id, cmd).Compile();
    }

    // Watch the inputs to the native Hud.CommandId without running its
    // reflective lookup for every unit on every tick. Hud owns the encoding.
    static readonly Dictionary<Type, Func<object, int>> Settings = new();
    static Func<object, int> SettingReader(Type type)
    {
        if (Settings.TryGetValue(type, out var read)) return read;
        const BindingFlags flags = BindingFlags.Instance | BindingFlags.Public;
        var property = type.GetProperty("NSlot", flags) ?? type.GetProperty("Delay", flags);
        if (property?.PropertyType == typeof(int) &&
            (property.Name == "NSlot" || type == G.T("ZX.Commands.DelayActivation")))
        {
            var cmd = Expression.Parameter(typeof(object));
            var value = Expression.Property(Expression.Convert(cmd, type), property);
            read = Expression.Lambda<Func<object, int>>(value, cmd).Compile();
        }
        return Settings[type] = read;
    }

    static Func<int, object> RegistryReader()
    {
        var id = Expression.Parameter(typeof(int));
        return Expression.Lambda<Func<int, object>>(Expression.Call(Hud.CommandById, id), id).Compile();
    }

    static Expression LocalTarget(Expression t)
    {
        var entity = Expression.MemberInit(Expression.New(Hud.T_EntityRef.FieldType),
            Expression.Bind(Hud.Ref_IDEntity, Expression.Field(t, nameof(Hud.Target.Entity))));
        return Expression.MemberInit(Expression.New(TargetField.FieldType),
            Expression.Bind(Hud.T_EntityRef, entity),
            Expression.Bind(Hud.T_Pos, Expression.Field(t, nameof(Hud.Target.Pos))),
            Expression.Bind(Hud.T_Size, Expression.Field(t, nameof(Hud.Target.Size))),
            Expression.Bind(Hud.T_Origin, Expression.Field(t, nameof(Hud.Target.Origin))));
    }

    static Func<int, IList> QueueFactory()
    {
        var n = Expression.Parameter(typeof(int));
        var ctor = QueueField.FieldType.GetConstructor(new[] { typeof(int) });
        return Expression.Lambda<Func<int, IList>>(Expression.New(ctor, n), n).Compile();
    }

    static Action<IList, int, Hud.Target> QueueWriter()
    {
        var list = Expression.Parameter(typeof(IList));
        var id = Expression.Parameter(typeof(int));
        var t = Expression.Parameter(typeof(Hud.Target));
        var item = Expression.MemberInit(Expression.New(OrderType),
            Expression.Bind(IdField, id), Expression.Bind(OrderTargetField, LocalTarget(t)));
        var add = Expression.Call(Expression.Convert(list, QueueField.FieldType),
            QueueField.FieldType.GetMethod("Add", new[] { OrderType }), item);
        return Expression.Lambda<Action<IList, int, Hud.Target>>(add, list, id, t).Compile();
    }

    static Action<object, object, bool, Hud.Target> CurrentWriter()
    {
        var obj = Expression.Parameter(typeof(object));
        var cmd = Expression.Parameter(typeof(object));
        var active = Expression.Parameter(typeof(bool));
        var t = Expression.Parameter(typeof(Hud.Target));
        var target = Expression.Variable(TargetField.FieldType);
        var controller = Expression.Convert(obj, CommandField.DeclaringType);
        var set = Expression.Block(new[] { target },
            Expression.Assign(target, LocalTarget(t)),
            Expression.Assign(Expression.Field(controller, CommandField), Expression.Convert(cmd, CommandField.FieldType)),
            Expression.Assign(Expression.Field(controller, ActiveField), active),
            Expression.Assign(Expression.Field(controller, TargetField), target));
        return Expression.Lambda<Action<object, object, bool, Hud.Target>>(set, obj, cmd, active, t).Compile();
    }

    static Func<object>[] MeterStyles()
    {
        Check(OrderType.IsValueType && QueueField.FieldType == typeof(List<>).MakeGenericType(OrderType) &&
              ModeField.FieldType.IsEnum && typeof(DXComponent).IsAssignableFrom(BuilderType) &&
              typeof(DXComponent).IsAssignableFrom(RallyType), "unsupported game component layout");
        var fields = new Func<object>[13];
        for (int i = 0; i < fields.Length; i++)
        {
            var f = G.F("Class42::style_" + i);
            Check(f.IsStatic && f.FieldType == StyleField.FieldType, "invalid meter type");
            // The engine replaces the table when UI scale changes.
            fields[i] = Expression.Lambda<Func<object>>(Expression.Field(null, f)).Compile();
        }
        return fields;
    }

    static byte StyleId(object style)
    {
        if (style == null) return byte.MaxValue;
        for (byte i = 0; i < Styles.Length; i++)
            if (ReferenceEquals(Styles[i](), style)) return i;
        if (style.GetType() == StyleField.FieldType) return SavedMeter.Resolve(style);
        throw new InvalidDataException("Native orders: unknown progress meter");
    }

    // A loaded CBuilder can retain the original desktop's generated images
    // and pixel sizes. Only the local preset number belongs on the wire.
    // Read the fields directly, without invoking any game UI constructors.
    static class SavedMeter
    {
        static Func<object, T> Field<T>(string name) => Get<T>(G.F("ZX.GUI.OMeter+Style::" + name));
        static readonly Func<object, int> Margin = Field<int>("int_0"), Height = Field<int>("int_1"),
            Tile = Field<int>("int_2"), Gap = Field<int>("int_3");
        static readonly Func<object, Color> Back = Field<Color>("color_0"), First = Field<Color>("color_1"),
            Second = Field<Color>("color_2"), End = Field<Color>("color_3");
        static readonly Func<object, object> Image = Field<object>("dximage_0"),
            Cap = Field<object>("dximage_1"), Fill = Field<object>("dximage_2"),
            Border = Field<object>("dxshaderEffect_Border_0");

        static bool Same(Color a, Color b) => a.IsEmpty == b.IsEmpty && a.ToArgb() == b.ToArgb();
        static bool Palette(object a, object b) =>
            Same(Back(a), Back(b)) && Same(First(a), First(b)) && Same(Second(a), Second(b));

        static bool Exact(object a, object b) =>
            Margin(a) == Margin(b) && Height(a) == Height(b) && Tile(a) == Tile(b) && Gap(a) == Gap(b) &&
            ReferenceEquals(Image(a), Image(b)) && ReferenceEquals(Cap(a), Cap(b)) &&
            ReferenceEquals(Fill(a), Fill(b)) && ReferenceEquals(Border(a), Border(b)) &&
            Palette(a, b) && Same(End(a), End(b));

        // The game's unbordered job meters use floor(8 * unit) pixels
        // in height, floor(1.6 * unit) margin and floor(3 * unit) tiles
        // (both at least one). Allow any common scale within that pixel.
        static bool JobLayout(object a)
        {
            int h = Height(a), tile = Tile(a);
            // The save round-trip turns the unused Color.Empty end cap
            // into ARGB zero. Only these borderless presets omit the cap.
            return h > 0 && Gap(a) == 1 && Border(a) == null && End(a).ToArgb() == 0 &&
                   Margin(a) == Math.Max(1, h / 5) &&
                   tile >= Math.Max(1, 3L * h / 8) && tile <= Math.Max(1, (3L * h + 2) / 8);
        }

        internal static byte Resolve(object a)
        {
            byte match = byte.MaxValue;
            for (byte i = 0; i < Styles.Length; i++)
            {
                object b = Styles[i]();
                if (b == null || !Exact(a, b)) continue;
                Check(match == byte.MaxValue, "ambiguous progress meter");
                match = i;
            }
            if (match != byte.MaxValue) return match;
            if (JobLayout(a))
            {
                // Presets 3 and 8 share their entire color ramp. The game
                // generates image caches lazily. Choose the command preset
                // for a populated image set and the construction one otherwise.
                bool empty = Image(a) == null && Cap(a) == null && Fill(a) == null;
                bool generated = Image(a)?.GetType().FullName == "DXVision.DXImageColor" &&
                    Cap(a)?.GetType().FullName == "DXVision.DXImageColor" &&
                    Fill(a)?.GetType().FullName == "DXVision.DXImageBitmap";
                if (empty || generated)
                {
                    for (byte i = 0; i < Styles.Length; i++)
                    {
                        if (i != (empty ? 8 : 3) && i != 5 && i != 9 && i != 10) continue;
                        object b = Styles[i]();
                        if (b == null || !JobLayout(b) || !Palette(a, b)) continue;
                        Check(match == byte.MaxValue, "ambiguous progress meter");
                        match = i;
                    }
                }
            }
            Check(match != byte.MaxValue, "unknown progress meter");
            return match;
        }
    }
}
