using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

// Upgrade.vmethod_14 copies CSelectable.Selected into its replacement.
// Only the authority runs that command. Observe its exact deferred swap,
// then let each seat transfer its own selection, never the host's.
internal sealed class NativeSelection
{
    const string Swap = "ZX.Commands.Upgrade+<>c__DisplayClass16_0";
    const int MaxLinks = AuthorityWire.MaxPlayers * AuthorityWire.NativeSelectionLimit;
    static FieldInfo first, second;
    static readonly List<Link> published = new();
    static readonly HashSet<ulong> publishedIds = new();
    static bool warned;

    // Resolve lazily so an unsupported layout can only disable selection
    // carry-over. Neither a game callback nor a packet supplies member names.
    static class Local
    {
        internal static readonly Type Structure = G.T("ZX.Entities.Structure"),
            Selectable = G.T("ZX.Components.CSelectable");
        internal static readonly Func<DXEntity, bool> Player = Test<DXEntity>("ZX.Entities.ZXEntity::get_Team", "Player"),
            Upgraded = Test<DXEntity>("ZX.Entities.Structure::get_CreatedByUpgrading");
        internal static readonly Func<DXComponent, bool> Selected = Test<DXComponent>("ZX.Components.CSelectable::get_Selected");
        internal static readonly Action<DXComponent> Select = Setter();

        // Large groups of walls can finish together. Call the game's actual
        // accessors without boxing a team and several booleans per transfer.
        static Func<T, bool> Test<T>(string name, string expected = null)
        {
            var target = Expression.Parameter(typeof(T));
            var method = G.M(name);
            Expression value = Expression.Call(Expression.Convert(target, method.DeclaringType), method);
            if (expected != null)
                value = Expression.Equal(value, Expression.Constant(Enum.Parse(method.ReturnType, expected)));
            return Expression.Lambda<Func<T, bool>>(value, target).Compile();
        }

        static Action<DXComponent> Setter()
        {
            var target = Expression.Parameter(typeof(DXComponent));
            var method = G.M("ZX.Components.CSelectable::set_Selected");
            var call = Expression.Call(Expression.Convert(target, method.DeclaringType), method, Expression.Constant(true));
            return Expression.Lambda<Action<DXComponent>>(call, target).Compile();
        }
    }

    static void Warn(Exception error)
    {
        if (warned) return;
        warned = true;
        Log.Warn("Native upgrade selection skipped: " + error.GetType().Name);
    }

    internal static void Install(Harmony h)
    {
        try
        {
            var method = G.M(Swap + "::method_0");
            first = G.F(Swap + "::zxentity_0");
            second = G.F(Swap + "::zxentity_1");
            if (method.IsStatic || method.ReturnType != typeof(void) || method.GetParameters().Length != 0 ||
                first.IsStatic || second.IsStatic || first.FieldType != second.FieldType ||
                !typeof(DXEntity).IsAssignableFrom(first.FieldType))
                throw new InvalidOperationException("Unknown upgrade callback");
            lock (published)
            {
                published.Clear();
                publishedIds.Clear();
            }
            h.Patch(method, prefix: new HarmonyMethod(typeof(NativeSelection), nameof(Before)),
                postfix: new HarmonyMethod(typeof(NativeSelection), nameof(After)));
        }
        catch (Exception error) { Warn(error); }
    }

    static bool Owned(DXEntity e) => e != null && !e.Disposed && e.InScene && e.ID != 0 &&
        Local.Structure.IsInstanceOfType(e) && Local.Player(e);

    sealed class Upgrade
    {
        internal DXEntity Old, New;
        internal ulong Id;
        internal Rectangle Area;
    }

