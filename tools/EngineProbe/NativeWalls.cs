using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

internal sealed partial class NativeWorld
{
    // CWall normally refreshes its art from EventOnUpdate every 15 ticks.
    // A desktop replica has no entity updates. Let the original renderer
    // choose clips, pillars and diagonals, but only revisit changed cells.
    static class WallArt
    {
        internal static readonly Func<DXEntity, bool> IsWall = EntityChecks.TypeTest<DXEntity>(G.T("ZX.Entities.Wall"));
        internal static readonly FieldInfo Component = G.F("ZX.Entities.Wall::cwall_0"),
            Pieces = G.F("ZX.Components.CWall::list_0"),
            Cell = G.F("ZX.Components.CWall+CWallPiece::point_0"),
            Occupied = G.F("ZX.Components.CWall::bool_0"),
            Enabled = G.F("ZX.Entities.ZXEntity::bool_0"),
            Building = G.F("ZX.Entities.Structure::bool_2");
        internal static readonly MethodInfo Mark = G.M("ZX.Components.CWall::method_2", typeof(bool)),
            Refresh = G.M("ZX.Components.CWall::method_3"),
            GateImage = G.M("ZX.Entities.Gate::method_48"),
            Tint = G.M("ZX.Components.CWall::vmethod_0", typeof(bool));
        internal static readonly object[] On = { true };
    }

    sealed class WallView
    {
        internal DXEntity Entity;
        internal ulong Id;
        internal DXComponent Component;
        internal Point[] Cells;
        internal bool Enabled, Building, CopyGateImage;
        internal bool Live => !Entity.Disposed && Entity.ID == Id && Entity.InScene;
    }

    readonly Dictionary<ulong, WallView> walls = new();
    readonly Dictionary<(int, int), WallView> posts = new();
    readonly HashSet<WallView> unboundWalls = new(), dirtyWalls = new();
    readonly List<WallView> retryWalls = new();
    bool wallsUnavailable;
    int wallErrors;

    void ReportWall(Exception error)
    {
        if (++wallErrors <= 3)
            Log.Warn("NATIVE WALL skipped: " + (error.InnerException ?? error).GetType().Name);
    }

    void TouchPosts(Point[] cells)
    {
        // Even a diagonal link can change if either of the two adjacent
        // orthogonal cells becomes occupied or is vacated.
        foreach (var p in cells)
            for (int x = p.X - 1; x <= p.X + 1; x++)
                for (int y = p.Y - 1; y <= p.Y + 1; y++)
                    if (posts.TryGetValue((x, y), out var neighbour)) dirtyWalls.Add(neighbour);
    }

    void ForgetWall(WallView old)
    {
        walls.Remove(old.Id);
        unboundWalls.Remove(old);
        dirtyWalls.Remove(old);
        if (old.Cells == null) return;
        foreach (var p in old.Cells)
        {
            if (!posts.TryGetValue((p.X, p.Y), out var post)) continue;
            if (post == old) posts.Remove((p.X, p.Y));
            // The replacement may already have rendered before the old
            // component leaves and clears the shared occupancy bit.
            else unboundWalls.Add(post);
        }
        TouchPosts(old.Cells);
    }

    partial void WallChanged(DXEntity entity, bool retired)
    {
        if (wallsUnavailable || !ReplayClock.NativeSeat || ReplayClock.TestSeat) return;
        try
        {
            if (!WallArt.IsWall(entity)) return;
            walls.TryGetValue(entity.ID, out var view);
            if (view != null && (retired || !ReferenceEquals(view.Entity, entity)))
            {
                ForgetWall(view);
                view = null;
            }
            if (retired) return;
            bool enabled = (bool)WallArt.Enabled.GetValue(entity), building = (bool)WallArt.Building.GetValue(entity);
            if (view == null)
            {
                walls.Add(entity.ID, view = new WallView { Entity = entity, Id = entity.ID });
                unboundWalls.Add(view);
            }
            else if (view.Enabled == enabled && view.Building == building) return;
            view.Enabled = enabled;
            view.Building = building;
            // The replica writes the confirmed flags directly. Mirror only
            // the gate's image copy on this transition, never on a nearby
            // wall edit that would reset the opacity of an open gate.
            view.CopyGateImage = WallArt.GateImage.DeclaringType.IsInstanceOfType(entity);
            if (view.Cells != null) TouchPosts(view.Cells);
        }
        catch (Exception error)
        {
            wallsUnavailable = true;
            ReportWall(error);
        }
    }

