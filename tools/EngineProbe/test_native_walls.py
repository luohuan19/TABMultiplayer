"""Desktop wall art must follow the authoritative actor set, even while paused."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeWallTests(TestCase):
    def test_wall_bindings(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text().splitlines()
            fields = {r.split('\t')[1] for r in rows if r.startswith('F\t')}
            for field in ('ZX.Entities.Wall::cwall_0', 'ZX.Components.CWall::bool_0',
                          'ZX.Components.CWall::list_0', 'ZX.Components.CWall+CWallPiece::point_0',
                          'ZX.Entities.Structure::bool_2', 'ZX.Entities.ZXEntity::bool_0'):
                self.assertIn(field, fields)
            self.assertIn('S\tZX.Components.CWall::method_3\t', rows)
            self.assertIn('S\tZX.Entities.Gate::method_48\t', rows)
            for name in ('method_2', 'vmethod_0'):
                self.assertIn(f'S\tZX.Components.CWall::{name}\tSystem.Boolean', rows)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_native_walls(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('NativeWalls.cs'), root / 'NativeWalls.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Reflection;
using DXVision;
using TABMP;
using TABMP.MP;
using TABMP.Sim;
using ZX.Components;
using ZX.Entities;

namespace DXVision
{
    class DXObject { public bool IsAnimating, Visible = true; public float Opacity = 1; }
    class DXEntity
    {
        public ulong ID;
        public bool Disposed, InScene = true;
        public DXObject SceneObject = new();
    }
    class DXComponent { public DXEntity Entity; }
}
namespace TABMP.Game
{
    static class G
    {
        public static Type T(string spec) => Type.GetType(spec, true);
        public static FieldInfo F(string spec) => T(spec.Split(':')[0]).GetField(spec.Split(':')[2]);
        public static MethodInfo M(string spec, params object[] args) =>
            T(spec.Split(':')[0]).GetMethod(spec.Split(':')[2]);
    }
}
namespace TABMP.Sim
{
    static class Driver { public static bool InTick; }
    static class SimContext
    {
        public static bool InSim;
        public static int Depth;
        public static void EnterVisual() => Depth++;
        public static void ExitVisual() => Depth--;
    }
}
namespace TABMP
{
    static class Log { public static int Errors; public static void Warn(string s) => Errors++; }
    static class ReplayClock { public static bool NativeSeat = true, TestSeat; }
}
namespace TABMP.MP
{
    static class EntityChecks
    {
        public static Func<T, bool> TypeTest<T>(Type target) where T : class => target.IsInstanceOfType;
    }
    internal sealed partial class NativeWorld
    {
        partial void WallChanged(DXEntity entity, bool retired);
        partial void DrawWalls();
        internal void Update(DXEntity e) => WallChanged(e, false);
        internal void Remove(Wall e)
        {
            WallChanged(e, true);
            e.cwall_0?.Scene(false);
            e.InScene = false;
        }
        internal void Draw()
        {
            DrawWalls();
            if (SimContext.Depth != 0) throw new Exception("Leaked visual scope");
        }
    }
}
namespace ZX.Entities
{
    class ZXEntity : DXEntity { public bool bool_0 = true; }
    class Structure : ZXEntity { public bool bool_2; }
    class Wall : Structure
    {
        public CWall cwall_0;
        public int Calls => cwall_0.Calls;
        public Wall(ulong id, params Point[] posts)
        {
            ID = id;
            if (posts.Length != 0) Attach(posts);
        }
        public void Attach(params Point[] posts)
        {
            cwall_0 = new CWall { Entity = this };
            foreach (var p in posts) cwall_0.list_0.Add(new CWall.CWallPiece { point_0 = p });
            cwall_0.Scene(true);
        }
    }
    class Gate : Wall
    {
        public Gate(ulong id, params Point[] posts) : base(id, posts) {}
        public int Copies;
        public float SecondPost, Door;
        public void method_48()
        {
            if (SimContext.Depth != 1 || SimContext.InSim || Driver.InTick || !InScene ||
                Disposed || SceneObject.IsAnimating) throw new Exception("Invalid gate image call");
            Copies++;
            SecondPost = Door = SceneObject.Opacity;
        }
    }
}
namespace ZX.Components
{
    class CWall : DXComponent
    {
        public class CWallPiece { public Point point_0; }
        public List<CWallPiece> list_0 = new();
        public static bool[,] bool_0 = new bool[64,64];
        public int Calls, Tints, Restored, Neighbours;
        public bool Fail;
        public void Scene(bool active)
        {
            foreach (var item in list_0) bool_0[item.point_0.X, item.point_0.Y] = active;
        }
        void Check()
        {
            if (SimContext.Depth != 1 || SimContext.InSim || Driver.InTick || !Entity.InScene ||
                Entity.Disposed || !ReferenceEquals(this, ((Wall)Entity).cwall_0))
                throw new Exception("Invalid artwork call");
        }
        public void method_2(bool active) { Check(); Restored++; Scene(active); }
        public void method_3()
        {
            Check();
            if (Fail) throw new Exception("Missing optional artwork");
            if (Entity is Gate gate && gate.SecondPost != gate.SceneObject.Opacity)
                throw new Exception("Gate post not ready for link creation");
            Calls++;
            Neighbours = 0;
            foreach (var item in list_0)
            {
                var p = item.point_0;
                for (int x = p.X-1; x <= p.X+1; x++)
                    for (int y = p.Y-1; y <= p.Y+1; y++)
                        if ((x != p.X || y != p.Y) && bool_0[x,y]) Neighbours++;
            }
        }
        public void vmethod_0(bool on) { Check(); Tints++; }
    }
}

class Program
{
    static void Require(bool ok, string message) { if (!ok) throw new Exception(message); }
    static void GateTransitions(NativeWorld world)
    {
        var gate = new Gate(14, new Point(19,20), new Point(21,20)) { bool_0 = false, bool_2 = true };
        gate.SceneObject.Visible = false;
        gate.SceneObject.Opacity = 0.5f;
        world.Update(gate); world.Draw();
        Require(gate.Copies == 1 && gate.SecondPost == 0.5f && gate.Door == 0.5f, "unfinished gate");

        gate.bool_2 = false;
        gate.SceneObject.Opacity = 1;
        gate.SceneObject.IsAnimating = true;
        world.Update(gate); world.Draw();
        Require(gate.Copies == 1, "premature gate update during placement");
        gate.SceneObject.IsAnimating = false;
        world.Draw();
        Require(!gate.SceneObject.Visible && gate.Copies == 2 && gate.SecondPost == 1 && gate.Door == 1,
            "offscreen completion without new packet");
        gate.bool_0 = true;
        world.Update(gate); world.Update(gate); world.Draw();
        Require(gate.Copies == 3, "enabled transition");

        // The camera pass fades the door independently. Redrawing links
        // beside an open gate must not make its door opaque again.
        gate.SceneObject.Visible = true;
        gate.Door = 0;
        var left = new Wall(15, new Point(18,20));
        var right = new Wall(16, new Point(22,20));
        world.Update(left); world.Update(right); world.Update(gate); world.Draw();
        Require(gate.Copies == 3 && gate.Door == 0 && gate.cwall_0.Neighbours == 2 &&
            !CWall.bool_0[20,20], "neighbour addition reset open door");
        world.Remove(left); world.Draw();
        Require(gate.Copies == 3 && gate.Door == 0 && gate.cwall_0.Neighbours == 1,
            "neighbour removal reset open door");

        gate.SceneObject.IsAnimating = true;
        gate.bool_0 = false;
        world.Update(gate); world.Draw();
        world.Remove(gate); gate.Disposed = true;
        var sameId = new Wall(14, new Point(19,20));
        world.Update(sameId); world.Draw();
        Require(gate.Copies == 3 && right.cwall_0.Neighbours == 0 && !CWall.bool_0[21,20] &&
            sameId.Calls == 1, "destroyed gate retained stale post or pending image");
    }
    static void Main()
    {
        var world = new NativeWorld();
        var a = new Wall(1, new Point(5,5));
        var b = new Wall(2, new Point(6,6));
        var far = new Wall(3, new Point(50,50));
        world.Update(a); world.Update(b); world.Update(far);
        Driver.InTick = true; world.Draw(); Driver.InTick = false;
        Require(a.Calls == 0, "updated during simulation");
        world.Draw();
        Require(a.Calls == 1 && b.Calls == 1 && far.Calls == 1 && a.cwall_0.Neighbours == 1, "seed");
        var c = new Wall(4, new Point(5,6)) { bool_0 = false, bool_2 = true };
        world.Update(c); world.Update(c); world.Draw();
        Require(a.Calls == 2 && b.Calls == 2 && c.Calls == 1 && a.cwall_0.Neighbours == 2, "corner");
        for (int i = 0; i < 500; i++) { world.Update(c); world.Update(new ZXEntity()); world.Draw(); }
        Require(c.Calls == 1 && a.Calls == 2 && far.Calls == 1, "idle scan");
        c.bool_0 = true; c.bool_2 = false; world.Update(c); world.Draw();
        Require(c.Calls == 2 && c.cwall_0.Tints == 2 && a.Calls == 3, "construction finished");
        world.Remove(c); world.Draw();
        Require(a.Calls == 4 && b.Calls == 4 && c.Calls == 2 && a.cwall_0.Neighbours == 1, "demolition");

        var gate = new Gate(5, new Point(10,10), new Point(10,12));
        var top = new Wall(6, new Point(10,9));
        var bottom = new Wall(7, new Point(10,13));
        world.Update(top); world.Update(bottom); world.Draw();
        world.Update(gate); world.Draw();
        Require(gate.Copies == 1 && gate.Calls == 1 && gate.cwall_0.Neighbours == 2 && top.Calls == 2 &&
            bottom.Calls == 2 && !CWall.bool_0[10,11], "both gate posts");
        world.Remove(gate); world.Draw();
        Require(top.Calls == 3 && bottom.Calls == 3 && bottom.cwall_0.Neighbours == 0, "gate removal");
        GateTransitions(world);

        var upgrade = new Wall(8, new Point(6,6));
        world.Update(upgrade); world.Remove(b); world.Draw();
        Require(upgrade.cwall_0.Restored == 1 && a.cwall_0.Neighbours == 1 && upgrade.Calls == 1,
            "replacement before removal");
        var late = new Wall(9);
        world.Update(late); world.Draw();
        late.Attach(new Point(6,7)); late.SceneObject.IsAnimating = true; world.Draw();
        Require(late.Calls == 0 && upgrade.Calls == 2, "late attachment");
        late.SceneObject.IsAnimating = false; world.Draw();
        Require(late.Calls == 1 && late.cwall_0.Neighbours == 1, "animation ended without packet");
        var pending = new Wall(10, new Point(7,7)) { SceneObject = null };
        world.Update(pending); world.Draw(); world.Remove(pending); pending.SceneObject = new(); world.Draw();
        Require(pending.Calls == 0 && late.cwall_0.Neighbours == 1, "retired while deferred");
        var temp = new Wall(10, new Point(7,7)); world.Update(temp); world.Remove(temp); world.Draw();
        Require(temp.Calls == 0, "removed before first draw");
        var replacement = new Wall(13, new Point(6,6));
        world.Update(replacement); world.Draw(); world.Remove(upgrade); world.Draw();
        Require(replacement.cwall_0.Restored == 1 && late.cwall_0.Neighbours == 1, "retire old after draw");

        var edge = new Wall(11, new Point(0,10)); world.Update(edge); world.Draw();
        Require(edge.Calls == 0 && far.Calls == 1 && Log.Errors == 0, "map edge or unexpected exception");
        var bad = new Wall(12, new Point(5,4)); bad.cwall_0.Fail = true;
        int before = a.Calls;
        world.Update(bad); world.Draw(); world.Draw();
        Require(a.Calls == before+1 && Log.Errors == 1, "isolated art failure");
        var server = new NativeWorld();
        ReplayClock.NativeSeat = false; server.Update(far); server.Draw();
        ReplayClock.NativeSeat = true; ReplayClock.TestSeat = true; server.Update(far); server.Draw();
        ReplayClock.TestSeat = false; server.Draw();
        Require(far.Calls == 1, "no work outside the desktop");
    }
}
'''