    static void Before(object __instance, out Upgrade __state)
    {
        __state = null;
        try
        {
            var old = first.GetValue(__instance) as DXEntity;
            var next = second.GetValue(__instance) as DXEntity;
            if (old == null || next == null || old.InScene == next.InScene) return;
            if (next.InScene) (old, next) = (next, old);
            if (!Owned(old) || !Local.Structure.IsInstanceOfType(next) || old.CellArea != next.CellArea) return;
            __state = new Upgrade { Old = old, New = next, Id = old.ID, Area = old.CellArea };
        }
        catch (Exception error) { Warn(error); }
    }

    readonly struct Link
    {
        internal readonly ulong Old, New, Template;
        internal Link(ulong oldId, ulong newId, ulong template)
        {
            Old = oldId;
            New = newId;
            Template = template;
        }
    }

    static void After(Upgrade __state)
    {
        if (__state == null) return;
        try
        {
            var next = __state.New;
            ulong template = next.Template?.ID ?? 0;
            if ((!__state.Old.Disposed && __state.Old.InScene) || !Owned(next) || template == 0 ||
                next.ID == __state.Id || next.CellArea != __state.Area ||
                !ReferenceEquals(DXGame.Current.GetEntityByID(next.ID), next) ||
                !Local.Upgraded(next)) return;
            lock (published)
            {
                if (publishedIds.Contains(__state.Id) || publishedIds.Contains(next.ID)) return;
                if (published.Count == MaxLinks)
                {
                    if (!warned) Warn(new InvalidDataException("Too many native upgrade links"));
                    return;
                }
                publishedIds.Add(__state.Id);
                publishedIds.Add(next.ID);
                published.Add(new Link(__state.Id, next.ID, template));
            }
        }
        catch (Exception error) { Warn(error); }
    }

    // The native stream is ordered, one world per process. Checkpoints must
    // neither consume live swaps nor replay selections from a previous seat.
    internal static void WriteEmpty(BinaryWriter w) => w.Write((byte)0);

    internal void Write(BinaryWriter w, long tick)
    {
        lock (published)
        {
            // Keep empty and small frames at one byte. A single frame can
            // contain simultaneous upgrades from every seat in the room.
            if (published.Count < byte.MaxValue) w.Write((byte)published.Count);
            else
            {
                w.Write(byte.MaxValue);
                w.Write(checked((ushort)published.Count));
            }
            if (published.Count == 0) return;
            foreach (var link in published)
            {
                w.Write(link.Old);
                w.Write(link.New);
                w.Write(link.Template);
            }
            Log.Info($"NATIVE SELECTION upgrades={published.Count} tick={tick}");
            published.Clear();
            publishedIds.Clear();
        }
    }

    sealed class Pending
    {
        internal Link Link;
        internal long Tick;
        internal DXEntity Old;
        internal Rectangle Area;
        internal bool Retired, Selected;
    }

    readonly List<Pending> pending = new();
    readonly Dictionary<ulong, Pending> retiring = new();
    // Bounded by MaxLinks, these buffers hold IDs only. No past entities
    // are retained and only the validated prefix participates in a transfer.
    Link[] links = Array.Empty<Link>();
    readonly HashSet<ulong> ids = new();
    Dictionary<ulong, DXEntity> selection;

    bool SameSelection()
    {
        var now = Hud.SelectedEntities();
        if (selection.Count != now.Count) return false;
        foreach (var e in now)
            if (!selection.TryGetValue(e.ID, out var original) || !ReferenceEquals(e, original)) return false;
        return true;
    }

    static DXComponent Selector(DXEntity e)
    {
        foreach (var c in e.Components)
            if (Local.Selectable.IsInstanceOfType(c)) return c;
        return null;
    }

