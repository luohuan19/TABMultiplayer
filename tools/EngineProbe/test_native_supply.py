"""Native building income and enhancement coverage with isolated engine doubles."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class NativeSupplyTests(TestCase):
    def test_game_mappings(self):
        for suffix in ('', '.steam'):
            path = HERE.parents[1] / f'mod/TABMP.LS2/TABMP.namemap{suffix}.tsv'
            fields = {line.split('\t')[1] for line in path.read_text().splitlines() if line.startswith('F\t')}
            self.assertIn('ZX.Entities.Building::zxresourcesCost_0', fields)
            self.assertIn('ZX.ZXLevelState::list_7', fields)
            for i in range(8):
                self.assertIn(f'ZX.ZXResourcesCost::int_{i}', fields)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_delta_coverage_and_checkpoint(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / 'NativeSupply.cs', root / 'NativeSupply.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.MP;
using ZX;
using ZX.Entities;

namespace DXVision {
    class DXEntity {
        internal ulong ID;
        internal bool Disposed;
    }
}
namespace ZX {
    struct ZXResourcesCost {
        int int_0, int_1, int_2, int_3, int_4, int_5, int_6, int_7;
        internal ZXResourcesCost(int v) {
            int_0 = v; int_1 = v+1; int_2 = v+2; int_3 = v+3;
            int_4 = v+4; int_5 = v+5; int_6 = v+6; int_7 = v+7;
        }
        internal int Gold => int_7;
        internal int Food => int_1;
        internal int[] All => new[] {int_0,int_1,int_2,int_3,int_4,int_5,int_6,int_7};
    }
    class ZXLevelState {
        List<Building> list_7 = new();
        internal List<Building> Areas => list_7;
        internal void Recompute() => throw new Exception("local game logic ran");
    }
}
namespace ZX.Entities {
    class Building : DXEntity {
        ZXResourcesCost zxresourcesCost_0;
        internal ZXResourcesCost Cost => zxresourcesCost_0;
        internal int Bonus;
        internal Building(ulong id, int v) { ID = id; Set(v); }
        internal void Set(int v) => zxresourcesCost_0 = new(v);
        internal int TotalGold => Cost.Gold + Hud.State.Areas.Sum(b => b.Bonus);
        internal int PreviewFood => Cost.Food + (Hud.State.Areas.FirstOrDefault()?.Bonus ?? 0);
        internal void Recompute() => throw new Exception("local production ran");
    }
    class Market : Building {
        internal Market(ulong id, int bonus) : base(id,0) { Bonus = bonus; }
    }
}
namespace TABMP.Game {
    static class Log { internal static void Info(string text) {} }
    static class Hud {
        internal static ZXLevelState State;
        internal static object LevelState() => State;
    }
    static class G {
        internal static Type T(string name) => typeof(G).Assembly.GetType(name,true);
        internal static FieldInfo F(string name) => T(name.Split("::")[0]).GetField(name.Split("::")[1],
            BindingFlags.NonPublic|BindingFlags.Instance);
    }
}
class World {
    public ZXLevelState Level = new();
    public Building House;
    public Market Left = new(2,16), Right = new(3,8);
    public NativeSupply View = new();
    NativeSupply.Slot[] slots;
    public World(int v) {
        House = new Building(1,v);
        slots = new[]{NativeSupply.Track(House),NativeSupply.Track(Left),NativeSupply.Track(Right)};
    }
    public void Rebuild() {
        Right.Disposed = true;
        Right = new Market(3,8);
        slots[2] = NativeSupply.Track(Right);
    }
    public void Observe() {
        Hud.State = Level;
        foreach (var slot in slots) if (!slot.Entity.Disposed) View.Observe(slot);
    }
    public byte[] Write(long tick, bool full = false) {
        using var ms = new MemoryStream();
        using var writer = new BinaryWriter(ms);
        if (full) View.WriteCheckpoint(writer,tick);
        else { Observe(); View.Write(writer,tick); }
        return ms.ToArray();
    }
    public void Read(byte[] packet, long tick) {
        Observe();
        using var reader = new BinaryReader(new MemoryStream(packet));
        View.Read(reader,tick);
        if (reader.BaseStream.Position != packet.Length) throw new Exception("trailing supply bytes");
    }
}
class Tests {
    static void Check(bool ok) { if (!ok) throw new Exception("supply mismatch"); }
    static void Reject(Action test) {
        try { test(); throw new Exception("accepted a bad frame"); }
        catch (InvalidDataException) {}
        catch (EndOfStreamException) {}
    }
    static void LargeCheckpoint() {
        const int n = 4096;
        var from = new NativeSupply();
        var to = new NativeSupply();
        var buildings = new List<Building>();
        Hud.State = new();
        for (int i=0; i<n; i++) {
            ulong id = i == n-1 ? ulong.MaxValue : 2UL*(ulong)(i+1);
            from.Observe(NativeSupply.Track(new Building(id,i)));
            var b = new Building(id,-1);
            buildings.Add(b); to.Observe(NativeSupply.Track(b));
        }
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        from.Write(writer,0);
        var snapshot = stream.ToArray();
        stream.Position = 0;
        from.WriteCheckpoint(writer,0);
        Check(stream.ToArray().SequenceEqual(snapshot));
        // Preserving order alone is insufficient. A gap in the middle
        // can still name a building absent from the projected world.
        var missing = new NativeSupply();
        foreach (var b in buildings) missing.Observe(NativeSupply.Track(b));
        var bad = snapshot.ToArray();
        bad[5+(n/2)*40]++;
        Reject(()=>missing.Read(new BinaryReader(new MemoryStream(bad)),90000));
        Check(buildings.All(b=>b.Cost.Gold == 6));
        to.Read(new BinaryReader(new MemoryStream(snapshot)),90000);
        for (int i=0; i<n; i++) Check(buildings[i].Cost.Gold == i+7);
    }
    static void MirrorDriftAndCoverage() {
        var source = new World(20);
        source.Level.Areas.AddRange(new[] { source.Right, source.Left });
        var seat = new World(-100);
        seat.Read(source.Write(0),0);
        var before = seat.Level.Areas;
        for (int i=0; i<8; i++) {
            // A local preview can overwrite just one counter, including
            // the last one. An unchanged packet must repair it as well.
            object values = seat.House.Cost;
            G.F("ZX.ZXResourcesCost::int_" + i).SetValue(values, -12345);
            G.F("ZX.Entities.Building::zxresourcesCost_0").SetValue(seat.House, values);
            Check(seat.House.Cost.All[i] == -12345);
            var idle = source.Write(i + 1);
            Check(idle.SequenceEqual(new byte[] { 0 }));
            seat.Read(idle, i + 1);
            Check(seat.House.Cost.All.SequenceEqual(source.House.Cost.All));
        }
        // Both coverage slots shifted left. Preserve their order and
        // list identity, then reject a removed slot with a stale index.
        source.House.Disposed = seat.House.Disposed = true;
        var shift = source.Write(9);
        Check(shift.SequenceEqual(new byte[] { 0 }));
        seat.Read(shift,9);
        Check(ReferenceEquals(before,seat.Level.Areas) &&
            before.SequenceEqual(new[]{seat.Right,seat.Left}));
        seat.Right.Disposed = true;
        seat.Left.Set(-50);
        Reject(()=>seat.Read(shift,10));
        Check(seat.Left.Cost.Gold == -43 && ReferenceEquals(before, seat.Level.Areas));
    }
    static void Main() {
        LargeCheckpoint();
        MirrorDriftAndCoverage();
        Check(NativeSupply.Track(new DXEntity {ID=7}) == null);
        var server = new World(10);
        var source = server.Level.Areas;
        source.AddRange(new[]{server.Right,server.Left});
        var first = server.Write(0);
        var seat = new World(0);
        seat.Read(first,0);
        Check(seat.Level.Areas.SequenceEqual(new[]{seat.Right,seat.Left}));
        Check(seat.House.Cost.All.SequenceEqual(server.House.Cost.All));
        Check(seat.House.TotalGold == 41 && seat.House.PreviewFood == 19);
        // Idle packet. Correct a local tooltip overwrite and stale coverage
        // without mutating any authoritative value or list.
        seat.House.Set(-10); seat.Level.Areas.Clear();
        var idle = server.Write(1);
        Check(idle.Length == 1 && idle[0] == 0);
        seat.Read(idle,1);
        Check(seat.House.TotalGold == 41 && server.House.Cost.Gold == 17);
        Check(ReferenceEquals(source,server.Level.Areas) && source.Count == 2);
        server.House.Set(-3);
        var delta = server.Write(2);
        Check(delta[0] == 1 && delta.Length == 45);
        seat.Read(delta,2);
        Check(seat.House.Cost.All.SequenceEqual(server.House.Cost.All));
        source.Reverse();
        var area = server.Write(3);
        Check(area[0] == 2); seat.Read(area,3);
        Check(seat.House.PreviewFood == 14 && seat.House.TotalGold == 28);
        // A checkpoint reflects the published boundary, even if the source
        // has already changed. It does not consume the next delta.
        source.Clear(); server.House.Set(60);
        var rejoin = new World(1);
        rejoin.Read(server.Write(3,true),3);
        Check(rejoin.House.TotalGold == seat.House.TotalGold);
        var both = server.Write(4); Check(both[0] == 3);
        seat.Read(both,4); rejoin.Read(both,4);
        Check(rejoin.House.TotalGold == 67 && seat.House.TotalGold == 67);
        // Deferred additions, retired rows and a reused ID never insert
        // an unrelated object into the local enhancement list.
        source.AddRange(new[]{server.Right,server.Right,new Market(44,44)});
        seat.Read(server.Write(5),5);
        Check(seat.Level.Areas.Count == 1 && source.Count == 3);
        server.Rebuild(); seat.Rebuild(); source.Add(server.Right);
        var replacement = server.Write(6); Check(replacement[0] == 3);
        seat.Read(replacement,6);
        Check(seat.Level.Areas.Count == 1 && seat.Level.Areas[0] == seat.Right);
        server.Right.Disposed=true; seat.Right.Disposed=true;
        seat.Read(server.Write(7),7);
        Check(seat.Level.Areas.Count == 0 && source.Count == 4);
        // A malformed final section cannot partially update the game's HUD.
        foreach (int offset in new[]{0,1,5,13,45,125,129,137,145}) {
            var victim = new World(100);
            byte[] bad = first.ToArray();
            if (offset==145) Array.Resize(ref bad,144);
            else if (offset==0) bad[0]=8;
            else if (offset==137) Array.Copy(bad,129,bad,137,8);
            else Array.Copy(BitConverter.GetBytes(int.MaxValue),0,bad,offset,4);
            Reject(()=>victim.Read(bad,0));
            Check(victim.House.Cost.Gold == 107 && victim.Level.Areas.Count == 0);
        }
        Reject(()=>new World(0).Read(idle,0));
        Reject(()=>server.Read(idle,8));
        Reject(()=>seat.Read(idle,9));
        var unannounced = new World(0); unannounced.Read(first,0); unannounced.Rebuild();
        Reject(()=>unannounced.Read(idle,1));
    }
}
'''
