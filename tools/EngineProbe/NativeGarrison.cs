using System;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// The game's command bar reads CUnitsHolder.Slots directly. Boarding and
// disembarking also change orders, physics and map coverage. Never run them
// on a seat. Mirror only the slot references and the occupants' display state.
internal sealed class NativeGarrison
{
    const string Holder = "ZX.Components.CUnitsHolder", Selector = "ZX.Components.CSelectable";
    const int Enabled = 1, Inside = 2, Unchanged = ushort.MaxValue;
    static readonly Type HolderType = G.T(Holder), Selectable = G.T(Selector),
        Marker = G.T("ZX.Components.CInsideBuilding"), Unit = G.T("ZX.Entities.Unit");
    static readonly Func<DXComponent, DXEntityRef[]> Slots = Getter<DXEntityRef[]>(Holder + "::get_Slots");
    static readonly Func<DXComponent, int> Capacity = Getter<int>(Holder + "::get_NTotalSlots");
    static readonly Func<DXComponent, bool> CanSelect = Getter<bool>(Selector + "::get_Enabled"),
        Selected = Getter<bool>(Selector + "::get_Selected");
    static readonly MethodInfo Enable = G.M(Selector + "::set_Enabled"), Select = G.M(Selector + "::set_Selected"),
        CurrentHud = G.M("Class54::smethod_1"), Refresh = G.M("Class54::method_51");

    static Func<DXComponent, T> Getter<T>(string name)
    {
        var p = Expression.Parameter(typeof(DXComponent));
        var method = G.M(name);
        return Expression.Lambda<Func<DXComponent, T>>(
            Expression.Call(Expression.Convert(p, method.DeclaringType), method), p).Compile();
    }

    // Called only by the native seat installer. OnSceneRemoved and OnMessage
    // invoke method_8 (empty the tower). OnSceneAdded defers method_9 (restore
    // occupants' physics and orders). Keep the initial save load untouched.
    internal static void Install(Harmony h)
    {
        h.Patch(G.M(Holder + "::method_8"), prefix: new HarmonyMethod(typeof(NativeGarrison), nameof(Allow)));
        h.Patch(G.M(Holder + "::method_9"), prefix: new HarmonyMethod(typeof(NativeGarrison), nameof(Allow)));
    }

    static bool Allow() => !ReplayClock.NativeSeat || !Session.LockstepRunning;

    static DXComponent Find(DXEntity e, Type type)
    {
        foreach (var c in e.Components)
            if (type.IsInstanceOfType(c)) return c;
        return null;
    }

    // Bind once per actor lifetime. Only holders join the existing sparse
    // observation pass. There is no parallel access to references or selection.
    internal static DXComponent Track(DXEntity e) => Find(e, HolderType);

    internal static ulong Occupant(DXEntity tower, int slot)
    {
        var holder = Track(tower);
        if (holder == null || slot < 0 || slot >= Capacity(holder)) return 0;
        var slots = Slots(holder);
        return slots != null && slot < slots.Length ? slots[slot].IDEntity : 0;
    }

    internal static void Retire(DXComponent holder)
    {
        var slots = Slots(holder);
        if (slots != null) Array.Clear(slots, 0, slots.Length);
    }

    struct Row
    {
        internal ulong Host, Member;
        internal DXEntity Tower, Soldier;
        internal DXEntityRef[] Slots;
        internal DXComponent Selector;
        internal byte Index, Flags;
        internal float Height;
        internal int Depth;

        internal bool Same(Row r) => Host == r.Host && Member == r.Member && Index == r.Index &&
            Flags == r.Flags && Height == r.Height && Depth == r.Depth &&
            ReferenceEquals(Tower, r.Tower) && ReferenceEquals(Soldier, r.Soldier) &&
            ReferenceEquals(Slots, r.Slots) && ReferenceEquals(Selector, r.Selector);
    }

    List<Row> last = new(), next = new();
    readonly HashSet<ulong> members = new();
    readonly HashSet<(ulong, byte)> positions = new();
    bool started;