    // Called before any actors are replaced. A replacement must be a new
    // lifetime. Ignore a reference to a pre-existing building, even if it was
    // itself upgraded and stands on the exact same tile.
    internal void Read(BinaryReader r, long tick)
    {
        if (selection != null)
        {
            try { if (!SameSelection()) pending.Clear(); }
            catch (Exception error) { Warn(error); pending.Clear(); }
            selection = null;
        }
        foreach (var swap in pending)
            if (!swap.Retired) retiring.Add(swap.Link.Old, swap);
        int count = r.ReadByte();
        if (count == 0) return;
        if (count == byte.MaxValue)
        {
            count = r.ReadUInt16();
            if (count < byte.MaxValue || count > MaxLinks)
                throw new InvalidDataException("Invalid native upgrade count");
        }
        // Validate every pair before registering even one retirement.
        if (r.BaseStream.CanSeek && r.BaseStream.Length - r.BaseStream.Position < 3L * sizeof(ulong) * count)
            throw new EndOfStreamException("Incomplete native upgrade links");
        if (links.Length < count) links = new Link[Math.Min(MaxLinks, Math.Max(count, links.Length * 2))];
        ids.Clear();
        for (int i = 0; i < count; i++)
        {
            var link = new Link(r.ReadUInt64(), r.ReadUInt64(), r.ReadUInt64());
            if (link.Old == 0 || link.New == 0 || link.Template == 0 ||
                !ids.Add(link.Old) || !ids.Add(link.New))
                throw new InvalidDataException("Invalid native upgrade link");
            links[i] = link;
        }
        for (int i = 0; i < count; i++)
        {
            var link = links[i];
            try
            {
                var game = DXGame.Current;
                var old = game.GetEntityByID(link.Old);
                if (retiring.ContainsKey(link.Old) || game.GetEntityByID(link.New) != null ||
                    !Owned(old) || old.ID != link.Old) continue;
                var swap = new Pending { Link = link, Tick = tick, Old = old, Area = old.CellArea };
                pending.Add(swap);
                retiring.Add(link.Old, swap);
            }
            catch (Exception error) { Warn(error); }
        }
    }

    // Snapshot just before OnSceneRemoved clears the game's selection set.
    internal void Retire(DXEntity entity)
    {
        if (entity == null || !retiring.TryGetValue(entity.ID, out var swap) ||
            !ReferenceEquals(swap.Old, entity) || swap.Retired) return;
        swap.Retired = true;
        try
        {
            var c = Selector(entity);
            swap.Selected = c != null && Local.Selected(c);
        }
        catch (Exception error) { Warn(error); }
    }

    // A deferred removal can be visible one checksum before the birth.
    // Keep the link for at most that one boundary, only while the local
    // selection remains unchanged. Never clear or replace other selections.
    internal void Apply(DXGame game, long tick)
    {
        if (pending.Count == 0) return;
        if (retiring.Count != 0) retiring.Clear();
        int keep = 0, moved = 0;
        for (int i = 0; i < pending.Count; i++)
        {
            var swap = pending[i];
            try
            {
                if (tick < swap.Tick || tick - swap.Tick > 1 || (swap.Retired && !swap.Selected)) continue;
                var next = game.GetEntityByID(swap.Link.New);
                if (next == null)
                {
                    if (tick == swap.Tick) pending[keep++] = swap;
                    continue;
                }
                if (!swap.Selected || !Owned(next) || next.ID != swap.Link.New ||
                    next.Template?.ID != swap.Link.Template || next.CellArea != swap.Area ||
                    !Local.Upgraded(next)) continue;
                var c = Selector(next);
                if (c == null || Local.Selected(c)) continue;
                Local.Select(c);
                if (Local.Selected(c)) moved++;
            }
            catch (Exception error) { Warn(error); }
        }
        pending.RemoveRange(keep, pending.Count - keep);
        if (keep > 0)
        {
            try
            {
                var now = Hud.SelectedEntities();
                selection = new Dictionary<ulong, DXEntity>(now.Count);
                foreach (var e in now) selection.Add(e.ID, e);
            }
            catch (Exception error) { Warn(error); pending.Clear(); selection = null; }
        }
        if (moved > 0) Log.Info($"NATIVE SELECTION transferred={moved} tick={tick}");
    }
}
