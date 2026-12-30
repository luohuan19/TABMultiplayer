"""Desktop workers, performance mode and launch defaults."""

from pathlib import Path
import re
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent
LAUNCHER = HERE.parents[1] / 'mod/TABMP.LS2.Launcher/TABMP.Launcher'


class DesktopThreads(TestCase):
    def setUp(self):
        source = (HERE / 'JoinRoom.cs').read_text(encoding='utf-8')
        self.source = source
        self.arguments = source[source.index('static string DesktopArguments('):source.index('static int Launch(')]
        self.assertIn('DesktopArguments(request) + " --instance seat"', source)

    def test_local_choices_match_launcher_and_keep_host_setting(self):
        form = (LAUNCHER / 'MainForm.cs').read_text(encoding='utf-8')
        choices = re.search(r'ThreadChoices = .*?\{([^}]+)\}', form).group(1)
        manual = [s.strip() for s in choices.split(',') if s.strip() != '0']
        self.assertIn('Number("THREADS", config.Parallel);', form)
        self.assertIn('env["TABMP_CLOUD_MODE"]', form)
        self.assertIn('"TABMP_CLOUD_THREADS"', self.arguments)
        self.assertEqual(re.findall(r'"(\d+)"', self.arguments.split('threads is ')[1]), manual)
        parser = (LAUNCHER / 'Program.cs').read_text(encoding='utf-8')
        self.assertRegex(parser, r'case "--threads":\s+int.TryParse\(next\(\), out config.Parallel\);\s+break;')

    def test_performance_mode_is_local_and_opt_in(self):
        self.assertIn('key == "--performance"', self.source)
        self.assertIn('Performance = options.ContainsKey("--performance")', self.source)
        self.assertIn('Performance = performance.Checked', self.source)
        self.assertIn('if (Performance && (Headless || Classic || CheckOnly || Compact))', self.source)
        self.assertIn('compact.Enabled = classic.Enabled = !performance.Checked', self.source)
        self.assertIn('performance.Enabled = !compact.Checked && !classic.Checked', self.source)
        self.assertIn('if (checkOnly) request.Performance = false;', self.source)
        self.assertIn('if (request.Performance) window = "1280x720";', self.arguments)
        launch = self.source[self.source.index('RoomTunnel.CleanEnvironment(info);'):self.source.index('Process.Start(info)')]
        self.assertIn('if (request.Performance) info.EnvironmentVariables["TABMP_SEAT_PERFORMANCE"] = "1";', launch)
        clock = (HERE / 'ReplayClock.cs').read_text()
        desktop = (HERE / 'DesktopSeat.cs').read_text()
        self.assertIn('PerformanceSeat = SmoothSeat && Environment.GetEnvironmentVariable("TABMP_SEAT_PERFORMANCE") == "1";', clock)
        self.assertIn('cfg.Smooth = ReplayClock.SmoothSeat && !ReplayClock.PerformanceSeat && !ReplayClock.NativeSeat;', desktop)
        self.assertIn('if (ReplayClock.SmoothSeat && checkedTick >= 0) CheckInterpolationKey();', desktop)
        self.assertIn('return ReplayClock.SmoothSeat ? displayClock.FrameBudget(', desktop)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_real_desktop_arguments_without_winforms(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            (root / 'Test.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            seat = (HERE / 'DesktopSeat.cs').read_text()
            toggle = seat[seat.index('void CheckInterpolationKey()'):seat.index('// Check before joining')]
            (root / 'Program.cs').write_text(HARNESS.replace('/* desktop */', self.arguments).replace('/* toggle */', toggle))
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


HARNESS = r'''
using System;
class Test {
    class Request { public Func<string, string> Read = Environment.GetEnvironmentVariable; public bool Headless, Compact, Performance; }
    /* desktop */
    bool interpolationKey, nativeSmooth;
    static class ReplayClock { public static bool NativeSeat; }
    long checkedTick = 12;
    double sampleAt = 500;
    int notices;
    void ShowNotice(string text, int time) { notices++; }
    class Camera { public bool Focused, Smooth; }
    Camera Cfg = new Camera();
    static class DXGame { public static Camera Current = new Camera(); }
    enum DXKeys { ControlKey, ShiftKey, J }
    static class Replay {
        public static bool held;
        public static bool IsRealKeyDown(DXKeys key) => held;
    }
    static class Log { public static void Info(string message) {} }
    /* toggle */
    void CheckToggle() {
        Replay.held = true;
        CheckInterpolationKey();
        if (Cfg.Smooth || sampleAt != 500) throw new Exception("Unfocused toggle");
        DXGame.Current.Focused = true;
        CheckInterpolationKey();
        CheckInterpolationKey();
        if (!Cfg.Smooth || sampleAt != -1 || notices != 1) throw new Exception("Held toggle");
        Replay.held = false;
        CheckInterpolationKey();
        Replay.held = true;
        CheckInterpolationKey();
        if (Cfg.Smooth || notices != 2 || checkedTick != 12) throw new Exception("Second toggle");
    }
    static void Main() {
        new Test().CheckToggle();
        Environment.SetEnvironmentVariable("TABMP_CLOUD_MODE", null);
        Environment.SetEnvironmentVariable("TABMP_CLOUD_WINDOW", null);
        Environment.SetEnvironmentVariable("TABMP_CLOUD_MONITOR", null);
        void Check(string threads, string expected) {
            Environment.SetEnvironmentVariable("TABMP_CLOUD_THREADS", threads);
            if (DesktopArguments(new Request()) != " --window 1280x720" + expected ||
                DesktopArguments(new Request { Performance = true }) != " --window 1280x720" + expected ||
                DesktopArguments(new Request { Compact = true }) != " --window 800x600" + expected ||
                DesktopArguments(new Request { Headless = true }) != " --window 800x600")
                throw new Exception("Unexpected arguments for " + threads);
        }
        Check("4", ""); // Standalone
        Environment.SetEnvironmentVariable("TABMP_CLOUD_MODE", "new");
        foreach (string n in new[] { "2", "3", "4", "6", "8" }) Check(n, " --threads " + n);
        foreach (string n in new[] { null, "0", "1", "5", "9", "03", "4 --profile" }) Check(n, "");
        Environment.SetEnvironmentVariable("TABMP_CLOUD_MODE", "load");
        Environment.SetEnvironmentVariable("TABMP_CLOUD_WINDOW", "game");
        Environment.SetEnvironmentVariable("TABMP_CLOUD_MONITOR", "2");
        Environment.SetEnvironmentVariable("TABMP_CLOUD_THREADS", "3");
        if (DesktopArguments(new Request()) != " --monitor 2 --threads 3") throw new Exception();
        foreach (string size in new[] { "game", "1600x900", "1920x1080" }) {
            Environment.SetEnvironmentVariable("TABMP_CLOUD_WINDOW", size);
            if (DesktopArguments(new Request { Performance = true }) != " --window 1280x720 --monitor 2 --threads 3")
                throw new Exception("Performance override failed for " + size);
        }
    }
}
'''
