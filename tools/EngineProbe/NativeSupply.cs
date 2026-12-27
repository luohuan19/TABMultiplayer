using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.MP;

// Class54 and the building tooltips read Building's cached ZXResourcesCost.
// The original Total* getters apply market, bank and warehouse coverage from
// ZXLevelState.method_51. Keep those inputs, including the ordered list, and
// let the game calculate the displayed totals and placement previews itself.
internal sealed class NativeSupply
{
    const int Buildings = 1, Coverage = 2, Full = Buildings | Coverage;
    static readonly Type Building = G.T("ZX.Entities.Building");
    static readonly FieldInfo Cost = G.F("ZX.Entities.Building::zxresourcesCost_0"),
        List = G.F("ZX.ZXLevelState::list_7");
    static readonly Func<DXEntity, Values> Sample;
    static readonly Func<Slot, bool> Correct;

    static void Check(bool ok)
    {
        if (!ok) throw new InvalidDataException("Invalid native building supply");
    }

    // The two game builds store only eight instance integers in this value
    // type. On a mirror compare those fields in place instead of copying a
    // temporary Values struct for every building on every tick. Still check
    // the live cache and replace the entire struct on any discrepancy.
    static NativeSupply()
    {
        var type = G.T("ZX.ZXResourcesCost");
        Check(Cost.DeclaringType == Building && Cost.FieldType == type && !Cost.IsStatic && !Cost.IsInitOnly &&
            type.IsValueType && type.GetFields(BindingFlags.Instance | BindingFlags.Public |
                BindingFlags.NonPublic).Length == 8 && !List.IsStatic && !List.IsInitOnly &&
            List.FieldType == typeof(List<>).MakeGenericType(Building));
        var entity = Expression.Parameter(typeof(DXEntity));
        var cache = Expression.Field(Expression.Convert(entity, Building), Cost);
        var slot = Expression.Parameter(typeof(Slot));
        var published = Expression.Field(slot, nameof(Slot.Value));
        var building = Expression.Variable(Building);
        var load = Expression.Assign(building, Expression.Convert(Expression.Field(slot, nameof(Slot.Entity)), Building));
        var live = Expression.Field(building, Cost);
        Expression differs = null;
        var read = new MemberBinding[8];
        var write = new MemberBinding[8];
        for (int i = 0; i < 8; i++)
        {
            var game = G.F("ZX.ZXResourcesCost::int_" + i);
            var value = typeof(Values).GetField("V" + i);
            Check(game.DeclaringType == type && !game.IsStatic && !game.IsInitOnly && game.FieldType == typeof(int));
            read[i] = Expression.Bind(value, Expression.Field(cache, game));
            var expected = Expression.Field(published, value);
            var difference = Expression.NotEqual(Expression.Field(live, game), expected);
            differs = differs == null ? difference : Expression.OrElse(differs, difference);
            write[i] = Expression.Bind(game, expected);
        }
        Sample = Expression.Lambda<Func<DXEntity, Values>>(
            Expression.MemberInit(Expression.New(typeof(Values)), read), entity).Compile();
        var update = Expression.Assign(live, Expression.MemberInit(Expression.New(type), write));
        var repair = Expression.AndAlso(differs, Expression.Block(update, Expression.Constant(true)));
        Correct = Expression.Lambda<Func<Slot, bool>>(Expression.Block(new[] { building }, load, repair), slot).Compile();
    }

    internal struct Values
    {
        // Workers, food, energy, wood, stone, iron, oil, gold.
        public int V0, V1, V2, V3, V4, V5, V6, V7;

        internal bool Same(in Values v) => V0 == v.V0 && V1 == v.V1 && V2 == v.V2 && V3 == v.V3 &&
            V4 == v.V4 && V5 == v.V5 && V6 == v.V6 && V7 == v.V7;

        static int Valid(int n)
        {
            Check(n >= -1000000000 && n <= 1000000000);
            return n;
        }

        internal void Write(BinaryWriter w)
        {
            w.Write(Valid(V0)); w.Write(Valid(V1)); w.Write(Valid(V2)); w.Write(Valid(V3));
            w.Write(Valid(V4)); w.Write(Valid(V5)); w.Write(Valid(V6)); w.Write(Valid(V7));
        }

        internal void Read(BinaryReader r)
        {
            V0 = Valid(r.ReadInt32()); V1 = Valid(r.ReadInt32());
            V2 = Valid(r.ReadInt32()); V3 = Valid(r.ReadInt32());
            V4 = Valid(r.ReadInt32()); V5 = Valid(r.ReadInt32());
            V6 = Valid(r.ReadInt32()); V7 = Valid(r.ReadInt32());
        }
    }

    // A slot belongs to one lifetime, including when an ID is recycled.
    internal sealed class Slot
    {
        internal readonly DXEntity Entity;
        internal readonly ulong Id;
        internal Values Value;
        internal bool Ready;
        internal int Position;

        internal Slot(DXEntity entity) { Entity = entity; Id = entity.ID; }
    }

    internal static Slot Track(DXEntity entity) =>
        Building.IsInstanceOfType(entity) ? new Slot(entity) : null;

    List<Slot> current = new(), published = new(), coverage = new(), pending = new();
    readonly List<Slot> changes = new();
    readonly HashSet<ulong> seen = new();
    long last = -1;
    bool reading;
    int corrections;