    static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid native garrison");
    }

    static bool Live(DXEntity e, ulong id) => id != 0 && e != null && !e.Disposed && e.InScene && e.ID == id;

    static Row Sample(DXEntity member)
    {
        var selector = Find(member, Selectable);
        return new Row
        {
            Soldier = member, Member = member.ID, Selector = selector,
            Flags = (byte)((selector != null && CanSelect(selector) ? Enabled : 0) |
                            (Find(member, Marker) != null ? Inside : 0)),
            Height = member.H, Depth = member.Z_Offset
        };
    }

    internal void Observe(DXEntity tower, DXComponent holder)
    {
        var slots = Slots(holder);
        if (slots == null) return;
        for (int i = 0; i < slots.Length; i++)
        {
            // DXEntityRef.Entity caches the result. Read only the raw ID on
            // the authority, including when a member has just died.
            ulong id = slots[i].IDEntity;
            if (id == 0) continue;
            var member = DXGame.Current.GetEntityByID(id);
            if (!Live(member, id) || !Unit.IsInstanceOfType(member) || i >= Capacity(holder)) continue;
            if (members.Contains(id)) continue;
            var row = Sample(member);
            if (row.Selector == null) continue;
            Check(i <= byte.MaxValue);
            members.Add(id);
            row.Host = tower.ID;
            row.Tower = tower;
            row.Slots = slots;
            row.Index = (byte)i;
            next.Add(row);
        }
    }

    // Also seed both ends from the original save. A restored member might
    // already have left the tower at tick zero or before a return checkpoint.
    internal void Commit()
    {
        (last, next) = (next, last);
        next.Clear();
        members.Clear();
        positions.Clear();
    }

    internal void Write(BinaryWriter w)
    {
        // method_6 zeros H, LastH and Z immediately, but restores selection
        // on the next frame. Keep watching that member until actually free.
        foreach (var old in last)
        {
            if (members.Contains(old.Member) || !Live(old.Soldier, old.Member) ||
                !ReferenceEquals(old.Soldier, DXGame.Current.GetEntityByID(old.Member))) continue;
            var row = Sample(old.Soldier);
            if (row.Selector != null && (row.Flags != Enabled || row.Height != 0 || row.Depth != 0))
                next.Add(row);
        }
        bool same = started && next.Count == last.Count;
        for (int i = 0; same && i < next.Count; i++) same = next[i].Same(last[i]);
        Commit();
        if (same) w.Write((ushort)Unchanged);
        else WriteCheckpoint(w);
        started = true;
    }

    internal void WriteCheckpoint(BinaryWriter w)
    {
        Check(last.Count < Unchanged);
        w.Write((ushort)last.Count);
        foreach (var row in last)
        {
            w.Write(row.Host);
            w.Write(row.Member);
            w.Write(row.Index);
            w.Write(row.Flags);
            w.Write(row.Height);
            w.Write(row.Depth);
        }
    }

    void Resolve(Row row)
    {
        Check(row.Member != 0 && row.Host != row.Member && members.Add(row.Member) &&
              row.Flags <= (Inside | Enabled) && row.Height >= -65536 && row.Height <= 65536 &&
              row.Depth >= -65536 && row.Depth <= 65536);
        var game = DXGame.Current;
        row.Soldier = game.GetEntityByID(row.Member);
        Check(Live(row.Soldier, row.Member) && Unit.IsInstanceOfType(row.Soldier));
        row.Selector = Find(row.Soldier, Selectable);
        Check(row.Selector != null);
        if (row.Host != 0)
        {
            row.Tower = game.GetEntityByID(row.Host);
            Check(Live(row.Tower, row.Host) && positions.Add((row.Host, row.Index)));
            var holder = Track(row.Tower);
            Check(holder != null);
            row.Slots = Slots(holder);
            Check(row.Slots != null && row.Index < row.Slots.Length && row.Index < Capacity(holder));
        }
        else Check(row.Index == 0);
        next.Add(row);
    }

    static void Display(Row row, bool handoff)
    {
        var unit = row.Soldier;
        bool enabled = (row.Flags & Enabled) != 0;
        bool deselect = !enabled && Selected(row.Selector);
        bool transfer = handoff && deselect && row.Host != 0 && Hud.SelectedEntities().Count == 1;
        // The native setter can refuse a selection change once disabled.
        if (deselect) Select.Invoke(row.Selector, new object[] { false });
        if (CanSelect(row.Selector) != enabled) Enable.Invoke(row.Selector, new object[] { enabled });
        if (transfer)
        {
            // method_4 selects the tower only for a single locally selected
            // occupant. Other players' selections never enter the packet.
            var target = Find(row.Tower, Selectable);
            if (target != null && CanSelect(target)) Select.Invoke(target, new object[] { true });
        }
        var marker = Find(unit, Marker);
        if ((row.Flags & Inside) != 0)
        {
            if (marker == null) unit.AddComponent((DXComponent)Activator.CreateInstance(Marker));
        }
        else if (marker != null) unit.RemoveComponent(marker);
        unit.LastH = unit.H = row.Height;
        unit.Z_Offset = row.Depth;
    }

    internal void Read(BinaryReader r, bool returning, bool lifetimesChanged)
    {
        int count = r.ReadUInt16();
        if (count == Unchanged)
        {
            Check(started && !returning);
            if (!lifetimesChanged || last.Count == 0) return;
            // Deaths elsewhere are frequent during waves. Only resolve slots
            // if a linked lifetime changed. Retire clears even pooled towers.
            bool rebind = false;
            foreach (var old in last)
                if (!Live(old.Soldier, old.Member) || old.Host != 0 &&
                    (!Live(old.Tower, old.Host) || old.Slots[old.Index].IDEntity != old.Member))
                {
                    rebind = true;
                    break;
                }
            if (!rebind) return;
            foreach (var old in last) Resolve(old);
        }
        else
        {
            for (int i = 0; i < count; i++)
                Resolve(new Row { Host = r.ReadUInt64(), Member = r.ReadUInt64(), Index = r.ReadByte(),
                    Flags = r.ReadByte(), Height = r.ReadSingle(), Depth = r.ReadInt32() });
        }

        // Resolve the whole roster before modifying any native references.
        // Clear first so slot swaps never run a local extraction or respawn.
        foreach (var old in last)
        {
            if (Live(old.Tower, old.Host) && old.Slots[old.Index].IDEntity == old.Member)
                old.Slots[old.Index] = default;
            if (!members.Contains(old.Member) && Live(old.Soldier, old.Member) &&
                ReferenceEquals(old.Soldier, DXGame.Current.GetEntityByID(old.Member)))
                Display(new Row { Soldier = old.Soldier, Selector = old.Selector, Flags = Enabled }, false);
        }
        foreach (var row in next)
        {
            if (row.Host != 0) row.Slots[row.Index] = new DXEntityRef { Entity = row.Soldier };
            Display(row, !returning);
        }
        if (last.Count != 0 || next.Count != 0)
        {
            // Class54.method_51 only marks the command bar dirty.
            var hud = CurrentHud.Invoke(null, null);
            if (hud != null) Refresh.Invoke(hud, null);
        }
        Commit();
        started = true;
    }
}
