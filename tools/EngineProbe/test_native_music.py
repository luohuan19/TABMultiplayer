"""Exercise the authority hooks and desktop state machine with a silent game fixture."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


class MusicBindings(TestCase):
    def test_game_contracts(self):
        mod = Path(__file__).resolve().parents[2] / 'mod' / 'TABMP.LS2'
        for suffix in ('', '.steam'):
            with self.subTest(suffix=suffix):
                rows = (mod / f'TABMP.namemap{suffix}.tsv').read_text(encoding='utf-8-sig').splitlines()
                entries = {(k, name): v for k, name, v in (r.split('\t', 2) for r in rows if r.count('\t') >= 2)}
                for number in (2, 3, 4, 39, 58, 59, 60, 41, 55, 56, 57, 40):
                    self.assertEqual(entries['S', f'GClass149+GClass152::smethod_{number}'], '')
                for number in (27, 28, 29):
                    self.assertEqual(entries['S', f'Class51::method_{number}'], 'System.String')
                self.assertEqual(entries['S', 'Class51::method_31'], 'System.Int32')
                for name in ('class51_0', 'int_3', 'int_4'):
                    self.assertIn(('F', 'Class51::' + name), entries)


@skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
class NativeMusicTests(TestCase):
    @classmethod
    def setUpClass(cls):
        temp = TemporaryDirectory()
        cls.addClassCleanup(temp.cleanup)
        cls.root = Path(temp.name)
        for source in ('NativeScore.cs', 'NativeMusic.cs'):
            shutil.copyfile(Path(__file__).with_name(source), cls.root / source)
        (cls.root / 'Program.cs').write_text(HARNESS, encoding='utf-8')
        (cls.root / 'Tests.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (cls.root / 'NuGet.Config').write_text(
            '<configuration><packageSources><clear/></packageSources></configuration>')
        subprocess.run(['dotnet', 'build', '-c', 'Release', '-v:q'], cwd=cls.root, check=True, timeout=90)

    def run_check(self, mode):
        subprocess.run(['dotnet', 'bin/Release/net8.0/Tests.dll', mode], cwd=self.root, check=True, timeout=20)

    def test_silent_authority_observes_requests_and_all_variants(self):
        self.run_check('source')

    def test_countdown_battle_end_and_quiet_repetition(self):
        self.run_check('desktop')

    def test_cancellation_and_unrelated_delayed_calls(self):
        self.run_check('cancel')

    def test_result_panel_stops_loops_and_preserves_one_actual_ending(self):
        self.run_check('result')

    def test_rejoin_suppresses_old_save_and_finished_wave(self):
        self.run_check('return')

    def test_zero_and_lost_handles_back_off_then_recover(self):
        self.run_check('retry')

    def test_late_callback_does_not_immediately_restart_the_new_loop(self):
        self.run_check('late')

    def test_failed_fade_retries_without_replaying_the_ending(self):
        self.run_check('fade')

    def test_disabled_and_unavailable_paths(self):
        for mode in ('guard', 'missing', 'changed'):
            with self.subTest(mode=mode):
                self.run_check(mode)


HARNESS = r'''
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.MP;
using TABMP.Sim;
using static TABMP.MP.MusicCue;

namespace TABMP.Game
{
    static class G
    {
        public const BindingFlags All = BindingFlags.Instance | BindingFlags.Static |
            BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
        static Type T(string spec) => typeof(G).Assembly.GetType(spec.Split("::")[0], true);
        public static MethodInfo M(string spec) => T(spec).GetMethod(spec.Split("::")[1], All);
        public static FieldInfo F(string spec) => T(spec).GetField(spec.Split("::")[1], All);
    }
    static class Log
    {
        public static int Warnings;
        public static void Info(string text) {}
        public static void Warn(string text) => Warnings++;
    }
}
namespace TABMP.Sim
{
    static class SimContext { internal static bool InSim; }
    static class Driver { internal static bool InTick; }
}
namespace TABMP.MP
{
    static class ReplayClock { internal static bool NativeSeat = true, TestSeat; }
    class NativeAmbience
    {
        internal static int Calls;
        internal static bool Quiet;
        internal void Update(bool quiet, double ms) { Calls++; Quiet = quiet; }
    }
}
namespace DXVision
{
    class DXGame {}
    static class DXSoundSystem
    {
        public static HashSet<int> Handles = new();
        static bool IsSoundPlaying(int id) => Handles.Contains(id);
        static bool IsSoundPlaying(string name) => throw new Exception("wrong overload");
    }
    static class DXHelper_Task
    {
        public static int Delay;
        public static void ExecuteWithDelay(int ms, Action callback) { Delay = ms; callback(); }
    }
}
namespace HarmonyLib
{
    static class AccessTools
    {
        public static MethodInfo Method(Type type, string name) => type.GetMethod(name, G.All);
    }
    class CodeInstruction
    {
        public OpCode opcode;
        public object operand;
    }
    class HarmonyMethod
    {
        public readonly MethodInfo Method;
        public HarmonyMethod(Type type, string name) { Method = AccessTools.Method(type, name); }
    }
    // Exercise the actual registered prefixes and the transpiler's replacement
    // call target. Only the two game methods with delays use the rewritten call.
    class Harmony
    {
        public static bool Changed;
        public static Dictionary<string, MethodInfo> Prefix = new();
        public static Dictionary<string, Action<int, Action>> Delay = new();
        public void Patch(MethodInfo target, HarmonyMethod prefix = null, HarmonyMethod transpiler = null)
        {
            if (prefix != null) Prefix.Add(target.Name, prefix.Method);
            if (transpiler == null) return;
            var call = new CodeInstruction { opcode = OpCodes.Call,
                operand = typeof(DXHelper_Task).GetMethod("ExecuteWithDelay") };
            var code = new List<CodeInstruction> { new() { opcode = OpCodes.Nop }, call };
            if (Changed && target.Name == "method_29") code.Remove(call);
            var rewrite = transpiler.Method.CreateDelegate<Func<IEnumerable<CodeInstruction>, IEnumerable<CodeInstruction>>>();
            var result = rewrite(code).ToArray();
            if (result.Length != 2 || result[0].opcode != OpCodes.Nop || result[1].opcode != OpCodes.Call)
                throw new Exception("unexpected scheduler rewrite");
            Delay.Add(target.Name, ((MethodInfo)result[1].operand).CreateDelegate<Action<int, Action>>());
        }
        public static bool Enter(string target, string name)
        {
            if (!Prefix.TryGetValue(target, out var before)) return true;
            return before.Invoke(null, before.GetParameters().Length == 0 ? null : new object[] { name }) as bool? ?? true;
        }
        public static void Schedule(string target, int ms, Action job)
        {
            if (Delay.TryGetValue(target, out var queue)) queue(ms, job);
            else DXHelper_Task.ExecuteWithDelay(ms, job);
        }
    }
}
class GClass149
{
    internal static bool Missing;
    class GClass152
    {
        static string smethod_2() => Missing ? "" : "C1";
        static string smethod_3() => "C2";
        static string smethod_4() => "C3";
        static string smethod_39() => "CF";
        static string smethod_58() => "B1";
        static string smethod_59() => "B2";
        static string smethod_60() => "B3";
        static string smethod_41() => "BF";
        static string smethod_55() => "E1";
        static string smethod_56() => "E2";
        static string smethod_57() => "E3";
        static string smethod_40() => "EF";
    }
}
class Class51
{
    internal static Class51 class51_0 = new();
    internal int int_3, int_4;
    internal bool Available = true, FailEnd;
    internal readonly List<string> Calls = new();
    int next;
    int Request(string name)
    {
        Calls.Add(name);
        if (!Available) return 0;
        DXSoundSystem.Handles.Add(++next);
        return next;
    }
    public int method_28(string name)
    {
        if (!Harmony.Enter(nameof(method_28), name)) return 0;
        return int_4 = Request(name);
    }
    public int method_27(string name)
    {
        if (!Harmony.Enter(nameof(method_27), name)) return 0;
        Harmony.Schedule(nameof(method_27), 1000, () => int_3 = Request(name));
        return int_3;
    }
    public void method_29(string name)
    {
        if (!Harmony.Enter(nameof(method_29), name) || int_3 == 0) return;
        if (FailEnd) throw new IOException("disconnected");
        int_3 = 0;
        if (name != null) Harmony.Schedule(nameof(method_29), 1500, () => Request(name));
    }
    public void method_31(int fade)
    {
        Calls.Add("stop" + fade);
        int_3 = int_4 = 0;
    }
}

class Check
{
    static readonly Class51 Mixer = Class51.class51_0;
    static readonly NativeMusic Music = new();

    static void Require(bool ok, string why)
    {
        if (!ok) throw new Exception(why);
    }
    static void Expect(params string[] expected)
    {
        Require(Mixer.Calls.SequenceEqual(expected), "expected " + string.Join(",", expected) +
            " got " + string.Join(",", Mixer.Calls));
        Mixer.Calls.Clear();
    }
    static MusicCue Frame(NativeScore host, bool checkpoint = false)
    {
        using var stream = new MemoryStream();
        using var writer = new BinaryWriter(stream);
        if (checkpoint) host.WriteCheckpoint(writer);
        else host.Write(writer);
        stream.Position = 0;
        var mirror = new NativeScore();
        mirror.Read(new BinaryReader(stream), checkpoint);
        return mirror.Cue;
    }

    static void Source()
    {
        Mixer.Available = false;
        ReplayClock.NativeSeat = false;
        NativeMusic.Install(new Harmony(), true);
        Mixer.method_28(null);
        var host = new NativeScore();
        Require(Frame(host) == Countdown1, "early request");
        for (byte i = 0; i < 4; ++i)
        {
            string variant = "123F"[i].ToString();
            Mixer.method_28("c" + variant);
            Require(Frame(host) == Countdown1 + i, "countdown variant");
            Mixer.method_29("E1");
            Require(Frame(host) == Countdown1 + i, "quiet update interrupted countdown");
            Mixer.method_27("B" + variant);
            Require(Frame(host) == Battle1 + i, "battle variant");
            Mixer.method_29("E" + variant);
            Mixer.method_29("E2");
            Require(Frame(host) == End1 + i, "ending variant overwritten");
        }
        Mixer.method_27(null);
        Require(Frame(host) == Battle1, "null battle");
        Mixer.method_29("BF");
        Require(Frame(host) == End1, "wrong category leaked into ending");
        Mixer.method_27("BF");
        Mixer.method_29(null);
        Require(Frame(host) == Ambient, "silent teardown should not invent an ending");
        Require(Harmony.Delay.Count == 0 && Mixer.int_3 == 0, "server replaced scheduler or produced a handle");
    }

    static void Desktop()
    {
        Music.Update(CountdownFinal, 10);
        Music.Update(CountdownFinal, 4100);
        Expect("CF");
        Require(!NativeAmbience.Quiet, "countdown must suppress background");
        Music.Update(BattleFinal, 4200);
        Music.Update(BattleFinal, 5199);
        Expect("stop1000");
        Music.Update(BattleFinal, 5200);
        Music.Update(BattleFinal, 9000);
        Expect("BF");
        Music.Update(EndFinal, 9100);
        Music.Update(EndFinal, 10599);
        Expect();
        Music.Update(EndFinal, 10600);
        Music.Update(EndFinal, 80000);
        Require(NativeAmbience.Quiet, "background after wave");
        Expect("EF");
        Music.Update(Countdown3, 81000);
        Music.Update(Ambient, 82000);
        Expect("C3", "stop1000");
    }

    static void Cancel()
    {
        Music.Update(Battle1, 0);
        Music.Update(Battle2, 500);
        Music.Update(Battle2, 1000);
        Expect("stop1000");
        Music.Update(Battle2, 1500);
        Music.Update(End2, 1600);
        Music.Update(Countdown2, 3099);
        Music.Update(Countdown2, 3100);
        Expect("B2", "C2");
        Require(DXHelper_Task.Delay == 0, "owned action escaped to wall timer");
        Mixer.method_27("outside");
        Require(DXHelper_Task.Delay == 1000, "unrelated action lost its original scheduler");
        Expect("outside");
    }

    static void Result()
    {
        int from = 0;
        foreach (var loop in new[] { Countdown2, Battle2 })
        {
            Music.Update(loop, from);
            Music.Update(loop, from + 1000);
            Expect(loop == Countdown2 ? "C2" : "B2");
            int before = NativeAmbience.Calls;
            Music.Update(loop, from + 1001, result: true);
            Music.Update(loop, from + 4900, result: true);
            Expect("stop1000");
            Require(NativeAmbience.Calls == before, "restarted background under result panel");
            from += 5000;
        }
        // A loss can arrive while the first requested loop is still delayed.
        Music.Update(Battle3, 10000);
        Music.Update(Battle3, 10999, result: true);
        Music.Update(Battle3, 12000, result: true);
        Expect("stop1000");
        Music.Update(BattleFinal, 13000);
        Music.Update(BattleFinal, 14000);
        Expect("BF");
        Music.Update(EndFinal, 14100, result: true);
        Music.Update(EndFinal, 15599, result: true);
        Expect();
        Music.Update(EndFinal, 15600, result: true);
        Music.Update(EndFinal, 30000, result: true);
        Expect("EF");
    }

    static void Return()
    {
        var host = new NativeScore();
        NativeScore.Observe(Battle3);
        Frame(host);
        var checkpoint = Frame(host, true);
        NativeScore.Observe(End3);
        var ended = Frame(host);
        var quiet = Frame(host, true);
        NativeMusic.Install(new Harmony(), false);
        Mixer.method_28("old");
        Mixer.method_27("old");
        Expect();
        Music.Update(checkpoint, 0);
        Music.Update(checkpoint, 1000);
        Expect("B3");
        Music.Update(quiet, 1200);
        Music.Update(ended, 1300);
        Music.Update(ended, 7000);
        Expect("stop1000");
    }

    static void Retry()
    {
        Mixer.Available = false;
        Music.Update(Countdown2, 0);
        Expect("C2");
        foreach (int due in new[] { 4000, 16000, 40000, 88000, 148000 })
        {
            Music.Update(Countdown2, due - 1);
            Expect();
            Music.Update(Countdown2, due);
            Expect("stop1000", "C2");
        }
        Mixer.Available = true;
        Music.Update(Battle1, 148001);
        Music.Update(Battle1, 149001);
        Music.Update(Battle1, 152001);
        Expect("stop1000", "B1");
        DXSoundSystem.Handles.Clear();
        Music.Update(Battle1, 156001);
        Music.Update(Battle1, 157001);
        Expect("stop1000", "B1");
    }

    static void Guard()
    {
        ReplayClock.TestSeat = true;
        NativeMusic.Install(new Harmony(), false);
        Music.Update(Battle1, 0);
        Require(Harmony.Prefix.Count == 0 && Harmony.Delay.Count == 0, "patched headless client");
        ReplayClock.TestSeat = false;
        NativeMusic.Install(new Harmony(), false);
        ReplayClock.NativeSeat = false;
        Music.Update(Countdown1, 1);
        ReplayClock.NativeSeat = true;
        Driver.InTick = true;
        Music.Update(Countdown1, 2);
        Driver.InTick = false;
        SimContext.InSim = true;
        Music.Update(Countdown1, 3);
        SimContext.InSim = false;
        Require(NativeAmbience.Calls == 0, "updated background outside the desktop");
        Class51.class51_0 = null;
        Music.Update(Countdown1, 4);
        Class51.class51_0 = Mixer;
        Expect();
        Music.Update(Countdown1, 5);
        Expect();
        Music.Update(Countdown1, 1004);
        Expect("C1");
    }

    static void Main(string[] args)
    {
        string mode = args[0];
        if (mode == "source") Source();
        else if (mode == "guard") Guard();
        else if (mode == "return") Return();
        else
        {
            GClass149.Missing = mode == "missing";
            Harmony.Changed = mode == "changed";
            NativeMusic.Install(new Harmony(), false);
            if (mode == "desktop") Desktop();
            else if (mode == "cancel") Cancel();
            else if (mode == "result") Result();
            else if (mode == "retry") Retry();
            else if (mode == "late")
            {
                Mixer.Available = false;
                Music.Update(Battle2, 0);
                Music.Update(Battle2, 21000);
                Music.Update(Battle2, 23999);
                Expect("B2");
                Music.Update(Battle2, 24000);
                Expect("stop1000");
                Mixer.Available = true;
                Music.Update(Battle2, 25000);
                Music.Update(Battle2, 36000);
                Expect("B2");
            }
            else if (mode == "fade")
            {
                Music.Update(Battle3, 0);
                Music.Update(Battle3, 1000);
                Expect("B3");
                Mixer.FailEnd = true;
                Music.Update(End3, 1500);
                Music.Update(End3, 4499);
                Expect();
                Require(Mixer.int_3 != 0 && Log.Warnings == 1, "expected failed fade");
                Music.Update(End3, 4500);
                Music.Update(End3, 80000);
                Require(Mixer.int_3 == 0, "loop still active");
                Expect("stop1000");
                return;
            }
            else if (mode == "missing" || mode == "changed")
            {
                Music.Update(Countdown1, 0);
                Mixer.method_27("fallback");
                Expect("fallback");
                Require(Log.Warnings == 1 && DXHelper_Task.Delay == 1000, "unavailable hook changed game behavior");
                return;
            }
            else throw new ArgumentException(mode);
        }
        Require(Log.Warnings == 0, "unexpected music warning");
    }
}
'''
