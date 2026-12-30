"""Local desktop presentation settings across the two fresh child processes."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent
FORM = (HERE.parents[1] / 'mod/TABMP.LS2.Launcher/TABMP.Launcher/MainForm.cs').read_text()
JOIN = (HERE / 'JoinRoom.cs').read_text()
HOST = (HERE / 'CloudHost.cs').read_text()


class NativePreferencesTests(TestCase):
    def test_native_new_join_return_and_display_only_compatibility(self):
        self.assertIn('HostAllowed => NativeRecall.Enabled && string.IsNullOrEmpty(hostAlias)', JOIN)
        self.assertIn('bool invitations = NativeRecall.Enabled && string.IsNullOrEmpty(hostAlias) && RoomInvite.Configured;', JOIN)
        self.assertIn('JoinRoom.CheckHostComponents();', HOST)
        new_room = HOST[HOST.index('async void StartRoom('):]
        self.assertLess(new_room.index('JoinRoom.CheckHostComponents();'), new_room.index('Remote(host, "new"'))
        self.assertLess(new_room.index('JoinRoom.CheckHostComponents();'), new_room.index('Remote(host, "upload"'))
        self.assertIn('if (RoomComponents(assembly))', JOIN)
        self.assertIn('assembly.GetType("TABMP.Sim.RouteHeap") != null', JOIN)
        self.assertIn('assembly.GetType("TABMP.Sim.Enhancers+Geometry") != null', JOIN)
        self.assertIn('assembly.GetType("TABMP.Sim.TilePhase+TileWrite") != null', JOIN)
        self.assertLess(JOIN.index('Assembly.ReflectionOnlyLoad(typeof(System.Drawing.Rectangle).Assembly.FullName)'),
                        JOIN.index('Assembly.ReflectionOnlyLoad(image)'))
        version = (HERE / 'NativeWorld.cs').read_text().split("const int Version = ", 1)[1].split(';', 1)[0]
        self.assertIn("version == " + version + ";", JOIN)
        self.assertIn('if (request.Rejoin) return Return(', JOIN)
        self.assertIn('return Launch(request, game, null, seat, modBytes, port, progress, report, previous);', JOIN)
        self.assertIn('Launch(request, game, archive, seat, modBytes, port, progress, report);', JOIN)
        self.assertIn('info.EnvironmentVariables["TABMP_NATIVE_ROOM"] = NativeRecall.Enabled ? "1" : "0";', JOIN)
        self.assertIn('if (request.Classic) info.EnvironmentVariables["TABMP_SEAT_CLASSIC"] = "1";', JOIN)
        self.assertIn('画面兼容模式', JOIN)
        self.assertIn('请全员使用同一修复包，原版房间仍用原安装包加入', JOIN)
        for key in ('Ctrl+Shift+I', 'Ctrl+Shift+J', 'Ctrl+Shift+P', 'Shift+中键', '按住 ~', '空格'):
            self.assertIn(key, JOIN)

    def test_cloud_version_and_host_scripts(self):
        self.assertIn('AssemblyProduct("TABMP Cloud Room")', JOIN)
        self.assertIn('AssemblyVersion("4.4.11.0")', JOIN)
        self.assertIn('AssemblyFileVersion("4.4.11.0")', JOIN)
        self.assertIn('AssemblyInformationalVersion("4.4.11")', JOIN)
        self.assertIn('Text = "TABMP 云端房间 v4.4.11 · 联机版"', JOIN)
        self.assertIn('Text = "TABMP 云端开房 v4.4.11"', HOST)
        self.assertIn('TABMP v4.4.11 云端房间', (HERE / 'PerformanceSummary.cs').read_text())
        self.assertIn('version.ProductName == "TABMP Cloud Room" && version.FileMajorPart >= 4', FORM)
        self.assertIn('{Txt.CloudRoom} v{version.FileMajorPart}.{version.FileMinorPart}', FORM)
        self.assertIn('version.FileBuildPart > 0 ? $".{version.FileBuildPart}" : ""', FORM)
        orders = JOIN[JOIN.index('if (request.TestOrders)'):JOIN.index('using (var child = Process.Start(info))', JOIN.index('if (request.TestOrders)'))]
        self.assertIn('request.Headless && Environment.GetEnvironmentVariable("TABMP_SEAT_TEST_COMBAT") == "1"', orders)
        self.assertIn('info.EnvironmentVariables["TABMP_SEAT_TEST_COMBAT"] = "1";', orders)

        start = (HERE / 'cloud-host.sh').read_text()
        room = (HERE / 'try-room.sh').read_text()
        self.assertIn('bash tabmp-check/tools/cloud-host-v4411j.sh ', HOST)
        self.assertIn('bash tools/try-room-v4411j.sh ', start)
        self.assertIn('bash tools/cloud-host-v4411j.sh collect ', room)
        self.assertIn('pkg=tools/TABMP-catchup.7-room-v4411j.zip', room)
        for source in (HOST, start, room):
            self.assertNotIn('-v401.', source)
            self.assertNotIn('-v410.', source)
            self.assertNotIn('-v4411.', source)
            self.assertNotIn('-v4411w.', source)

    def test_credential_roles_and_native_paths(self):
        self.assertIn('env["TABMP_CLOUD_ROLE"] = settings.Hosting ? "host" : "join";', FORM)
        self.assertIn('password.Text = Setting("ROLE") == "host" ? Setting("PASSWORD") : "";', HOST)
        self.assertIn('guestPassword.Text = role == "join" ? secret : "";', JOIN)
        self.assertIn('guest.EnterHost(RoomTunnel.Alias(alias.Text.Trim()), room.Text, password.Text, returning, Report)', HOST)
        self.assertIn('Password = returning ? null : secret', JOIN)
        self.assertNotIn('Environment.SetEnvironmentVariable(', JOIN + HOST)
        self.assertNotIn('Application.ExecutablePath', HOST)
        self.assertIn('if (!checkOnly) RememberDisplay();', JOIN)
        self.assertIn('request.Player = player.Text;', JOIN)
        self.assertIn('if (DisplayChoices.Load(saved))', JOIN)
        self.assertLess(JOIN.index('RoomTunnel.CleanEnvironment(info);'), JOIN.index('CopyDisplayOptions(info, request);'))
        self.assertLess(JOIN.index('CopyDisplayOptions(info, request);'), JOIN.index('Process.Start(info)'))
        self.assertIn('runtime.Text = attached ?', HOST)
        self.assertIn('summary.Text = attached ?', HOST)
        self.assertIn('sourceLabel.Visible = source.Visible = setup && !fresh.Checked;', HOST)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_real_launcher_preference_round_trip(self):
        with TemporaryDirectory() as directory:
            root = Path(directory)
            shutil.copyfile(HERE / 'NativePreferences.cs', root / 'NativePreferences.cs')
            (root / 'Program.cs').write_text(program())
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


def program():
    cloud = FORM[FORM.index('internal static void CloudOptions('):FORM.index('/// <summary>Shows the host or join panel')]
    rates = JOIN[JOIN.index('static readonly int[] FpsOptions'):JOIN.index('static readonly string[] Files')]
    rates += JOIN[JOIN.index('static string Number('):JOIN.index('static string Duration(')]
    rates += JOIN[JOIN.index('static int FrameLimit('):JOIN.index('static int Integer(')]
    desktop = (HERE / 'DesktopSeat.cs').read_text()
    switch = desktop.split('Environment.GetEnvironmentVariable("TABMP_SEAT_FPS") ?? "0") switch', 1)[1].split('};', 1)[0]
    rates += 'static int DesktopRate(string raw) => raw switch' + switch + '};'
    components = JOIN[JOIN.index('static bool RoomComponents('):JOIN.index('static Guid ModVersion(')]
    choices = JOIN[JOIN.index('static class DisplayChoices'):JOIN.index('static string DesktopArguments(')]
    # Never read or write the test user's own desktop settings.
    assert choices.count('Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)') == 1
    choices = choices.replace('Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)', 'Test.Root')
    return (HARNESS.replace('/* cloud */', cloud).replace('/* choices */', choices)
            .replace('/* rates */', rates).replace('/* components */', components))


HARNESS = r'''
using System;
using System.IO;
using System.Linq;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using TABMP;
using TABMP.MP;

namespace TABMP.MP {
    static class NativeRecall { public static bool Enabled = true; }
}
namespace TABMP {
    static class ReplayClock { public static bool NativeSeat, TestSeat; }
    class Config {
        public string PlayerName, Password, Window, NewGameName, NewSeed, HostSave;
        public bool ShowMoveMarkers, ShowBuildMarkers, ShowGhosts, ShowPings, PingSound, ShowInfo, AutoDelay;
        public int PingSeconds, Monitor, Parallel, InputDelay, Players, NewTheme, ZombieSpread, ZombieTypes, ZombieExtras;
        public double MapScale;
    }
}

class Test {
    public static readonly string Root = Path.Combine(Path.GetTempPath(), "prefs-" + Guid.NewGuid().ToString("N"));
    /* rates */
    class Request {
        public Func<string, string> Read = Environment.GetEnvironmentVariable;
        public int? Fps;
        public string Player;
        public bool Compact, Classic, Performance, Headless;
    }
    internal class LauncherSettings {
        public bool Hosting, QuickStart, QuickNoResearch, MultiColony;
        public int NewDur, NewPop;
        public string HostGame;
    }
    static void ApplyPlay(Config c, LauncherSettings s) {
        c.PlayerName = "  玩家甲  ";
        c.ShowMoveMarkers = c.ShowGhosts = c.ShowInfo = true;
        c.ShowBuildMarkers = c.ShowPings = c.PingSound = false;
        c.PingSeconds = 18;
        c.Password = s.Hosting ? "my secret" : "guest secret";
        c.Parallel = 4;
        c.Players = 5;
    }
    /* cloud */
    /* choices */
    /* components */

    static void Check(bool ok) { if (!ok) throw new Exception("Desktop preference invariant"); }
    static void TestComponents() {
        foreach (string tag in new[] { null, "4.4.10", "4.4.11" })
        foreach (bool previous in new[] { true, false }) {
        var asm=AssemblyBuilder.DefineDynamicAssembly(new AssemblyName("RoomFixture"), AssemblyBuilderAccess.Run);
        var module=asm.DefineDynamicModule("RoomFixture");
        Check(!RoomComponents(asm));
        module.DefineType("TABMP.MP.SeatTicket").CreateType();
        Check(!RoomComponents(asm));
        module.DefineType("TABMP.MP.NativePacket").CreateType();
        Check(!RoomComponents(asm));
        module.DefineType("TABMP.MP.NativeRecall").CreateType();
        Check(!RoomComponents(asm));
        var world = module.DefineType("TABMP.MP.NativeWorld");
        var field = world.DefineField("Version", typeof(int), FieldAttributes.Assembly | FieldAttributes.Literal |
            FieldAttributes.Static | FieldAttributes.HasDefault);
        field.SetConstant(previous ? 0x48564154 : 0x49564154);
        if (tag != null) world.DefineField("CloudBuild", typeof(string), FieldAttributes.Assembly |
            FieldAttributes.Literal | FieldAttributes.Static | FieldAttributes.HasDefault).SetConstant(tag);
        world.CreateType();
        Check(!RoomComponents(asm));
        module.DefineType("TABMP.Sim.RouteHeap").CreateType();
        Check(!RoomComponents(asm));
        var enhancers = module.DefineType("TABMP.Sim.Enhancers");
        var geometry = enhancers.DefineNestedType("Geometry", TypeAttributes.NestedPrivate);
        enhancers.CreateType();
        geometry.CreateType();
        Check(!RoomComponents(asm));
        var phase = module.DefineType("TABMP.Sim.TilePhase");
        var write = phase.DefineNestedType("TileWrite", TypeAttributes.NestedAssembly);
        phase.CreateType();
        write.CreateType();
        Check(RoomComponents(asm) == (!previous && tag == "4.4.11"));
        }
    }
    static void TestTransfer() {
        var cloud = new ProcessStartInfo();
        cloud.EnvironmentVariables["TABMP_CLOUD_NOT_ALLOWED"] = "stale";
        cloud.EnvironmentVariables["TABMP_NATIVE_ROOM"] = "0";
        CloudOptions(cloud, new LauncherSettings {Hosting = false, HostGame = "load"}, null);
        Check(cloud.EnvironmentVariables["TABMP_NATIVE_ROOM"] == "1");
        Check(!cloud.EnvironmentVariables.ContainsKey("TABMP_CLOUD_NOT_ALLOWED"));
        Check(cloud.EnvironmentVariables["TABMP_CLOUD_ROLE"] == "join");
        Check(cloud.EnvironmentVariables["TABMP_CLOUD_PASSWORD"] == "guest secret");
        cloud.EnvironmentVariables["TABMP_NATIVE_ROOM"] = "0";
        CloudOptions(cloud, new LauncherSettings {Hosting = true, HostGame = "new"}, null);
        Check(cloud.EnvironmentVariables["TABMP_NATIVE_ROOM"] == "1");
        Check(cloud.EnvironmentVariables["TABMP_CLOUD_PASSWORD"] == "my secret");
        Check(cloud.EnvironmentVariables["TABMP_CLOUD_ROLE"] == "host");
        foreach (string key in cloud.EnvironmentVariables.Keys)
            if (key.StartsWith("TABMP_CLOUD_", StringComparison.OrdinalIgnoreCase))
                Environment.SetEnvironmentVariable(key.ToUpperInvariant(), cloud.EnvironmentVariables[key]);
        var seat = new ProcessStartInfo();
        seat.EnvironmentVariables.Clear();
        var request = new Request { Player=Environment.GetEnvironmentVariable("TABMP_CLOUD_PLAYER") };
        NativeRecall.Enabled=false;
        CopyDisplayOptions(seat, request);
        Check(seat.EnvironmentVariables.Count==0);
        NativeRecall.Enabled=true;
        request.Headless=true;
        CopyDisplayOptions(seat, request);
        Check(seat.EnvironmentVariables.Count==0);
        request.Headless=false;
        CopyDisplayOptions(seat, request);
        Check(seat.EnvironmentVariables.Count==8);
        foreach (string key in seat.EnvironmentVariables.Keys) {
            Check(!key.Contains("PASSWORD") && !key.Contains("THREADS"));
            Environment.SetEnvironmentVariable(key.ToUpperInvariant(),seat.EnvironmentVariables[key]);
        }
        var cfg=new Config { PlayerName="before", ShowBuildMarkers=true, ShowPings=true, PingSound=true, Parallel=2 };
        NativePreferences.Apply(cfg);
        Check(cfg.PlayerName=="before");
        ReplayClock.NativeSeat=ReplayClock.TestSeat=true;
        NativePreferences.Apply(cfg);
        Check(cfg.PlayerName=="before");
        ReplayClock.TestSeat=false;
        NativePreferences.Apply(cfg);
        Check(cfg.PlayerName=="玩家甲" && cfg.ShowMoveMarkers && cfg.ShowGhosts && cfg.ShowInfo);
        Check(!cfg.ShowBuildMarkers && !cfg.ShowPings && !cfg.PingSound && cfg.PingSeconds==18 && cfg.Parallel==2);
        foreach (string bad in new[]{"","0","31","-1","1.0"}) {
            Environment.SetEnvironmentVariable("TABMP_SEAT_PING_SECONDS",bad);
            Environment.SetEnvironmentVariable("TABMP_SEAT_SHOW_MOVE","2");
            NativePreferences.Apply(cfg);
            Check(cfg.PingSeconds==18 && cfg.ShowMoveMarkers);
        }
        foreach (var pair in new[] {("  | = \t\n", ""), (" 测\n试 |A= ", "测试 A"),
                                    (new string('a',23)+"😃x",new string('a',23)),
                                    (new string('a',22)+"😃x",new string('a',22)+"😃")}) {
            Environment.SetEnvironmentVariable("TABMP_SEAT_PLAYER",pair.Item1);
            NativePreferences.Apply(cfg);
            Check(cfg.PlayerName==pair.Item2);
        }
    }
    static void TestDisplay() {
        Check(!DisplayChoices.Load(new Request()));
        Check(!DisplayChoices.HostOriginFirst());
        Check(FpsOptions.SequenceEqual(new[] { 0, 60, 80, 90, 120 }));
        foreach (int fps in FpsOptions)
        foreach (int flags in Enumerable.Range(0,5)) {
            Check(FrameLimit(Number(fps)) == fps && DesktopRate(Number(fps)) == fps);
            var original = new Request { Fps=fps, Compact=(flags&1)!=0, Classic=(flags&2)!=0,
                                         Performance=flags==4, Player="do not persist" };
            Check(DisplayChoices.Save(original));
            var loaded = new Request();
            Check(DisplayChoices.Load(loaded));
            Check(loaded.Fps==fps && loaded.Compact==original.Compact && loaded.Classic==original.Classic &&
                  loaded.Performance==original.Performance && loaded.Player==null);
        }
        Check(!DisplayChoices.Save(new Request {Compact=true, Performance=true}));
        var file=Directory.GetFiles(Root,"*",SearchOption.AllDirectories).Single();
        Check(File.ReadAllBytes(file).SequenceEqual(new byte[]{4,120,4}));
        DisplayChoices.SaveHostRoute(true);
        Check(DisplayChoices.HostOriginFirst() && File.ReadAllBytes(file).SequenceEqual(new byte[]{4,120,4}));
        DisplayChoices.SaveHostRoute(false);
        Check(!DisplayChoices.HostOriginFirst() && DisplayChoices.Load(new Request()));
        foreach (byte[] bad in new[]{new byte[]{4}, new byte[]{4,31,0}, new byte[]{4,90,7}, new byte[]{3,90,0}}) {
            File.WriteAllBytes(file,bad);
            var before = new Request { Fps=60 };
            Check(!DisplayChoices.Load(before) && before.Fps==60);
        }
    }
    static void Main() {
        try { TestComponents(); TestTransfer(); TestDisplay(); }
        finally { if (Directory.Exists(Root)) Directory.Delete(Root,true); }
        Console.WriteLine("Native launcher preferences and fresh/return display choices passed");
    }
}
'''
