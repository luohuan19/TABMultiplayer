"""Compare the generated cloud index with the unmodified serial checksum."""

from pathlib import Path
import os
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_checksum
import prepare_localperf


PROJECT = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2'


def prepare(lab):
    for name in ('TABMP.Sim/Driver.cs', 'TABMP.Sim/Checksum.cs', 'TABMP.Sim/Profiler.cs', 'TABMP.Game/Engine.cs'):
        (lab / name).parent.mkdir(exist_ok=True)
        shutil.copyfile(PROJECT / name, lab / name)
    prepare_localperf.apply(lab)


def part(text, left, right):
    return text[text.index(left):text.index(right, text.index(left))]


def program(lab):
    prepare(lab)
    prepare_checksum.apply(lab)
    d = (lab / 'TABMP.Sim/Driver.cs').read_text()
    c = (lab / 'TABMP.Sim/Checksum.cs').read_text()
    e = (lab / 'TABMP.Game/Engine.cs').read_text()
    jobs = part(d, 'private const int Chunk', 'public static double WallMs') + part(
        d, 'private static void LocalPassParallel', '/// <summary>The tick whose physics')
    scan = part(c, 'public struct Row', 'private static readonly Dictionary<Type, int>') + part(
        c, 'private const int FillChunk', "/// <summary>A float's raw bits") + part(
        c, 'private static bool IsLocal(', '/// <summary>\n\t/// The globals, in a fixed order') + part(
        c, 'public static byte[] Serialize(Snapshot s)', 'public static Snapshot Deserialize(')
    engine = part(e, 'public static bool TryPlainUpdate', "/// <summary>One entity's update")
    return HARNESS.replace('/* jobs */', jobs).replace('/* scan */', scan).replace('/* engine */', engine)


class ChecksumPass(TestCase):
    def test_retains_both_fallback_workers_and_hash_loop(self):
        with TemporaryDirectory() as workspace:
            root = Path(workspace)
            prepare(root)
            path = root / 'TABMP.Sim/Checksum.cs'
            driver = root / 'TABMP.Sim/Driver.cs'
            old_fill = prepare_checksum._job(path.read_text(), '_fillChunk')
            old_pass = prepare_checksum._job(driver.read_text(), '_classify')
            tail = path.read_text().split('Array.Sort(array, 0, num, _byId);')[1]
            prepare_checksum.apply(root)
            self.assertEqual(prepare_checksum._job(path.read_text(), '_fillChunk'), old_fill)
            self.assertEqual(prepare_checksum._job(driver.read_text(), '_classify'), old_pass)
            self.assertIn('ShortCheck.Stripe > 0 ? TilePhase.WaitPhase.Checksum : TilePhase.WaitPhase.Default',
                          path.read_text())
            # Save validation may bypass publication after building a snapshot.
            # All hash computation and the entire tick history stay unchanged.
            prepared = path.read_text().split('Array.Sort(array, 0, num, _byId);')[1]
            self.assertEqual(prepared, tail.replace('lock (_recent)',
                                                   'if (!publish) return snapshot;\n\t\tlock (_recent)', 1))
            self.assertIn('Requested && ReplayClock.Optimize;', path.read_text())
            self.assertIn('Checksum.ShortCheck.Report', (root / 'TABMP.Sim/Profiler.cs').read_text())
            self.assertNotIn('ShortCheck', (PROJECT / 'TABMP.Sim/Checksum.cs').read_text())

    def test_refuse_incompatible_source_without_partial_edits(self):
        with TemporaryDirectory() as workspace:
            root = Path(workspace)
            prepare(root)
            (root / 'TABMP.Sim/Profiler.cs').write_text('')
            files = sorted(root.rglob('*.cs'))
            originals = [f.read_bytes() for f in files]
            with self.assertRaises(ValueError):
                prepare_checksum.apply(root)
            self.assertEqual([f.read_bytes() for f in files], originals)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_exact_rows_and_hashes(self):
        with TemporaryDirectory() as workspace:
            root = Path(workspace)
            test = root / 'test'
            test.mkdir()
            (test / 'Program.cs').write_text(program(root))
            (test / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<AllowUnsafeBlocks>true</AllowUnsafeBlocks><OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            for flag, stripe in (('', '0'), ('0', '1'), ('1', '0'), ('1', '1')):
                env = dict(os.environ, TABMP_PROBE_SHORT_CHECK=flag, TABMP_PROBE_CHECK_BALANCE=stripe)
                subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=test,
                               env=env, check=True, timeout=90)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;