    internal void Observe(Slot slot)
    {
        Check(slot.Id != 0 && slot.Id == slot.Entity.ID && !slot.Entity.Disposed &&
            (current.Count == 0 || current[current.Count - 1].Id < slot.Id));
        // A first packet must supply full coverage. Only a subsequent
        // mirror frame can reuse it and needs these positions.
        if (reading) slot.Position = current.Count;
        current.Add(slot);
    }

    // Only resolve IDs against the world's current projected buildings.
    // The engine's own list may briefly retain a removed object or include
    // an addition deferred until the next checksum. Never send either one.
    Slot Find(ulong id)
    {
        int lo = 0, hi = current.Count - 1;
        while (lo <= hi)
        {
            int mid = (lo + hi) >> 1;
            var slot = current[mid];
            if (slot.Id == id) return slot;
            if (slot.Id < id) lo = mid + 1;
            else hi = mid - 1;
        }
        return null;
    }

    void Finish(long tick, bool display, bool changed)
    {
        if (changed) (pending, coverage) = (coverage, pending);
        if (last < 0 || changed || (display && corrections != 0 && tick % 300 == 299))
        {
            Log.Info($"NATIVE SUPPLY tick={tick} buildings={current.Count} enhancers={coverage.Count} " +
                $"updates={changes.Count} corrections={corrections}");
            corrections = 0;
        }
        (current, published) = (published, current);
        current.Clear();
        pending.Clear();
        changes.Clear();
        seen.Clear();
        last = tick;
        reading = display;
    }

    static void Put(BinaryWriter w, List<Slot> updates, List<Slot> areas)
    {
        int flags = (updates != null ? Buildings : 0) | (areas != null ? Coverage : 0);
        w.Write((byte)flags);
        if (updates != null)
        {
            w.Write(updates.Count);
            foreach (var slot in updates)
            {
                w.Write(slot.Id);
                slot.Value.Write(w);
            }
        }
        if (areas != null)
        {
            w.Write(areas.Count);
            foreach (var slot in areas) w.Write(slot.Id);
        }
    }

    internal void Write(BinaryWriter w, long tick)
    {
        Check(!reading && tick >= 0 && tick == last + 1);
        foreach (var slot in current)
        {
            var value = Sample(slot.Entity);
            if (slot.Ready && slot.Value.Same(value)) continue;
            slot.Value = value;
            slot.Ready = true;
            changes.Add(slot);
        }
        var list = (IList)List.GetValue(Hud.LevelState());
        if (list != null)
            for (int i = 0; i < list.Count; i++)
            {
                if (!(list[i] is DXEntity e) || e.Disposed) continue;
                var slot = Find(e.ID);
                if (slot != null && ReferenceEquals(e, slot.Entity) && seen.Add(e.ID)) pending.Add(slot);
            }
        bool changed = last < 0 || pending.Count != coverage.Count;
        for (int i = 0; i < pending.Count && !changed; i++) changed = pending[i] != coverage[i];
        Put(w, last < 0 || changes.Count > 0 ? changes : null, changed ? pending : null);
        Finish(tick, false, changed);
    }

    // Reuse the last published samples. A returning player must see exactly
    // that frame without consuming any deltas for the other players.
    internal void WriteCheckpoint(BinaryWriter w, long tick)
    {
        Check(!reading && last >= 0 && last == tick && current.Count == 0);
        Put(w, published, coverage);
    }

    internal void Read(BinaryReader r, long tick)
    {
        Check(tick >= 0 && (last < 0 || reading && tick == last + 1));
        int flags = r.ReadByte();
        Check((flags & ~Full) == 0 && (last >= 0 || flags == Full));
        if ((flags & Buildings) != 0)
        {
            int count = r.ReadInt32();
            Check(count >= 0 && count <= current.Count && (last >= 0 || count == current.Count));
            ulong previous = 0;
            for (int i = 0; i < count; i++)
            {
                ulong id = r.ReadUInt64();
                // Both sequences are strictly increasing. A full update
                // must match every observed lifetime in order, including
                // when resuming a late game with thousands of buildings.
                var slot = count == current.Count ? current[i] : Find(id);
                Check(id > previous && slot != null && slot.Id == id);
                slot.Value.Read(r);
                slot.Ready = true;
                previous = id;
                changes.Add(slot);
            }
        }
        bool changed = (flags & Coverage) != 0;
        if (changed)
        {
            int n = r.ReadInt32();
            Check(n >= 0 && n <= current.Count);
            for (int i = 0; i < n; i++)
            {
                var slot = Find(r.ReadUInt64());
                Check(slot != null && seen.Add(slot.Id));
                pending.Add(slot);
            }
        }
        else
        {
            // Observe refreshed the position of every surviving lifetime.
            // A removed slot can retain an old index, so always check the
            // reference as well, including reuse of the very same ID.
            foreach (var slot in coverage)
                Check(slot.Position < current.Count && ReferenceEquals(current[slot.Position], slot));
        }
        foreach (var slot in current) Check(slot.Ready);

        // Validate both sections before touching the private HUD. A preview
        // can populate its own cache; correct local drift even on quiet ticks.
        var source = changed ? pending : coverage;
        var level = Hud.LevelState();
        var list = (IList)List.GetValue(level);
        bool replace = list == null || list.Count != source.Count;
        for (int i = 0; i < source.Count && !replace; i++) replace = !ReferenceEquals(list[i], source[i].Entity);
        if (replace)
        {
            var fresh = (IList)Activator.CreateInstance(List.FieldType);
            foreach (var slot in source) fresh.Add(slot.Entity);
            List.SetValue(level, fresh);
        }
        foreach (var slot in current)
            if (Correct(slot)) corrections++;
        Finish(tick, true, changed);
    }
}
