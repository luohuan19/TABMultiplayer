"""Persistent native countdowns and original minimap indicators."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class NativeWarningTests(TestCase):
    def test_warning_bindings(self):
        for suffix in ('', '.steam'):
            path = HERE.parents[1] / f'mod/TABMP.LS2/TABMP.namemap{suffix}.tsv'
            members = {row.split('\t')[1] for row in path.read_text().splitlines()
                       if row.startswith(('F\t', 'M\t', 'T\t'))}
            for name, fields in {
                'Class54': ['zxlevelEvent_0'],
                'ZX.ZXLevelState': ['list_6', 'dxconcurrentList_0'],
                'ZX.GameSystems.ZXLevelEvent': ['bool_3', 'int_0', 'int_1', 'int_8', 'int_9', 'method_13',
                                               'list_0', 'list_1', 'string_2'],
                'ZX.ZXMiniMapIndicator': ['point_0', 'string_0', 'string_1'],
                'ZX.ZXMiniMapIndicatorInfectedSwarn': ['.ctor'],
                'ZX.ZXMiniMapIndicatorInfo': ['.ctor', 'int_0', 'ulong_0'],
            }.items():
                self.assertIn(name, members)
                for field in fields:
                    self.assertIn(f'{name}::{field}', members, path.name)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_clocks_indicators_checkpoint(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / 'NativeWarnings.cs', root / 'NativeWarnings.cs')
            shutil.copyfile(HERE / 'NativeNoticeText.cs', root / 'NativeNoticeText.cs')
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
using TABMP;
using TABMP.Game;
using TABMP.MP;

namespace HarmonyLib
{
    class HarmonyMethod
    {
        public MethodInfo Method;
        public HarmonyMethod(Type type, string name) =>
            Method = type.GetMethod(name, BindingFlags.Static | BindingFlags.NonPublic);
    }
    class Harmony
    {
        public MethodInfo Before, After;
        public void Patch(MethodInfo m, HarmonyMethod prefix = null, HarmonyMethod postfix = null)
        {
            if (m.Name != "method_13") throw new Exception("unsafe hook");
            if (prefix != null) Before = prefix.Method;
            if (postfix != null) After = postfix.Method;
        }
    }
}

namespace DXVision
{
    class DXConcurrentList<T> : List<T> {}
    class DXProject
    {
        public static DXProject Current = new();
        public object ImageGalleryFromID(ulong id) =>
            id == 11 ? this : id == 12 ? null : throw new KeyNotFoundException();
    }
}

namespace TABMP
{
    static class Log { public static void Info(string text) {} }
    static class ReplayClock { public static bool NativeSeat; }
}

namespace TABMP.Game
{
    class Strings
    {
        public static string dxlanguageType_0 = "CHS";
        public static Strings dxtable_0 = new();
        public Dictionary<string,int> Cols { get; } = new() { ["ID"] = 0, ["Text_EN"] = 1, ["Text_CHS"] = 5 };
        public Dictionary<string,string[]> Rows { get; } = new() {
            ["swarm"] = new[] { "swarm", "Incoming swarm!", "", "", "", "尸潮来袭！" },
            ["direction"] = new[] { "direction", "North", "", "", "", "北方" },
            ["name"] = new[] { "name", "Warning!", "", "", "", "警告！" },
            ["bad"] = new[] { "bad", "Invalid", "", "", "", "bad\u202e" }
        };
    }
    class Event
    {
        public int int_0, int_1 = 72, int_8, int_9 = 100;
        public bool bool_3 = true;
        public string Script = "local";
        public static int Formats, Scripts, Rolls, Notifications;
        public static Event Formatted;
        public List<string> list_1;
        public List<Generator> list_0;
        public string string_2, StockText = "尸潮来袭";
        public string method_13()
        {
            Formats++;
            Formatted = this;
            if (!string.IsNullOrEmpty(string_2)) { Scripts++; throw new Exception("script"); }
            if (list_0 == null && list_1 == null) { Rolls++; throw new Exception("random generator"); }
            list_0 ??= new[] { "北方", "西方" }.Where(list_1.Contains).Select(n => new Generator(n)).ToList();
            if (StockText == null) throw new FormatException();
            return StockText + string.Concat(list_0.Select(g => " " + g.Name));
        }
        public record Generator(string Name);
        public void method_9() { Notifications++; throw new Exception("duplicate notification"); }
        public void method_10() => throw new Exception("duplicate swarm");
    }
    class Marker
    {
        public Point point_0;
        public string string_0, string_1;
        public void vmethod_0() => throw new Exception("simulation");
    }
    class Swarm : Marker { public int Units = 0; }
    class Info : Marker { public ulong ulong_0; public int int_0; }
    class Level
    {
        public List<Event> list_6 = new() { new() { bool_3 = false }, new(), new() { int_9 = 120 } };
        public DXConcurrentList<Marker> dxconcurrentList_0 = new();
        public Event zxlevelEvent_0;
        public Event Soon => list_6[1];
    }
    static class Hud
    {
        public static Level State;
        public static Level LevelState() => State;
        public static Level Current() => State;
    }
    static class G
    {
        public static Type T(string name) => name switch
        {
            "Class39" => typeof(Strings),
            "ZX.GameSystems.ZXLevelEvent" => typeof(Event),
            "ZX.ZXLevelState" or "Class54" => typeof(Level),
            "ZX.ZXMiniMapIndicator" => typeof(Marker),
            "ZX.ZXMiniMapIndicatorInfectedSwarn" => typeof(Swarm),
            "ZX.ZXMiniMapIndicatorInfo" => typeof(Info),
            _ => throw new Exception(name)
        };
        public static FieldInfo F(string name) => T(name.Split("::")[0]).GetField(name.Split("::")[1]);
        public static MethodInfo M(string name) => T(name.Split("::")[0]).GetMethod(name.Split("::")[1]);
    }
}

class Program
{
    static Harmony hooks = new();
    static void Check(bool value, string reason)
    {
        if (!value) throw new Exception(reason);
    }
    static void Invalid(Action test)
    {
        try { test(); }
        catch (InvalidDataException) { return; }
        catch (EndOfStreamException) { return; }
        throw new Exception("accepted malformed data");
    }
    static NativeWarnings New(Level level)
    {
        Hud.State = level;
        return new NativeWarnings();
    }
    static byte[] Packet(Action<BinaryWriter> produce)
    {
        using var ms = new MemoryStream();
        using var w = new BinaryWriter(ms);
        produce(w);
        return ms.ToArray();
    }
    static void Apply(Level level, NativeWarnings target, byte[] data, long tick)
    {
        Hud.State = level;
        using var r = new BinaryReader(new MemoryStream(data));
        target.Read(r, tick);
        Check(r.BaseStream.Position == data.Length, "trailing data");
    }
    static string Tooltip(Event e)
    {
        object[] args = { e, "unchanged" };
        bool call = (bool)hooks.Before.Invoke(null, args);
        return call ? null : (string)args[1];
    }
    static void Import(List<string> ids, List<Event.Generator> cache, string expected,
                       string message = null, string observed = null, string stock = "尸潮来袭")
    {
        var source = new Level();
        var original = source.Soon;
        source.zxlevelEvent_0 = original;
        original.int_0 = 1;
        original.int_8 = 2;
        original.string_2 = message;
        original.list_0 = cache;
        original.list_1 = ids;
        original.StockText = stock;
        var idsBefore = ids?.ToArray();
        var cacheBefore = cache?.ToArray();
        if (observed != null) hooks.After.Invoke(null, new object[] { original, observed });
        int formats = Event.Formats;
        var server = New(source);
        byte[] Write(int tick)
        {
            Hud.State = source;
            return Packet(w => server.Write(w, tick));
        }
        var start = Write(0);
        int expectedCalls = string.IsNullOrEmpty(message) && observed == null ? 1 : 0;
        Check(Event.Formats - formats == expectedCalls, "formatted saved notification unexpectedly");
        if (expectedCalls != 0)
            Check(Event.Formatted != original && (ids == null || Event.Formatted.list_1 != ids) &&
                (cache == null || Event.Formatted.list_0 != cache), "formatter shared mutable state");
        Check(original.list_1 == ids && original.list_0 == cache &&
            (ids == null || ids.SequenceEqual(idsBefore)) && (cache == null || cache.SequenceEqual(cacheBefore)) &&
            original.int_0 == 1 && original.int_8 == 2, "live generator selection or occurrence mutated");
        var local = new Level();
        local.Soon.string_2 = "must not evaluate locally";
        var seat = New(local);
        Apply(local, seat, start, 0);
        Check(local.zxlevelEvent_0 == local.Soon && Tooltip(local.Soon) == expected, "saved countdown text");
        for (int tick = 1; tick <= 4; tick++)
        {
            var delta = Write(tick);
            Check(delta.SequenceEqual(new byte[] { 0 }), "repeated saved announcement");
            Apply(local, seat, delta, tick);
        }
        var checkpoint = Packet(w => server.WriteCheckpoint(w, 4));
        Check(start.SequenceEqual(checkpoint), "caption lost on checkpoint");
        var late = new Level();
        var returning = New(late);
        Apply(late, returning, checkpoint, 4);
        Check(Tooltip(late.Soon) == expected, "rejoining a saved countdown");
        hooks.After.Invoke(null, new object[] { original, "更新后的原版提示" });
        var replacement = Write(5);
        Apply(local, seat, replacement, 5);
        Apply(late, returning, replacement, 5);
        Check(Tooltip(local.Soon) == "更新后的原版提示" && Tooltip(late.Soon) == Tooltip(local.Soon),
            "native title did not supersede restored title");
        source.zxlevelEvent_0 = null;
        original.int_0++;
        Apply(local, seat, Write(6), 6);
        Check(local.zxlevelEvent_0 == null && Tooltip(local.Soon) == null, "restored caption outlived wave");
        Check(Event.Formats - formats == expectedCalls && Event.Scripts == 0 && Event.Rolls == 0 &&
            Event.Notifications == 0, "formatter re-entered event logic");
    }
    static void CompareCountdown()
    {
        // Compare the same countdown after loading vs. after the original
        // notification, including the transition from text to a minimap pin.
        Level Active()
        {
            var level = new Level();
            level.list_6[0].bool_3 = true;
            level.list_6[0].int_9 = 1;
            level.zxlevelEvent_0 = level.Soon;
            level.Soon.list_1 = new() { "北方" };
            level.Soon.int_8 = 1;
            return level;
        }
        var live = Active();
        var saved = Active();
        var local = Active();
        var original = New(live);
        var resumed = New(saved);
        var seat = New(local);
        int calls = Event.Formats;
        hooks.After.Invoke(null, new object[] { live.Soon, "尸潮来袭 北方" });
        for (int tick = 0; tick <= 415; tick++)
        {
            if (tick == 415)
                foreach (var level in new[] { live, saved })
                {
                    level.Soon.int_0++;
                    level.zxlevelEvent_0 = null;
                    level.dxconcurrentList_0.Add(new Swarm { point_0 = new Point(-5, 10) });
                }
            Hud.State = live;
            var expected = Packet(w => original.Write(w, tick));
            Hud.State = saved;
            var got = Packet(w => resumed.Write(w, tick));
            Check(got.SequenceEqual(expected), "import changed warning bytes at tick " + tick);
            Apply(local, seat, got, tick);
            if (tick < 415)
                Check(local.zxlevelEvent_0 == local.Soon && Tooltip(local.Soon) == "尸潮来袭 北方" &&
                    local.dxconcurrentList_0.Count == 0, "active announcement");
        }
        Check(local.zxlevelEvent_0 == null && Tooltip(local.Soon) == null &&
            local.dxconcurrentList_0.Single() is Swarm && Event.Formats == calls + 1 &&
            Event.Scripts == 0 && Event.Rolls == 0 && Event.Notifications == 0, "end of countdown");
    }
    static void LocalizedWarnings()
    {
        var authority = new Level();
        var server = New(authority);
        authority.zxlevelEvent_0 = authority.Soon;
        authority.Soon.int_8++;
        hooks.After.Invoke(null, new object[] { authority.Soon, "Incoming swarm!\r\nNorth" });
        authority.dxconcurrentList_0.Add(new Swarm { string_1 = "Warning!", string_0 = "Incoming swarm!" });
        authority.dxconcurrentList_0.Add(new Info { ulong_0 = 11, string_1 = "Warning!", string_0 = "North" });
        authority.dxconcurrentList_0.Add(new Swarm { string_0 = "Invalid" });
        var first = Packet(w => server.Write(w, 0));
        var local = new Level();
        Apply(local, New(local), first, 0);
        var pins = local.dxconcurrentList_0;
        Check(Tooltip(local.Soon) == "尸潮来袭！\r\nNorth" &&
              pins[0].string_1 == "警告！" && pins[0].string_0 == "尸潮来袭！" &&
              pins[1].string_1 == "Warning!" && pins[1].string_0 == "North" &&
              pins[2].string_0 == "Invalid", "localized heading, original generator and custom labels");
        var checkpoint = Packet(w => server.WriteCheckpoint(w, 0));
        Check(first.SequenceEqual(checkpoint), "localized warning changed authority checkpoint");
        var scripted = new Level();
        scripted.Soon.string_2 = "custom expression";
        Apply(scripted, New(scripted), checkpoint, 0);
        Check(Tooltip(scripted.Soon) == "Incoming swarm!\r\nNorth" &&
              Event.Formats == 0 && Event.Scripts == 0 && Event.Rolls == 0, "scripted warning changed or replayed");
    }
    static void Main()
    {
        NativeWarnings.Install(hooks);
        ReplayClock.NativeSeat = true;
        NativeWarnings.Install(hooks);
        LocalizedWarnings();
        var source = new Level();
        var server = New(source);
        byte[] Write(long tick)
        {
            Hud.State = source;
            return Packet(w => server.Write(w, tick));
        }
        var local = new Level();
        local.dxconcurrentList_0.Add(new Marker());
        var seat = New(local);
        source.list_6[0].int_0 = 100;
        source.Soon.int_1 = 84;
        source.Soon.Script = "never copied";
        source.list_6[2].int_1 = 180;
        var initial = Write(0);
        Apply(local, seat, initial, 0);
        Check(local.Soon.int_1 == 84 && local.list_6[2].int_1 == 180 && local.Soon.Script == "local" &&
            local.list_6[0].int_0 == 0 && local.dxconcurrentList_0.Count == 0, "seeded events only");
        Check(Tooltip(local.Soon) == null, "inactive event intercepted");
        var idle = Write(1);
        Check(idle.SequenceEqual(new byte[] { 0 }), "idle delta");
        Apply(local, seat, idle, 1);
        source.Soon.int_8++;
        source.zxlevelEvent_0 = source.Soon;
        Apply(local, seat, Write(2), 2);
        Check(local.zxlevelEvent_0 == local.Soon && local.Soon.int_8 == 1 && Tooltip(local.Soon) == "",
            "active countdown before tooltip");
        hooks.After.Invoke(null, new object[] { source.Soon, "尸潮来自北方" });
        var arrow = new Swarm { point_0 = new Point(-5, 14), string_0 = "敌军", string_1 = "警告", Units = 999 };
        var info = new Info { point_0 = new Point(33, 77), ulong_0 = 11, int_0 = -20,
            string_0 = new string('道', 1200), string_1 = "提示" };
        var items = source.dxconcurrentList_0;
        items.Add(new Info { ulong_0 = 13 });
        items.Add(new Info { ulong_0 = 12 });
        items.Add(arrow);
        items.Add(info);
        items.Add(new Marker());
        var wave = Write(3);
        Apply(local, seat, wave, 3);
        var map = local.dxconcurrentList_0;
        Check(Tooltip(local.Soon) == "尸潮来自北方" && map.Count == 2 && map[0] is Swarm { Units: 0 } &&
            map[0].string_0 == "敌军" && map[0].string_1 == "警告" && map[0].point_0 == arrow.point_0 &&
            map[1] is Info { ulong_0: 11, int_0: -20 } && map[1].string_0 == "" &&
            map[1].string_1 == "提示", "known visuals only");
        var original = map[0];
        arrow.point_0 = new Point(50, 17);
        var delta = Write(4);
        Apply(local, seat, delta, 4);
        Check(delta[0] == 4 && delta.Length == 19 && map[0] == original &&
            map[0].point_0 == arrow.point_0 && map[1].point_0 == info.point_0, "movement preserves animation");

        // The source can already be ahead. A late join uses the published frame.
        source.zxlevelEvent_0 = null;
        source.Soon.int_0++;
        items.Clear();
        var saved = Packet(w => server.WriteCheckpoint(w, 4));
        var late = new Level();
        var back = New(late);
        Apply(late, back, saved, 4);
        Check(late.zxlevelEvent_0 == late.Soon && late.Soon.int_0 == 0 &&
            Tooltip(late.Soon) == "尸潮来自北方" && late.dxconcurrentList_0[0].point_0 == arrow.point_0,
            "rejoin active wave");
        var other = new Level();
        other.Soon.int_9++;
        Apply(other, New(other), saved, 4);
        Check(other.zxlevelEvent_0 == null && other.Soon.int_8 == 0, "unknown event");
        var end = Write(5);
        Apply(local, seat, end, 5);
        Apply(late, back, end, 5);
        Check(local.Soon.int_0 == 1 && late.Soon.int_0 == 1 && local.zxlevelEvent_0 == null &&
            Tooltip(local.Soon) == null && map.Count == 0 && late.dxconcurrentList_0.Count == 0,
            "wave completed");
        source.zxlevelEvent_0 = source.Soon;
        source.Soon.int_8++;
        Apply(local, seat, Write(6), 6);
        Check(Tooltip(local.Soon) == "", "previous occurrence caption reused");
        hooks.After.Invoke(null, new object[] { source.Soon, "a\u202eb" });
        map.Add(new Info { ulong_0 = 11 });
        var clean = Write(7);
        Apply(local, seat, clean, 7);
        Check(clean.Length == 1 && map.Count == 0, "unsafe caption or stale local marker");
        Invalid(() => Apply(local, seat, idle, 7));
        Invalid(() => Apply(local, seat, idle, 9));
        Invalid(() => Apply(local, seat, new byte[] { 6 }, 8));
        Invalid(() => Apply(local, seat, new byte[] { 4, 1, 0 }, 8));
        Invalid(() => Apply(local, seat, new byte[] { 1, 0, 0, 0, 0 }, 8));
        Invalid(() => Apply(local, seat, new byte[] { 2, 255, 255 }, 8));
        Invalid(() => Apply(local, seat, new byte[] { 1, 255, 255 }, 8));
        Invalid(() => Apply(local, seat, saved.Take(saved.Length - 1).ToArray(), 8));
        Invalid(() => Apply(local, New(local), idle, 2));
        Invalid(() => Apply(local, server, saved, 8));
        Invalid(() => Packet(w => server.WriteCheckpoint(w, 3)));
        Invalid(() => Packet(w => back.WriteCheckpoint(w, 5)));
        Invalid(() => Packet(w => seat.Write(w, 8)));
        Check(map.Count == 0 && local.Soon.int_0 == 1, "malformed packet altered the HUD");
        Check(Event.Formats == 0 && Event.Scripts == 0 && Event.Rolls == 0, "live notifications recomputed");
        Import(new() { "北方" }, null, "尸潮来袭 北方");
        Import(new() { "西方" }, new() { new("北方") }, "尸潮来袭 北方");
        Import(null, new() { new("西方") }, "尸潮来袭 西方");
        Import(null, null, "尸潮来袭");
        Import(new(), null, "尸潮来袭");
        Import(new() { "不存在" }, null, "尸潮来袭");
        Import(null, null, "事件倒计时", message: "expression");
        Import(null, null, "事件倒计时", message: " ");
        Import(null, null, "真实提示", observed: "真实提示");
        Import(null, null, "自定义提示", message: "expression", observed: "自定义提示");
        Import(null, null, "事件倒计时", stock: null);
        Import(null, null, "事件倒计时", stock: "unsafe\u202etext");
        Import(null, null, "事件倒计时", stock: new string('大', 1300));
        CompareCountdown();
    }
}
'''