using System.Threading.Tasks;

namespace TABMP.MP {
    static class Ownership { public static bool On = true; public static ulong Hash = 123456; }
    static class Colonies { public static bool On = true; public static ulong ExtraHash() => 789; }
}
static class ModInfo {
    public const string ExpectedExeMd5 = "verified";
    public static Model Build = new();
    public sealed class Model { public string Id = "gog", Md5 = ExpectedExeMd5; }
}
class DXEntity {
    public bool Disposed;
    public bool FreeingToPool { get; set; }
    public float LastH { get; set; }
    public float _H;
    public Action EventOnUpdate;
    public PointF Position;
    public ulong ID;
}
class Unit : DXEntity {}
class Soldier : Unit {}
class Effect : DXEntity {}
static class Hud { public static Type ZXEntityType => typeof(Unit); }
class DXGame { public static DXGame Current = new(); }
static class Engine {
    public static List<DXEntity> All;
    public static List<DXEntity> Entities(DXGame _) => All;
    class InfoRow { public bool Plain; }
    static InfoRow Info(Type type) => new InfoRow { Plain = type == typeof(DXEntity) };
    static Action _eventOnUpdateEnt(DXEntity e) => e.EventOnUpdate;
    static float _h(DXEntity e) => e._H;
    public static bool FreeingToPool(DXEntity e) => e.FreeingToPool;
    /* engine */
}
static class ReplayClock { public static bool Optimize, SmoothSeat, Benchmark = true; }
static class SimContext {
    public static long Tick;
    public static bool IsPrivate(ulong id) => id == 99;
}
static class TilePhase {
    public const int Threads = 4;
    public enum WaitPhase { Default, Classify, Checksum }
    public static int BalancedScans;
    public static Action After;
    public static void ParallelFor(int count, Action<int> job, int threads, WaitPhase phase = WaitPhase.Default) {
        if (phase == WaitPhase.Classify && (!Checksum.ShortCheck.ReadPlain || !ReplayClock.Optimize))
            throw new InvalidOperationException();
        if (phase == WaitPhase.Checksum) {
            if (!Checksum.ShortCheck.Enabled || !Checksum.ShortCheck.ReadPlain || Checksum.ShortCheck.Stripe <= 0)
                throw new InvalidOperationException("Unbalanced checksum assistance");
            BalancedScans++;
        }
        Parallel.For(0, count, job);
        var once = After;
        After = null;
        once?.Invoke();
    }
}
static class Checksum {
    const int HashedGlobals = 2;
    static long[] Globals() => new long[] { SimContext.Tick, -778, 991 };
    static int TypeHash(Type t) => t.GetHashCode();
    static uint Bits(float f) => BitConverter.SingleToUInt32Bits(f);
    /* scan */
}
static class Driver {
    public static bool InTick;
    const int ThreadsWanted = 4;
    static readonly List<DXEntity> _shared = new();
    static void Update(DXEntity e) => e.EventOnUpdate?.Invoke();
    /* jobs */
    static void Check(bool ok) { if (!ok) throw new Exception("Checksum invariant " + SimContext.Tick); }
    static void Classify(List<DXEntity> list, int? count = null) {
        ++SimContext.Tick;
        _shared.Clear();
        LocalPassParallel(list, count ?? list.Count);
    }
    static void Compare(List<DXEntity> list, bool reuse) {
        Engine.All = list;
        long hits = Checksum.ShortCheck.Hits, fallback = Checksum.ShortCheck.Fallback;
        long packed = Checksum.ShortCheck.Packed;
        int scans = TilePhase.BalancedScans;
        InTick = true;
        var actual = Checksum.Take(SimContext.Tick);
        var rows = actual.Rows;
        InTick = false;
        var expected = Checksum.Take(SimContext.Tick);
        Check(actual.Hash == expected.Hash && actual.EntityHash == expected.EntityHash);
        Check(actual.Globals.SequenceEqual(expected.Globals) && rows.SequenceEqual(expected.Rows));
        bool active = Environment.GetEnvironmentVariable("TABMP_PROBE_SHORT_CHECK") == "1" && ReplayClock.Optimize;
        Check(Checksum.ShortCheck.Hits == hits + (active && reuse ? 1 : 0));
        Check(Checksum.ShortCheck.Fallback == fallback + (active && !reuse ? 1 : 0));
        Check(TilePhase.BalancedScans - scans == Checksum.ShortCheck.Packed - packed);
    }
    static void Main() {
        var list = Enumerable.Range(0, 68001).Select(i => new DXEntity { ID = (ulong)i }).ToList();
        for (int i = 0; i < 9419; i++) list[i * 7] = new Unit { ID = (ulong)(123456-i) };
        list[2047] = new Soldier { ID = 99 };
        list[2048] = new Unit { ID = 0, Disposed = true };
        list[4095] = new Unit { ID = 9999, FreeingToPool = true };
        list[4096] = null;
        list[4097] = new Effect();
        list[list.Count - 1] = new Unit { ID = 113 };
        ReplayClock.SmoothSeat = true;
        Classify(list); Compare(list, false);
        ReplayClock.SmoothSeat = false; ReplayClock.Optimize = true;
        // Keep the original chunk order and clear even the largest runs.
        var many = Enumerable.Range(0, 8193).Select(i => (DXEntity)new Unit { ID=(ulong)i + 100 }).ToList();
        Classify(many);
        Check(_shared.SequenceEqual(many));
        Check(_chunkShared.Take(5).All(chunk => chunk.All(item => item == null)));
        Classify(list);
        Check(_shared.SequenceEqual(list.Where(item => item is Unit && !item.Disposed &&
            !item.FreeingToPool && !SimContext.IsPrivate(item.ID))));
        // Identical, changed, disposed, recycled, changed sign and different NaN payloads.
        list[2]._H = -0.0f;
        list[3]._H = BitConverter.UInt32BitsToSingle(0x7fc00003);
        list[3].LastH = BitConverter.UInt32BitsToSingle(0x7fc00004);
        list[4]._H = 1234.5f;
        list[5]._H = 1234; list[5].Disposed = true;
        list[6]._H = 1234; list[6].FreeingToPool = true;
        Check(!Engine.SamePlainHeight(list[2]) && !Engine.SamePlainHeight(list[3]));
        Classify(list);
        Check(Engine.SamePlainHeight(list[2]) && Engine.SamePlainHeight(list[3]));
        Check(BitConverter.SingleToUInt32Bits(list[2].LastH) == 0x80000000);
        Check(BitConverter.SingleToUInt32Bits(list[3].LastH) == 0x7fc00003);
        Check(list[4].LastH == 1234.5f && list[5].LastH == 0 && list[6].LastH == 0);
        list[5].Disposed = list[6].FreeingToPool = false;
        ModInfo.Build.Id = "steam";
        Classify(list); Check(!Checksum.ShortCheck.ReadPlain);
        Check(list[5].LastH == 1234 && list[6].LastH == 1234);
        ModInfo.Build.Id = "gog"; ModInfo.Build.Md5 = "different";
        Classify(list); Check(!Checksum.ShortCheck.ReadPlain);
        ModInfo.Build.Md5 = ModInfo.ExpectedExeMd5;
        int calls = 0;
        list[1].EventOnUpdate = () => calls++;
        Classify(list);
        Check(calls == 1 && !Engine.SamePlainHeight(list[1]));
        Check(Checksum.ShortCheck.ReadPlain == Checksum.ShortCheck.Enabled);
        list[2047].ID = 333;
        list[2048].Disposed = false;
        list[4095].Position = new PointF(-0f, 2.25f);
        list[0].ID = 99;
        list[7].Disposed = true;
        list[14].FreeingToPool = true;
        Compare(list, true);
        if (Checksum.ShortCheck.Enabled) Check(Checksum.ShortCheck.Candidates < 10000);
        Compare(list, false); // Single use
        Classify(list); Compare(list.ToList(), false); // Same elements, different list
        Classify(list); list[1] = new Unit { ID = 111 }; Compare(list, false);
        Classify(list); list.Reverse(); Compare(list, false);
        Classify(list); list.RemoveAt(0); list.Add(new Unit()); Compare(list, false);
        Classify(list); list.Add(new Unit()); Compare(list, false);
        Classify(list); list.RemoveAt(list.Count - 1); Compare(list, false);
        Classify(list, list.Count - 1); Compare(list, false);
        Classify(list); SimContext.Tick++; Compare(list, false);
        Classify(list);
        if (Checksum.ShortCheck.Enabled) Checksum.ShortCheck.End[1] = 0;
        Compare(list, false);
        // Detect late replacement and growth even after the candidate fill.
        Classify(list);
        if (Checksum.ShortCheck.Enabled) TilePhase.After = () => list[11] = new Unit { ID = 881 };
        Compare(list, false);
        Classify(list);
        if (Checksum.ShortCheck.Enabled) TilePhase.After = () => {
            while (list.Count <= 69632) list.Add(new Unit { ID = (ulong)list.Count });
        };
        Compare(list, false);
        Classify(list); Compare(list, true);
        // Concentrate nearly all candidates at the end and warm the
        // plain cache. This makes the first movement overlap its source.
        bool balance = Checksum.ShortCheck.Enabled &&
            Environment.GetEnvironmentVariable("TABMP_PROBE_CHECK_BALANCE") == "1";
        foreach (int size in new[] { 16384, 16385, 62513 }) {
            list = Enumerable.Range(0, size).Select(i => i < 300 || (i >= 2700 && i < size - 5000)
                ? new DXEntity() : new Unit { ID = 200000u + (uint)i }).ToList();
            Classify(list); Compare(list, true);
            long packed = Checksum.ShortCheck.Packed;
            Classify(list); Compare(list, true);
            Check(Checksum.ShortCheck.Packed == packed + (balance ? 1 : 0));
            if (balance) {
                Check(Checksum.ShortCheck.Stripe > 0 && Checksum.ShortCheck.Stripe <= 4096);
                Check(Checksum.ShortCheck.Used == 7400);
                Check(Checksum.ShortCheck.Indices.Take(7400).SequenceEqual(
                    Enumerable.Range(300, 2400).Concat(Enumerable.Range(size - 5000, 5000))));
            }
            Classify(list);
            if (Checksum.ShortCheck.Enabled) TilePhase.After = () => list[8000] = new Unit { ID = 50000 };
            Compare(list, false);
        }
        Checksum.ShortCheck.Reset();
        Check(Checksum.ShortCheck.Total == 0 && Checksum.ShortCheck.Hits == 0);
        list = Enumerable.Range(0, 8193).Select(i => new DXEntity()).ToList();
        Classify(list); Compare(list, true);
        Classify(list); Compare(list, true);
        Check(Checksum.ShortCheck.Report.Contains("short-check"));
        Console.WriteLine(Checksum.ShortCheck.Report);
    }
}
'''
