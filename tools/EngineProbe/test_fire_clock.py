"""Exercise the fire hash hook and journal without a game process."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class FireClockTests(TestCase):
    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_capture_replay_and_rejection(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            shutil.copyfile(Path(__file__).with_name('FireClock.cs'), root / 'FireClock.cs')
            (root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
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
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.MP;
using TABMP.Sim;
using ZX.Entities;

namespace DXVision
{
    class DXEntity
    {
        public ulong ID;
        public PointF Position;
        public int HashCode => (int)ID;
        public bool IsIAFrameModule(int n) => HashCode % n == 0;
    }
}
namespace ZX.Entities { class Fire : DXEntity { public int int_0; } }
namespace TABMP.Game
{
    static class G
    {
        public static Type T(string name) => Type.GetType(name, true);
        public static FieldInfo F(string name) => T(name.Split("::")[0]).GetField(name.Split("::")[1]);
    }
}
namespace TABMP.Sim { static class SimContext { public static bool InSim = true; public static long Tick; } }
static class Log { public static void Info(string s) { } }

namespace HarmonyLib
{
    record CodeInstruction(OpCode opcode, object operand = null)
    {
        public bool Calls(MethodInfo m) => opcode == OpCodes.Call && operand == m;
    }
    record HarmonyMethod(Type Type, string Name);
    static class AccessTools
    {
        public static MethodInfo PropertyGetter(Type t, string name) => t.GetProperty(name).GetMethod;
        public static MethodInfo Method(Type t, string name, Type[] args = null) =>
            args == null ? t.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic) : t.GetMethod(name, args);
    }
    class Harmony
    {
        public Func<int, DXEntity, int> Observe;
        public void Patch(MethodInfo original, HarmonyMethod transpiler)
        {
            var patch = AccessTools.Method(transpiler.Type, transpiler.Name)
                .CreateDelegate<Func<IEnumerable<CodeInstruction>, IEnumerable<CodeInstruction>>>();
            var source = new CodeInstruction(OpCodes.Call, AccessTools.PropertyGetter(typeof(DXEntity), "HashCode"));
            var code = patch(new[] { source }).ToArray();
            if (original.Name != "IsIAFrameModule" || code.Length != 3 || code[0] != source ||
                code[1].opcode != OpCodes.Ldarg_0 || code[2].opcode != OpCodes.Call)
                throw new Exception("unexpected fire hook");
            Observe = ((MethodInfo)code[2].operand).CreateDelegate<Func<int, DXEntity, int>>();
        }
    }
}
static class Test
{
    const string Journal = "fire-clock.bin";
    static string Dir(string name) => Directory.CreateDirectory(name).FullName;
    static void Require(bool ok, string label) { if (!ok) throw new Exception(label); }
    static void Reject(Action run, string label)
    {
        try { run(); }
        catch (InvalidDataException) { return; }
        throw new Exception("accepted " + label);
    }

    static void Main()
    {
        var h = new Harmony();
        FireClock.Install(h);
        var read = h.Observe;
        var a = new Fire { ID = 1, int_0 = 3, Position = new(1.5f, -2) };
        var b = new Fire { ID = 2, int_0 = 3, Position = new(4, 5) };
        var c = new Fire { ID = 3, int_0 = 3, Position = a.Position };
        Require(read(10, a) == 10 && read(11, a) == 11, "inactive hook");

        string capture = Dir("capture");
        FireClock.Begin(null, capture);
        SimContext.Tick = 20;
        SimContext.InSim = false;
        Require(read(12, a) == 12, "outside simulation");
        SimContext.InSim = true;
        Require(read(13, new DXEntity { ID = a.ID }) == 13, "ordinary entity");
        Require(read(-7, a) == -7 && read(8, b) == 8 && read(9, c) == 9, "first samples");
        SimContext.Tick++;
        Require(read(99, a) == -7, "same fire resampled");
        a.int_0++; // Reusing an ID for another birth must get a new row.
        Require(read(42, a) == 42, "pool reuse");
        FireClock.Finish();
        string file = Path.Combine(capture, Journal);
        Require(new FileInfo(file).Length == 16 + 4 * 20 && read(99, a) == 99, "journal or shutdown");

        // Different runtime IDs and order. Only coincident births use FIFO.
        a.ID = 101; b.ID = 102; c.ID = 103;
        void Replay()
        {
            SimContext.Tick = 20;
            a.int_0 = 3;
            Require(read(1, b) == 8 && read(2, a) == -7 && read(3, c) == 9, "phase assignment");
            SimContext.Tick++;
            Require(read(4, a) == -7, "replayed phase lost");
            a.int_0++;
            Require(read(5, a) == 42 && a.ID == 101 && b.ID == 102 && c.ID == 103, "identity changed");
        }
        FireClock.Begin(capture, Dir("replay"));
        Replay();
        FireClock.Finish();

        FireClock.Begin(Dir("legacy"), Dir("upgraded"));
        Require(read(77, a) == 77, "legacy recording invented a phase");
        FireClock.Finish();
        Require(new FileInfo(Path.Combine("upgraded", Journal)).Length == 16 + 20, "legacy capture");

        string failed = Dir("failed");
        FireClock.Begin(capture, failed);
        Reject(FireClock.Finish, "missing fire");
        FireClock.Begin(capture, failed);
        Replay();
        Require(read(6, new Fire { ID = 104 }) == 6, "unexpected fire changed");
        Reject(FireClock.Finish, "extra fire");
        Require(!File.Exists(Path.Combine(failed, Journal)), "published failed replay");
        using (var stream = File.OpenWrite(file)) stream.SetLength(stream.Length - 1);
        Reject(() => FireClock.Begin(capture, failed), "truncated journal");
    }
}
'''
