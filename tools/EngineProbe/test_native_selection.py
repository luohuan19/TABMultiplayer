"""Verify per-seat selection across the deferred upgrade lifecycle."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class NativeSelectionTests(TestCase):
    def test_game_mappings(self):
        swap = 'ZX.Commands.Upgrade+<>c__DisplayClass16_0::'
        for suffix in ('', '.steam'):
            path = HERE.parents[1] / f'mod/TABMP.LS2/TABMP.namemap{suffix}.tsv'
            members = {tuple(line.split('\t')[:2]) for line in path.read_text().splitlines()}
            self.assertIn(('M', swap + 'method_0'), members)
            self.assertIn(('F', swap + 'zxentity_0'), members)
            self.assertIn(('F', swap + 'zxentity_1'), members)
            for method in ('ZX.Entities.ZXEntity::get_Team', 'ZX.Entities.Structure::get_CreatedByUpgrading',
                           'ZX.Components.CSelectable::get_Selected', 'ZX.Components.CSelectable::set_Selected'):
                self.assertIn(('M', method), members)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_upgrade_transfer(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / 'NativeSelection.cs', root / 'NativeSelection.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.MP;
using ZX.Entities;
using ZX.Components;

namespace TABMP.MP {
    static class AuthorityWire { internal const int MaxPlayers = 6, NativeSelectionLimit = 4096; }
}
namespace DXVision {
    class DXComponent {}
    class Template { public ulong ID = 123; }
    class DXEntity {
        public ulong ID;
        public Rectangle CellArea = new(14,10,2,2);
        public bool InScene, Disposed;
        public Template Template = new();
        public List<DXComponent> Components = new();
    }
    class DXGame {
        public static DXGame Current = new();
        public Dictionary<ulong,DXEntity> Entities = new();
        public DXEntity GetEntityByID(ulong id) => Entities.GetValueOrDefault(id);
    }
}
namespace ZX.Components {
    class CSelectable : DXComponent {
        public int Writes;
        public bool selected;
        public bool Selected { get => selected; set { selected = value; Writes++; } }
    }
}
namespace ZX.Entities {
    enum Team { Player, Other }
    class ZXEntity : DXEntity { public Team Team { get; set; } }
    class Structure : ZXEntity {
        public bool CreatedByUpgrading { get; set; }
        public CSelectable Selector = new();
        public Structure() { Components.Add(Selector); }
    }
}
class Swap {
    public ZXEntity zxentity_0, zxentity_1;
    public void method_0() {}
}
namespace TABMP.Game {
    static class Log {
        internal static int Warnings;
        internal static void Warn(string message) { Warnings++; }
        internal static void Info(string message) {}
    }
    static class G {
        internal static Type T(string name) => name.StartsWith("ZX.Commands.Upgrade+") ?
            typeof(Swap) : typeof(G).Assembly.GetType(name, true);
        internal static MethodInfo M(string raw) => T(raw.Split("::")[0]).GetMethod(raw.Split("::")[1]);
        internal static FieldInfo F(string raw) => T(raw.Split("::")[0]).GetField(raw.Split("::")[1]);
    }
    static class Hud {
        internal static List<DXEntity> SelectedEntities() => DXGame.Current.Entities.Values
            .Where(e => ((Structure)e).Selector.Selected).ToList();
    }
}
namespace HarmonyLib {
    class HarmonyMethod {
        internal MethodInfo Method;
        public HarmonyMethod(Type type, string name) {
            Method = type.GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static);
        }
    }
    class Harmony {
        public MethodInfo Before, After;
        public void Patch(MethodInfo method, HarmonyMethod prefix, HarmonyMethod postfix) {
            if (method.DeclaringType != typeof(Swap)) throw new Exception();
            Before = prefix.Method; After = postfix.Method;
        }
    }
}
class Tests {
    static Harmony hook = new();
    static NativeSelection server = new(), seat;
    static DXGame Game => DXGame.Current;
    static void Check(bool ok) { if (!ok) throw new Exception("Bad transfer"); }
    static Structure Add(ulong id, bool selected = false, bool upgraded = true) {
        var e = new Structure { ID = id, InScene = true, CreatedByUpgrading = upgraded };
        if (id >= 100) e.CellArea = new Rectangle((int)(id/100)%256, (int)(id/25600), 1, 1);
        e.Selector.selected = selected;
        Game.Entities.Add(id, e);
        return e;
    }
    static void Remove(Structure old) {
        Game.Entities.Remove(old.ID);
        old.InScene = false;
        old.Disposed = true;
        old.Selector.selected = false;
    }
    static void Authority(ulong id, bool upgrade = true) {
        var old = Add(id);
        var next = new Structure { CellArea = old.CellArea };
        var swap = new Swap { zxentity_0 = old, zxentity_1 = next };
        object[] args = { swap, null };
        hook.Before.Invoke(null, args);
        Check(old.InScene && !next.InScene && old.Selector.Writes == 0);
        Remove(old);
        next.ID = id + 10;
        next.CreatedByUpgrading = upgrade;
        next.InScene = true;
        Game.Entities.Add(next.ID, next);
        hook.After.Invoke(null, new[] { args[1] });
        Check(next.Selector.Writes == 0 && old.Selector.Writes == 0);
    }
    static byte[] Encode(bool checkpoint = false) {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        if (checkpoint) NativeSelection.WriteEmpty(w); else server.Write(w,42);
        return ms.ToArray();
    }
    static void Read(byte[] bytes, long tick = 42) {
        using var reader = new BinaryReader(new MemoryStream(bytes));
        seat.Read(reader,tick);
        Check(reader.BaseStream.Position == bytes.Length);
    }
    static Structure Start(byte[] bytes, bool selected = true, bool preexisting = false) {
        DXGame.Current = new();
        seat = new();
        var old = Add(1,selected,false);
        Add(3,true);
        if (preexisting) Add(11);
        Read(bytes);
        seat.Retire(old);
        Remove(old);
        return old;
    }
    static byte[] Batch(int count) {
        DXGame.Current = new();
        for (int i = 1; i <= count; ++i) Authority((ulong)i*100);
        Check(Encode(true).SequenceEqual(new byte[]{0}));
        byte[] wire = Encode();
        Check(wire.Length == 24*count + (count >= 255 ? 3 : 1));
        Check(count < 255 ? wire[0] == count : wire[0] == 255 && BitConverter.ToUInt16(wire, 1) == count);
        Check(Encode().SequenceEqual(new byte[]{0}));
        return wire;
    }
    static void Transfer(byte[] wire, int count, int every, bool delayed, int change = 0) {
        DXGame.Current = new(); seat = new();
        var other = Add(1,true);
        var originals = new Structure[count];
        for (int i = 0; i < count; ++i)
            originals[i] = Add(100UL*((ulong)i+1), i % every == 0, false);
        Read(wire);
        for (int i = count-1; i >= 0; --i) {
            // An unrelated deletion with a recycled ID must never consume a link.
            seat.Retire(new Structure { ID = originals[i].ID });
            seat.Retire(originals[i]); Remove(originals[i]);
        }
        if (delayed) {
            seat.Apply(Game,42);
            if (change == 1) other.Selector.selected = false;
            if (change == 2) { Remove(other); other = Add(1,true); }
            if (change == 3) { other.Selector.selected = false; Add(2,true); }
            Read(Encode(true),43);
        }
        var replacements = originals.Select(e => Add(e.ID+10)).ToArray();
        seat.Apply(Game,delayed ? 43 : 42);
        seat.Apply(Game,delayed ? 43 : 42);
        for (int i = 0; i < count; ++i) {
            var selector = replacements[i].Selector;
            bool expected = change == 0 && i % every == 0;
            Check(selector.Selected == expected && selector.Writes == (expected ? 1 : 0));
        }
        Check(other.Selector.Writes == 0);
    }
    static void LargeFrames() {
        foreach (int count in new[]{254,255,256,512,1024,4096,24576}) {
            var wire = Batch(count);
            Transfer(wire,count,1,false);
            if (count >= 255) Transfer(wire,count,6,true);
            if (count == 256)
                for (int change=1; change<=3; ++change) Transfer(wire,count,1,true,change);
        }
        // A delayed removal and its replacement may share a boundary
        // with a completely new group of upgrades. Keep the older batch
        // only when the same local selection survived the wait.
        var delayed = Batch(4096);
        DXGame.Current = new();
        Authority(2);
        var fresh = Encode();
        foreach (bool changed in new[]{false,true}) {
            DXGame.Current = new(); seat = new();
            var old = Enumerable.Range(1,4096).Select(i => Add((ulong)i*100,true,false)).ToArray();
            var separate = Add(2,true,false);
            Read(delayed); seat.Apply(Game,42);
            if (changed) old[203].Selector.selected = false;
            Read(fresh,43);
            foreach (var e in old) { seat.Retire(e); Remove(e); Add(e.ID+10); }
            seat.Retire(separate); Remove(separate);
            var nextGroup = Add(12);
            seat.Apply(Game,43);
            Check(nextGroup.Selector.Selected && TABMP.Game.Hud.SelectedEntities().Count == (changed ? 1 : 4097));
        }
        // Small counts cannot use the extended form. A room is capped at
        // six full selections. Reject before a malformed tail can be used.
        foreach (int n in new[]{0,1,254,24577,65535}) {
            try {
                Start(new byte[]{255,(byte)n,(byte)(n>>8)});
                throw new Exception("accepted noncanonical or excessive count");
            } catch (InvalidDataException) {}
        }
        foreach (byte[] shortHeader in new[]{new byte[]{255},new byte[]{255,0}}) {
            try { Start(shortHeader); throw new Exception("accepted short count"); }
            catch (EndOfStreamException) {}
        }
        var packet = Batch(256);
        foreach (int from in new[]{3,11}) {
            byte[] corrupted = packet.ToArray();
            Array.Copy(corrupted,from,corrupted,corrupted.Length-24,8);
            DXGame.Current = new(); seat = new();
            var old = Add(100,true,false);
            try { Read(corrupted); throw new Exception("accepted duplicate tail"); }
            catch (InvalidDataException) {}
            seat.Retire(old); Remove(old);
            var next = Add(110); seat.Apply(Game,42);
            Check(next.Selector.Writes == 0);
        }
    }
    static void RepeatedGroups() {
        const int count = 256;
        var wire = Batch(count);
        var small = Batch(1);
        using var ms = new MemoryStream(wire);
        using var reader = new BinaryReader(ms);
        DXGame.Current = new(); seat = new();
        var old = Enumerable.Range(1,count).Select(i => Add((ulong)i*100,true,false)).ToArray();
        var next = old.Select(e => Add(e.ID+10)).ToArray();
        long before = 0;
        for (int tick=0; tick<64; ++tick) {
            if (tick==32) before = GC.GetAllocatedBytesForCurrentThread();
            foreach (var e in next) { Game.Entities.Remove(e.ID); e.Selector.selected = false; }
            foreach (var e in old) Game.Entities[e.ID] = e;
            ms.Position = 0;
            seat.Read(reader,tick);
            foreach (var e in old) { seat.Retire(e); Game.Entities.Remove(e.ID); }
            foreach (var e in next) Game.Entities.Add(e.ID,e);
            seat.Apply(Game,tick);
            foreach (var e in next) Check(e.Selector.Selected && e.Selector.Writes == tick+1);
        }
        Check(GC.GetAllocatedBytesForCurrentThread() - before < 32L*count*128);
        // Reusing a larger scratch buffer must never apply a stale tail.
        foreach (var e in next) { Game.Entities.Remove(e.ID); e.Selector.selected = false; }
        foreach (var e in old) Game.Entities[e.ID] = e;
        Read(small,64);
        foreach (var e in old) { seat.Retire(e); Game.Entities.Remove(e.ID); }
        foreach (var e in next) Game.Entities.Add(e.ID,e);
        seat.Apply(Game,64);
        Check(next[0].Selector.Selected && !next.Skip(1).Any(e => e.Selector.Selected));
    }
    static void Main() {
        NativeSelection.Install(hook);
        Authority(4,false);
        Check(Encode().SequenceEqual(new byte[]{0}));
        Authority(1); Authority(2);
        var checkpoint = Encode(true);
        var wire = Encode();
        Check(checkpoint.SequenceEqual(new byte[]{0}) && wire.Length == 49 && wire[0] == 2);
        Check(Encode().SequenceEqual(checkpoint));
        // Same stream, different selected entities. Preserve unrelated members.
        foreach (bool left in new[] {true,false}) {
            DXGame.Current = new(); seat = new();
            var a = Add(1,left); var b = Add(2,!left); var other = Add(3,true);
            Read(wire);
            seat.Retire(a); Remove(a);
            seat.Retire(b); Remove(b);
            var x = Add(11); var y = Add(12);
            seat.Apply(Game,42); seat.Apply(Game,42);
            Check(x.Selector.Selected == left && y.Selector.Selected != left &&
                  x.Selector.Writes+y.Selector.Writes == 1 && other.Selector.Selected && other.Selector.Writes == 0);
        }
        // Neither a fresh checkpoint nor a demolition at the same site carries a link.
        Start(checkpoint); var n = Add(11); seat.Apply(Game,42); Check(n.Selector.Writes == 0);
        Start(wire,true,true); seat.Apply(Game,42); Check(((Structure)Game.GetEntityByID(11)).Selector.Writes == 0);
        foreach (int bad in Enumerable.Range(0,5)) {
            Start(wire); var next = Add(11);
            if (bad==0) next.CreatedByUpgrading=false;
            if (bad==1) next.CellArea=Rectangle.Empty;
            if (bad==2) next.Template.ID++;
            if (bad==3) next.Team=Team.Other;
            if (bad==4) next.Components.Clear();
            seat.Apply(Game,42);
            Check(next.Selector.Writes == 0);
        }
        // One delayed birth is permitted unless the user has changed selection.
        for (int mode=0;mode<3;mode++) {
            Start(wire); seat.Apply(Game,42);
            if (mode==1) Add(5,true);
            Read(checkpoint,43);
            if (mode==2) { seat.Apply(Game,43); Read(checkpoint,44); }
            var next = Add(11); seat.Apply(Game,mode==2 ? 44 : 43);
            Check(next.Selector.Selected == (mode==0));
        }
        // Bad IDs, duplicate IDs and incomplete records never select anything.
        foreach (int offset in new[] {1,9,17,25}) {
            byte[] bad = wire.ToArray();
            if (offset==25) Array.Copy(bad,1,bad,25,8); else Array.Clear(bad,offset,8);
            try { Start(bad); throw new Exception("malformed link accepted"); }
            catch (InvalidDataException) {}
        }
        try { Start(wire[..^1]); throw new Exception("truncation accepted"); }
        catch (EndOfStreamException) {}
        LargeFrames();
        RepeatedGroups();
        Check(TABMP.Game.Log.Warnings == 0);
    }
}
'''