    bool BindWall(WallView view, bool[,] occupied)
    {
        if (view.Entity.Disposed || view.Entity.ID != view.Id) return true;
        if (!view.Entity.InScene) return false;
        var component = (DXComponent)WallArt.Component.GetValue(view.Entity);
        if (component == null || !ReferenceEquals(component.Entity, view.Entity)) return false;
        var pieces = (IList)WallArt.Pieces.GetValue(component);
        if (pieces == null || pieces.Count == 0) return false;
        // Read the actual posts from OnSceneAdded. A rotated gate has two
        // distinct posts and the open passage between them is never a post.
        var cells = new Point[pieces.Count];
        bool missing = false;
        for (int i = 0; i < cells.Length; i++)
        {
            var p = cells[i] = (Point)WallArt.Cell.GetValue(pieces[i]);
            // The game's artwork routine reads all eight cells unchecked.
            if (p.X <= 0 || p.Y <= 0 || p.X >= occupied.GetLength(0) - 1 || p.Y >= occupied.GetLength(1) - 1)
                return true;
            missing |= !occupied[p.X, p.Y];
        }
        // During an upgrade an old ID can leave after its replacement has
        // been added. Restore only CWall's private artwork mask, never the
        // world grid, structure setters or physics.
        if (missing) WallArt.Mark.Invoke(component, WallArt.On);
        view.Component = component;
        view.Cells = cells;
        foreach (var p in cells) posts[(p.X, p.Y)] = view;
        TouchPosts(cells);
        return true;
    }

    partial void DrawWalls()
    {
        if ((unboundWalls.Count == 0 && dirtyWalls.Count == 0) || wallsUnavailable ||
            !ReplayClock.NativeSeat || ReplayClock.TestSeat || SimContext.InSim || Driver.InTick) return;
        SimContext.EnterVisual();
        try
        {
            // Finish registration for the entire batch before refreshing
            // either side. Loading a save and applying several packets before
            // painting both reach here with the final set of live owners.
            if (unboundWalls.Count != 0)
            {
                var occupied = (bool[,])WallArt.Occupied.GetValue(null);
                if (occupied == null) return;
                foreach (var view in unboundWalls)
                {
                    try { if (!BindWall(view, occupied)) retryWalls.Add(view); }
                    catch (Exception error) { ReportWall(error); }
                }
                unboundWalls.Clear();
                unboundWalls.UnionWith(retryWalls);
                retryWalls.Clear();
            }
            foreach (var view in dirtyWalls)
            {
                try
                {
                    if (!view.Live || !ReferenceEquals(view.Component.Entity, view.Entity)) continue;
                    var art = view.Entity.SceneObject;
                    if (art == null || art.IsAnimating)
                    {
                        // The stock refresh returns early during placement.
                        // Retry without requiring a new server packet.
                        retryWalls.Add(view);
                        continue;
                    }
                    if (view.CopyGateImage)
                    {
                        WallArt.GateImage.Invoke(view.Entity, null);
                        view.CopyGateImage = false;
                    }
                    WallArt.Refresh.Invoke(view.Component, null);
                    WallArt.Tint.Invoke(view.Component, WallArt.On);
                }
                catch (Exception error) { ReportWall(error); }
            }
            dirtyWalls.Clear();
            dirtyWalls.UnionWith(retryWalls);
            retryWalls.Clear();
        }
        catch (Exception error)
        {
            wallsUnavailable = true;
            ReportWall(error);
        }
        finally { SimContext.ExitVisual(); }
    }
}
