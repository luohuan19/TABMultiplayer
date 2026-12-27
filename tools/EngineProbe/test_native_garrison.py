"""Exercise the native garrison wire against separate authority and display objects."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class NativeGarrisonTests(TestCase):
    @skipUnless(shutil.which("dotnet"), "Requires a .NET SDK")
    def test_native_slots_and_departures(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / "NativeGarrison.cs", root / "NativeGarrison.cs")
            (root / "Program.cs").write_text(HARNESS, encoding="utf-8")
            (root / "Tests.csproj").write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit>'
                '</PropertyGroup></Project>')
            (root / "NuGet.Config").write_text(
                '<configuration><packageSources><clear/></packageSources></configuration>')
            subprocess.run(["dotnet", "run", "--configuration", "Release"], cwd=root, check=True, timeout=120)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;
using ZX.Components;
using ZX.Entities;

namespace HarmonyLib
{
    class HarmonyMethod { public HarmonyMethod(Type t, string prefix) {} }
    class Harmony
    {
        public readonly List<string> Hooks = new();
        public void Patch(MethodInfo method, HarmonyMethod prefix) => Hooks.Add(method.Name);
    }
}

namespace DXVision
{
    class DXComponent {}
    struct DXEntityRef
    {
        DXEntity entity;
        public ulong IDEntity { get; private set; }
        public DXEntity Entity { get => throw new Exception("cached reference read");
            set { entity = value; IDEntity = value.ID; } }
        public DXEntity Target => entity;
    }
    class DXEntity
    {
        public ulong ID;
        public bool InScene = true, Disposed;
        public float H, LastH;
        public int Z_Offset;
        public List<DXComponent> Components = new() { new CSelectable() };
        public CSelectable Sel => (CSelectable)Components[0];
        public bool Inside => Components.Any(c => c is CInsideBuilding);
        public void AddComponent(DXComponent c)
        {
            if (Inside || !(c is CInsideBuilding)) throw new Exception("unexpected attachment");
            Components.Add(c);
        }
        public void RemoveComponent(DXComponent c)
        {
            if (c is not CInsideBuilding || !Components.Remove(c)) throw new Exception("unexpected detach");
        }
    }
    class DXGame
    {
        public static DXGame Current;
        public Dictionary<ulong, DXEntity> Actors = new();
        public int Lookups;
        public DXEntity GetEntityByID(ulong id) { Lookups++; return Actors.GetValueOrDefault(id); }
    }
}

namespace ZX.Components
{
    class CInsideBuilding : DXComponent {}
    class CSelectable : DXComponent
    {
        bool selected;
        public bool Selected { get => selected; set { if (Enabled) selected = value; } }
        public bool Enabled { get; set; } = true;
    }
    class CUnitsHolder : DXComponent
    {
        public DXEntityRef[] Slots { get; } = new DXEntityRef[4];
        public int NTotalSlots => 3;
        void method_8(bool all) => throw new Exception("local extraction");
        void method_9() => throw new Exception("local boarding");
    }
}
namespace ZX.Entities { class Unit : DXEntity {} }
class Class54
{
    public static int Refreshes;
    static Class54 hud = new();
    public static Class54 smethod_1() => hud;
    public void method_51() => Refreshes++;
}
namespace TABMP.Game
{
    static class G
    {
        public static Type T(string type) => Type.GetType(type, true);
        public static MethodInfo M(string spec)
        {
            var fields = spec.Split("::");
            return T(fields[0]).GetMethod(fields[1], (BindingFlags)60) ?? throw new MissingMethodException(spec);
        }
    }
    static class Hud
    {
        public static List<DXEntity> SelectedEntities() =>
            DXGame.Current.Actors.Values.Where(e => e.Sel.Selected).ToList();
    }
}
namespace TABMP { static class ReplayClock { public static bool NativeSeat; } }
namespace TABMP.Sim { static class Session { public static bool LockstepRunning; } }

class Program
{
    static void Check(bool test, string label)
    {
        if (!test) throw new Exception(label);
    }
    class Scene
    {
        public readonly NativeGarrison roster = new();
        public readonly DXGame game = new();
        public readonly DXEntity tower = new() { ID = 10 };
        public readonly CUnitsHolder holder = new();
        public readonly Unit a = new() { ID = 20 }, b = new() { ID = 30 };
        public readonly DXEntity tree = new() { ID = 40 };
        public Scene(bool occupied = false)
        {
            tower.Components.Add(holder);
            foreach (var e in new DXEntity[] { tower, a, b, tree }) game.Actors.Add(e.ID, e);
            Check(NativeGarrison.Track(tower) == holder && NativeGarrison.Track(a) == null, "bind holders only");
            if (occupied) Board(a, 2);
            Observe();
            roster.Commit();
        }
        public void Board(Unit e, int index)
        {
            holder.Slots[index] = new DXEntityRef { Entity = e };
            if (!e.Inside) e.AddComponent(new CInsideBuilding());
            e.H = 6.25f;
            e.Z_Offset = index == 0 ? -1 : 18;
            e.Sel.Enabled = false;
        }
        public void Exit(Unit e, int index)
        {
            holder.Slots[index] = default;
            e.RemoveComponent(e.Components.Single(c => c is CInsideBuilding));
            e.LastH = e.H = 0;
            e.Z_Offset = 0;
        }
        public void Drop(DXEntity e)
        {
            e.InScene = false;
            e.Disposed = true;
            game.Actors.Remove(e.ID);
        }
        public void Observe()
        {
            DXGame.Current = game;
            if (tower.InScene) roster.Observe(tower, holder);
        }
        public byte[] Send(bool full = false)
        {
            using var s = new MemoryStream();
            using var w = new BinaryWriter(s);
            if (full) roster.WriteCheckpoint(w);
            else { Observe(); roster.Write(w); }
            return s.ToArray();
        }
        public void Read(byte[] packet, bool returning = false, bool births = false)
        {
            DXGame.Current = game;
            using var s = new MemoryStream(packet);
            using var r = new BinaryReader(s);
            roster.Read(r, returning, births);
            Check(s.Position == s.Length, "wire length");
        }
    }

    static void TestEmpty()
    {
        var s = new Scene();
        var client = new Scene();
        client.Read(s.Send());
        using var stream = new MemoryStream(64);
        using var w = new BinaryWriter(stream);
        long size = 0;
        for (int i = 0; i < 1200; ++i)
        {
            stream.Position = 0;
            s.Observe();
            s.roster.Write(w);
            if (i == 200) size = GC.GetAllocatedBytesForCurrentThread();
        }
        Check(GC.GetAllocatedBytesForCurrentThread() == size && s.game.Lookups == 0 && stream.Length == 2,
              "idle observation should not allocate or resolve dormant towers");
        client.Read(stream.ToArray(), births: true);
        Check(client.game.Lookups == 0 && Class54.Refreshes == 0, "idle HUD");
    }

    static void TestCommandTarget()
    {
        // GOG's CUnitsHolder.method_1 accepts zero-based NSlot values.
        // Do not apply the bonus menu's one-based numbering to a tower.
        var s = new Scene();
        s.Board(s.a, 0);
        s.Board(s.b, 2);
        Check(NativeGarrison.Occupant(s.tower, 0) == s.a.ID &&
              NativeGarrison.Occupant(s.tower, 1) == 0 &&
              NativeGarrison.Occupant(s.tower, 2) == s.b.ID, "menu slots include gaps");
        s.Exit(s.a, 0);
        s.Exit(s.b, 2);
        s.Board(s.b, 0);
        Check(NativeGarrison.Occupant(s.tower, 0) == s.b.ID &&
              NativeGarrison.Occupant(s.tower, 2) == 0, "fresh occupant on same slot");
        s.holder.Slots[3] = new DXEntityRef { Entity = s.a };
        Check(NativeGarrison.Occupant(s.tower, 3) == 0 &&
              NativeGarrison.Occupant(s.tower, -1) == 0 &&
              NativeGarrison.Occupant(s.tree, 0) == 0, "ignore unused storage and invalid targets");
    }

    static void TestLive()
    {
        var s = new Scene();
        var first = new Scene();
        var group = new Scene();
        var other = new Scene();
        first.a.Sel.Selected = true;
        group.a.Sel.Selected = group.b.Sel.Selected = true;
        other.b.Sel.Selected = true;
        s.Board(s.a, 2);
        var packet = s.Send();
        first.Read(packet);
        group.Read(packet);
        other.Read(packet);
        Check(first.tower.Sel.Selected && !group.tower.Sel.Selected && group.b.Sel.Selected &&
              !other.tower.Sel.Selected && other.b.Sel.Selected, "local single selection only");
        Check(first.holder.Slots[2].Target == first.a && !first.a.Sel.Enabled && !first.a.Sel.Selected &&
              first.a.Inside && first.a.H == 6.25f && first.a.LastH == 6.25f && first.a.Z_Offset == 18, "native posture");
        Check(s.a.Inside && s.holder.Slots[2].Target == s.a && !s.tower.Sel.Selected, "source unchanged");
        int refreshes = Class54.Refreshes;
        var stable = s.Send();
        first.Read(stable);
        Check(stable.Length == 2 && refreshes == Class54.Refreshes, "stable no redraw");
        int lookups = first.game.Lookups;
        first.Read(stable, births: true);
        Check(lookups == first.game.Lookups && refreshes == Class54.Refreshes, "unrelated wave deaths");
        var resumed = new Scene();
        resumed.a.Sel.Selected = true;
        resumed.Read(s.Send(true), true);
        Check(resumed.holder.Slots[2].Target == resumed.a && !resumed.tower.Sel.Selected, "checkpoint no click");
        resumed.Read(s.Send());
        first.Drop(first.a);
        var replaced = new Unit { ID = 20 };
        first.game.Actors.Add(20, replaced);
        first.Read(stable, births: true);
        Check(first.holder.Slots[2].Target == replaced && replaced.Inside, "same id new lifetime");
        s.Board(s.a, 0);
        s.Board(s.b, 2);
        first.Read(s.Send());
        Check(first.holder.Slots[0].Target == replaced && first.holder.Slots[2].Target == first.b &&
              replaced.Z_Offset == -1 && first.b.Inside, "slot swap");
        s.Exit(s.a, 0);
        first.Read(s.Send());
        Check(!replaced.Inside && replaced.H == 0 && replaced.LastH == 0 && replaced.Z_Offset == 0 &&
              !replaced.Sel.Enabled && first.holder.Slots[0].IDEntity == 0, "deferred enable");
        var deferred = new Scene(true);
        deferred.Read(s.Send(true), true);
        Check(!deferred.a.Sel.Enabled && !deferred.a.Inside && deferred.b.Inside, "resume during extraction");
        s.a.Sel.Enabled = true;
        var exit = s.Send();
        first.Read(exit);
        deferred.Read(exit);
        Check(deferred.a.Sel.Enabled && replaced.Sel.Enabled, "free after callback");
        NativeGarrison.Retire(first.holder);
        first.Drop(first.tower);
        s.Exit(s.b, 2);
        s.b.Sel.Enabled = true;
        s.Drop(s.tower);
        first.Read(s.Send(), births: true);
        Check(first.holder.Slots.All(x => x.IDEntity == 0) && !first.b.Inside && first.b.Sel.Enabled, "destroyed tower");
    }

    static void TestSeedAndDeath()
    {
        var loaded = new Scene(true);
        var seat = new Scene(true);
        loaded.Exit(loaded.a, 2);
        loaded.a.Sel.Enabled = true;
        seat.Read(loaded.Send());
        Check(seat.a.Sel.Enabled && !seat.a.Inside && seat.holder.Slots[2].IDEntity == 0, "left before tick zero");
        var returning = new Scene(true);
        returning.Read(loaded.Send(true), true);
        Check(returning.a.Sel.Enabled && !returning.a.Inside, "return after extraction");
        loaded.Board(loaded.a, 1);
        seat.Read(loaded.Send());
        loaded.Drop(loaded.a);
        seat.Drop(seat.a);
        seat.Read(loaded.Send(), births: true);
        Check(seat.holder.Slots[1].IDEntity == 0 && seat.a.Inside, "stale slot after death, no resurrection");
    }

    static void TestMalformed()
    {
        var s = new Scene();
        s.Board(s.a, 1);
        s.Board(s.b, 2);
        var valid = s.Send();
        void Reject(byte[] packet)
        {
            var c = new Scene(true);
            try { c.Read(packet); throw new Exception("invalid garrison accepted"); }
            catch (InvalidDataException) {}
            catch (EndOfStreamException) {}
            Check(c.holder.Slots[2].Target == c.a && c.holder.Slots[1].IDEntity == 0 && !c.b.Inside,
                  "reject before modifying slots");
        }
        void Invalid(int offset, params byte[] bytes)
        {
            var bad = (byte[])valid.Clone();
            bytes.CopyTo(bad, offset);
            Reject(bad);
        }
        Reject(new byte[] { 255, 255 });
        Reject(valid[..^1]);
        const int row2 = 2 + 26;
        Invalid(row2, 40);       // missing holder
        Invalid(row2 + 8, 20);   // repeated member
        Invalid(row2 + 8, 40);   // not a unit
        Invalid(row2 + 8, 99);   // stale id
        Invalid(row2 + 16, 1);   // occupied slot
        Invalid(row2 + 16, 3);   // beyond configured capacity
        Invalid(row2 + 17, 8);   // reserved flags
        Invalid(row2 + 18, BitConverter.GetBytes(float.NaN));
        Invalid(row2 + 22, BitConverter.GetBytes(int.MaxValue));
    }

    static void Main()
    {
        var hooks = new HarmonyLib.Harmony();
        NativeGarrison.Install(hooks);
        Check(hooks.Hooks.SequenceEqual(new[] {"method_8", "method_9"}), "display-only callbacks");
        var allow = typeof(NativeGarrison).GetMethod("Allow", BindingFlags.NonPublic | BindingFlags.Static);
        bool Allowed() => (bool)allow.Invoke(null, null);
        ReplayClock.NativeSeat = true;
        Check(Allowed(), "save load");
        Session.LockstepRunning = true;
        Check(!Allowed(), "frozen callbacks");
        ReplayClock.NativeSeat = false;
        Check(Allowed(), "authority callbacks");
        TestEmpty();
        TestCommandTarget();
        TestLive();
        TestSeedAndDeath();
        TestMalformed();
        Console.WriteLine("Native garrison slots, selection, lifetime, checkpoint and wire tests passed");
    }
}
'''
