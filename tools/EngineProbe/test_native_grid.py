"""Grid delta staging and live component traversal with isolated engine doubles."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class NativeGridTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_grid_retry_and_visibility(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(Path(__file__).with_name('NativeGrid.cs'), root / 'NativeGrid.cs')
            (root / 'Program.cs').write_text(HARNESS)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<AllowUnsafeBlocks>true</AllowUnsafeBlocks><OutputType>Exe</OutputType>'
                '<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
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

namespace DXVision {
    static class DXWorldGrid { public static uint[,] Grid {get;set;} }
    class DXEntity { public bool Disposed; public object SceneObject = new(); }
    class DXComponent { public DXEntity Entity {get;set;} = new(); }
    sealed class Watch : DXComponent {
        public static List<int> Trace;
        public int Id, Visits;
        public void method_0() => Trace?.Add(-Id);
        public void method_1() { Visits++; Trace?.Add(Id); }
    }
    class Alternate : HashSet<DXComponent>, IEnumerable<DXComponent> {
        public Watch Only = new() {Id=100};
        IEnumerator<DXComponent> IEnumerable<DXComponent>.GetEnumerator() { yield return Only; }
    }
    class DXGame {
        public static DXGame Current = new();
        public IEnumerable<DXComponent> Items;
        public IEnumerable<DXComponent> ComponentsOfType(Type t) =>
            t == typeof(Watch) && Extension.Current.HideEnemiesIfNotWatched ? Items : throw new Exception();
    }
}
namespace TABMP { class ReplayClock { public static bool Native, NativeSeat; } }
namespace TABMP.Sim {
    class GridSync { public static bool ResourcesFrozen => true; public static ulong ResourceHash() => 42; }
}
namespace TABMP.Game {
    class Log { public static void Info(string text) {} }
    class Extension {
        public static Extension Current = new();
        public static Extension smethod_0() => Current;
        public bool HideEnemiesIfNotWatched {get;set;}
    }
    class Map {
        public static Map class52_0, class53_0;
        public bool bool_0, bool_3;
        public byte[,] zxterrainResourceType_0 = new byte[1,1];
        public uint uint_1;
        public uint[,] uint_0, Mask;
        public int[] int_3;
        public Map(int n) {
            uint_0 = new uint[1,n];
            Mask = new uint[1,n]; Mask[0,n-2] = 0xF0;
            int_3 = new int[n];
            Select();
        }
        public void Select() { class52_0 = class53_0 = this; DXWorldGrid.Grid = Mask; }
    }
    class G {
        public static Type T(string s) => s switch {
            "Class52" or "Class53" => typeof(Map), "ZX.ZXTerrainResourceType" => typeof(byte),
            "ZX.GameSystems.ZXLevelExtension" => typeof(Extension),
            "ZX.Components.CInvisibleWhenNotWatched" => typeof(Watch), _ => throw new Exception(s)
        };
        public static FieldInfo F(string s) => T(s.Split("::")[0]).GetField(s.Split("::")[1]);
        public static MethodInfo M(string s) => T(s.Split("::")[0]).GetMethod(s.Split("::")[1]);
    }
}

class Tests {
    static void Check(bool ok) { if (!ok) throw new Exception("grid mismatch"); }
    static void Reject(Action f) {
        try { f(); } catch (InvalidDataException) { return; } catch (EndOfStreamException) { return; }
        throw new Exception("accepted bad grid");
    }
    static void Visibility() {
        var refresh = typeof(NativeGrid).GetNestedType("Visibility",BindingFlags.NonPublic)
            .GetMethod("Refresh",BindingFlags.Static|BindingFlags.NonPublic).CreateDelegate<Action<bool>>();
        var a = new Watch {Id=1}; var b = new Watch {Id=2};
        var set = new HashSet<DXComponent> { a, null, b, new Watch {Entity=null},
            new Watch {Entity=new(){Disposed=true}}, new Watch {Entity=new(){SceneObject=null}} };
        DXGame.Current.Items = set;
        Watch.Trace = new();
        refresh(true);
        Check(Watch.Trace.Count == 0);
        Extension.Current.HideEnemiesIfNotWatched = true;
        refresh(true);
        Check(Watch.Trace.SequenceEqual(new[]{-1,1,-2,2}));
        set.Remove(a); b.Entity.Disposed = true;
        set.Add(new Watch {Id=3});
        refresh(false);
        DXGame.Current.Items = new Alternate { a };
        refresh(false);
        Check(Watch.Trace.SequenceEqual(new[]{-1,1,-2,2,3,100}));
        Watch.Trace = null;
        set.Clear();
        for (int i=0; i<13016; i++) set.Add(new Watch());
        DXGame.Current.Items = set;
        for (int i=0; i<8; i++) refresh(false);
        long start = GC.GetAllocatedBytesForCurrentThread();
        for (int i=0; i<64; i++) refresh(false);
        long allocated = GC.GetAllocatedBytesForCurrentThread() - start;
        Check(allocated == 0 && set.Cast<Watch>().All(x => x.Visits == 72));
        Extension.Current.HideEnemiesIfNotWatched = false;
    }
    static void Deltas() {
        const int cells = 16637;
        var src = new Map(cells); var server = new NativeGrid();
        var dst = new Map(cells); var client = new NativeGrid();
        byte[] Send(int t, bool full=false, bool cold=false) {
            src.Select();
            using var ms = new MemoryStream();
            using var w = new BinaryWriter(ms);
            if (full) server.WriteFull(w,t);
            else (cold ? new NativeGrid() : server).Write(w,t);
            return ms.ToArray();
        }
        void Apply(byte[] frame, int t) {
            dst.Select();
            using var r = new BinaryReader(new MemoryStream(frame));
            client.Read(r,t);
            Check(r.BaseStream.Position == frame.Length && server.Digest == client.Digest);
        }
        var random = new Random(10);
        for (int t=0; t<100; t++) {
            // Alternate full replacements, moderately dense wire deltas,
            // scattered pixels, block boundaries, quiet ticks and front swaps.
            if (t % 7 == 1) src.int_3 = (int[])src.int_3.Clone();
            int touches = (t%10) switch { 3=>cells, 4=>300, 6=>0, _=>4 };
            for (int i=0; i<touches; i++) {
                int idx = touches>4 ? i : i switch { 0=>511, 1=>512, 2=>cells-1, _=>random.Next(513,cells-1) };
                src.uint_0[0,idx]++; src.Mask[0,idx] ^= uint.MaxValue; src.int_3[idx]--;
            }
            if (t%10 == 2) {
                var previous = Send(t-1,true);
                src.uint_0[0,31] = uint.MaxValue;
                Reject(()=>Send(t));
                src.uint_0[0,31] = dst.uint_0[0,31];
                Check(previous.SequenceEqual(Send(t-1,true)));
            }
            var packet = Send(t);
            if (t%10 == 1) {
                // Abandon a valid but different set of indices in all
                // three pending buffers. The correct retry omits index 30.
                byte[] bad = (byte[])packet.Clone();
                for (int pos=20, i=0; i<3; i++) {
                    int n = BitConverter.ToInt32(bad,pos);
                    Check(n>0);
                    BitConverter.GetBytes(30).CopyTo(bad,pos+4);
                    pos += 4+8*n;
                }
                ulong digest = client.Digest;
                Reject(()=>Apply(bad,t));
                Reject(()=>Apply(bad[..32],t));
                Check(client.Digest == digest);
            }
            dst.Mask[0,4] ^= 42; dst.int_3[3]++; dst.uint_0[0,2]++;
            Apply(packet,t);
            for (int i=0; i<cells; i++) Check(src.Mask[0,i]==dst.Mask[0,i] &&
                src.uint_0[0,i]==dst.uint_0[0,i] && src.int_3[i]==dst.int_3[i]);
            if (t>0) Check(Send(t,true).SequenceEqual(Send(t,cold:true)));
        }
    }
    static void QuietRepairs() {
        // The wire remains quiet. Local visual changes at any cell, including
        // the very last word, still require a repair and a redraw.
        const int cells = 131;
        var src = new Map(cells); var server = new NativeGrid();
        var dst = new Map(cells); var client = new NativeGrid();
        using var ms = new MemoryStream(128);
        using var writer = new BinaryWriter(ms);
        using var reader = new BinaryReader(ms);
        int allocating = 0;
        for (int tick = 0; tick < 1024; ++tick) {
            src.Select();
            ms.Position = 0;
            server.Write(writer, tick);
            dst.Select();
            int first = tick % cells;
            dst.uint_0[0,first] = 9;
            dst.Mask[0,first] ^= 42;
            dst.int_3[first] = -1;
            dst.int_3[cells-1] = 1;
            dst.uint_1 = 7;
            dst.bool_0 = dst.bool_3 = false;
            ms.Position = 0;
            long before = GC.GetAllocatedBytesForCurrentThread();
            client.Read(reader, tick);
            if (tick >= 512 && GC.GetAllocatedBytesForCurrentThread() != before) allocating++;
            Check(dst.uint_0[0,first] == 0 && dst.Mask[0,first] == src.Mask[0,first] &&
                  dst.int_3[first] == 0 && dst.int_3[cells-1] == 0 &&
                  dst.uint_1 == 0 && dst.bool_0 && dst.bool_3 && client.Digest == server.Digest);
        }
        // Allow sporadic runtime bookkeeping, never a boxed revision per frame.
        Check(allocating < 8);
    }
    static void Main() { Visibility(); Deltas(); QuietRepairs(); }
}
'''
