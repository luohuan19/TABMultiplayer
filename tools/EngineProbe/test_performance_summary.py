"""Local only. Exercise the real launcher parser and focused render histogram."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless


HERE = Path(__file__).resolve().parent


class PerformanceTest(TestCase):
    def test_copy_remains_available_and_requires_confirmation(self):
        launcher = (HERE / 'JoinRoom.cs').read_text(encoding='utf-8')
        self.assertIn('<Compile Include="PerformanceSummary.cs"', (HERE / 'JoinRoom.csproj').read_text())
        self.assertIn('Controls.Add(menu);', launcher)
        self.assertIn('copy.Click += CopyPerformance;', launcher)
        self.assertNotIn('fields.Controls.Add(menu', launcher)
        handler = launcher[launcher.index('async void CopyPerformance('):launcher.index('void Wide(Control control)')]
        self.assertIn('PerformanceSummary.Latest(since)', handler)
        self.assertLess(handler.index('MessageBoxButtons.OKCancel'), handler.index('Clipboard.SetText(text'))
        self.assertNotIn('error.Message', handler)
        self.assertIn('launchUtc = DateTime.UtcNow', launcher)
        reader = (HERE / 'PerformanceSummary.cs').read_text(encoding='utf-8')
        for forbidden in ('AllDirectories', 'File.ReadAll', 'File.ReadLines', 'System.Net', 'Process.Start'):
            self.assertNotIn(forbidden, reader)

    def test_peak_uses_the_same_window_as_the_display(self):
        desktop = (HERE / 'DesktopSeat.cs').read_text()
        report = desktop[desktop.index('void MeasureDisplay('):desktop.index('bool SeatRunning')]
        self.assertEqual(report.count('seat.TakeReceiveGap()'), 1)
        self.assertEqual(report.count('seat.TakeRttPeak()'), 1)
        self.assertIn('SeatStats.NetworkWindow(seat.TakeRttPeak(), receiveGap, sampleQueue)', report)
        self.assertIn('maxQueue={sampleQueue}', report)
        self.assertIn('maxReceiveGapMs={receiveGap:F1}', report)
        self.assertIn('SeatStats.ViewAverages() + network', report)

    @skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_latest_live_log_and_privacy(self):
        with TemporaryDirectory() as folder:
            root = Path(folder)
            (root / 'Program.cs').write_text(program(root), encoding='utf-8')
            for name in ('PerformanceSummary.cs', 'FrozenStats.cs', 'SeatFrameStats.cs'):
                shutil.copyfile(HERE / name, root / name)
            (root / 'Tests.csproj').write_text(
                '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
                '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
            subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=root, check=True, timeout=90)


def program(root):
    return HARNESS.replace('/* path */', str(root).replace('"', '""'))


HARNESS = r'''
using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using TABMP.MP;

class Program {
    const string Local = @"/* path */";
    static readonly string Root = Path.Combine(Local, "TABMP", "probe");
    const string Secret = "Private-Alice";
    const string Hash = "DEAD1234CAFE5678";
    const string Display = "SEAT DISPLAY fps=49,2 tps=30,0 smoothFrames=100 maxQueue=4 maxFrameMs=78,9 " +
        "over50ms=3 maxReceiveGapMs=81,0 rttMs=42,1 fpsLimit=0 focus=off user=Private-Alice";
    const string Ready = "NATIVE READY authorityTick=0 authorityHash=DEAD1234CAFE5678 localTicks=0";
    const string Prefix = "13:21:06.101 [INF] [T1] ";
    static string Row(string line) => Prefix + line + "\r\n";
    static string Mirror(int tick, double work) =>
        $"NATIVE MIRROR ticks={tick} rows=9419 hash={Hash} colony={Hash} grid={Hash} updates=8 " +
        $"created=3 removed=4 poses=9 bytes=2222222 maxBytes=1234 workMs={work:F1} positionsMs=1.1";
    static string Log(int id, string data) {
        string folder = Path.Combine(Root, id.ToString("x32"), "mod", "logs");
        Directory.CreateDirectory(folder);
        string file = Path.Combine(folder, "TABMP_replay_woven_seat4.log");
        File.WriteAllText(file, data, new UTF8Encoding(true));
        File.SetLastWriteTimeUtc(file, DateTime.UtcNow.Date.AddMinutes(id - 1000));
        return file;
    }
    static void Check(bool v) { if (!v) throw new Exception("Unexpected summary"); }
    static string Read() {
        string s = PerformanceSummary.Latest(Local, DateTime.MinValue);
        foreach (string forbidden in new[]{Secret, Hash, Local, "slot=", "seat4", "through=", "12345678", "12299", "2222222"})
            Check(!s.Contains(forbidden));
        return s;
    }
    static void Missing(DateTime since = default) {
        try { PerformanceSummary.Latest(Local, since); throw new Exception("Expected no summary"); }
        catch (PerformanceSummary.NoData e) { Check(!e.Message.Contains(Secret) && !e.Message.Contains(Local)); }
    }
    static void NetworkWindows() {
        var stats = new SeatFrameStats();
        Check(stats.NetworkWindow(-1, 0, 0) == " rttPeakMs=-1.0");
        var spike = stats.NetworkWindow(982.3, 456.7, 15);
        Check(spike == " rttPeakMs=982.3 sessionRttPeak=982.3/456.7/15");
        stats.ResetWindow();
        var latest = stats.NetworkWindow(42.1, 81, 4);
        Check(latest == " rttPeakMs=42.1 sessionRttPeak=982.3/456.7/15");
        Check(stats.NetworkWindow(-1, 900, 45) == " rttPeakMs=-1.0 sessionRttPeak=982.3/456.7/15");
        // Older lines can fall out of the bounded tail. Never splice the
        // latest queue or receive gap into the session high-water mark.
        Log(8, Row(Display + spike) + new string('x', 140000) + "\n" + Row(Ready) + Row(Display + latest));
        string result = Read();
        Check(result.Contains("本次主机 RTT 峰值 982.3 ms") &&
              result.Contains("同一采样时段最大收包间隔 456.7 ms，最大消息积压 15 帧") &&
              result.Contains("最新主机 RTT 42.1 ms"));
        var next = stats.NetworkWindow(1000, 222.1, 8);
        Log(8, Row(Ready) + Row(Display + next.Replace('.', ',')));
        Check(Read().Contains("峰值 1000.0 ms") && Read().Contains("间隔 222.1 ms，最大消息积压 8 帧"));
        foreach (string invalid in new[] { "", next.Replace("222.1", Secret), next.Replace("222.1", "NaN"),
            next.Replace("1000.0", "12345678.0"), next.Replace("/8", "/-1"), next + Secret }) {
            Log(8, Row(Ready) + Row(Display + invalid));
            Check(!Read().Contains("RTT 峰值") && Read().Contains("最新主机 RTT 42.1 ms"));
        }
    }
    static void ForegroundWindows(string render) {
        var stats = new SeatFrameStats();
        stats.NativeDrawn(true, false);
        double now = 0;
        stats.Begin(now, 1, 2);
        string Sample(int fps, double tps, double rtt, bool interrupted = false) {
            stats.ResetWindow();
            long ms = Stopwatch.Frequency / 1000;
            for (int i = 0; i < fps * 2; ++i) {
                if (i == 0) {
                    stats.Took(8);
                    stats.NativeApplied(50 * ms, 75 * ms, 25 * ms, 28, 200);
                    stats.Took(1);
                    stats.NativeApplied(5 * ms, 8 * ms, 9 * ms, 6, 55);
                }
                stats.NativeDrawn(true, interrupted && i == fps);
                stats.Begin(now += 1000.0 / fps, 1, i == 0 ? 7 : 0);
            }
            string data = $"SEAT DISPLAY fps={(double)fps:F1} tps={tps:F1} smoothFrames=0 maxQueue=7 " +
                $"maxFrameMs={stats.Peak.Gap:F1} over50ms={stats.Over50} maxReceiveGapMs=75,2 rttMs={rtt:F1} " +
                stats.ViewAverages() + stats.NativeWindow(fps, tps, rtt, 90, true);
            if (stats.Peak.Gap > 33) data += " " + stats.Peak.Detail();
            Check(data.Length < 4096);
            return data;
        }
        var early = Sample(70, 30, -1);
        Log(9, Row(render) + Row(early));
        Check(Read().Contains("主机 RTT 测量中，指令 9 条"));
        Check(!Read().Contains("应用云端回执"));
        string replies = " orderReplyMs=128/152.1/230.5/246.9/25.0";
        Log(9, Row(render) + Row(early + replies + " user=" + Secret));
        Check(Read().Contains("最近 128 条，含拒绝") &&
              Read().Contains("平均 152.1 ms，P95 230.5 ms，最长 246.9 ms，其中收包后本机平均耗时 25.0 ms"));
        foreach (string invalid in new[] { replies.Replace("128", "129"), replies.Replace("128", "0"),
            replies.Replace("152.1", Secret), replies.Replace("25.0", "NaN"), replies + Secret }) {
            Log(9, Row(render) + Row(early + replies) + Row(early + invalid));
            Check(!Read().Contains("应用云端回执"));
        }
        var low = Sample(50, 29.9, 41.7);
        var fast = Sample(80, 30, 12.2);
        var inactive = Sample(20, 30, 120, true);
        var stalled = Sample(10, 0, 55.8);
        Check(low.Contains("nativeActive=1") && low.Contains("nativePoseAvgMs=0.55") &&
              inactive.Contains("nativeActive=0") && stalled.Contains("nativeActive=0"));
        // The slowest still-active window was rotated out of the 128 KiB tail.
        Log(10, Row(low) + Row(fast) + new string('x', 140000) + "\n" + Row(render) +
            Row(inactive) + Row(stalled + " player=" + Secret));
        var result = Read();
        foreach (var expected in new[] { "前台帧率最低", "上限 90 FPS，插值开", "50.0 FPS，29.9 TPS，主机 RTT 41.7 ms",
            "持续 2.00 秒，100 个帧间隔，中位数 20.0 ms", "最近采样 2.00 秒",
            "指令 9 条", "P95 20.0 ms，P99 20.0 ms", "位置解码 0.55，实体 0.83，地图等 0.34",
            "积压 7 帧，单帧更新 2 次，实体变更 34 条，插值实体 200 个", "10.0 FPS", "可能在暂停" })
            Check(result.Contains(expected));
        foreach (var broken in new[] {
            low.Replace("fgLow=50.0", "fgLow=NaN"),
            low.Replace("fgWindow=2000.0", "fgWindow=" + Secret),
            low.Replace("fgWindow=2000.0/100", "fgWindow=2000.0/0"),
            low.Replace("fgWindow=2000.0/100/20.0", "fgWindow=2000.0/100/NaN"),
            low.Replace("fgRead=0.55", "fgRead=12345678"),
            low.Replace("fgWork=", "fgWork=" + Secret),
            low.Replace("fgLoad=", "fgLoad=99999999"),
            low + "garbage"
        }) {
            Log(11, Row(render) + Row(broken));
            Check(!Read().Contains("前台帧率最低"));
        }
        // Keep reading older logs without inventing a two-second duration.
        var legacy = low.Replace(" fgWindow=2000.0/100/20.0", "").Replace(" nativeWindowMs=2000.0", "");
        Log(11, Row(render) + Row(legacy));
        Check(Read().Contains("前台帧率最低") && !Read().Contains("中位数") && !Read().Contains("约 2 秒"));
        // Reproduce one very long foreground frame, then a new regular
        // sample. The duration must travel with its own window.
        stats.ResetWindow();
        stats.Took(0);
        stats.NativeDrawn(true, false);
        stats.Begin(now += 36090.9, 2, 1);
        var spike = stats.NativeWindow(1000 / 36090.9, 1000 / 36090.9, -1, 90, true);
        Check(spike.Contains("fgWindow=36090.9/1/36090.9"));
        var recovered = Sample(80, 30, 35);
        Log(11, Row(render) + Row(recovered));
        var summary = Read();
        Check(summary.Contains("持续 36.09 秒，1 个帧间隔，中位数 36090.9 ms") &&
              summary.Contains("<0.1 FPS，<0.1 TPS") && summary.Contains("最近采样 2.00 秒"));
        Log(11, Row(low));
        Missing(DateTime.UtcNow.Date.AddMinutes(11 - 1000));
        stats.Stop();
    }
    static void Main() {
        var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
        culture.NumberFormat.NumberDecimalSeparator = ",";
        CultureInfo.CurrentCulture = culture;
        Missing();
        Log(1, Row(Display) + Row("chat " + Ready));
        Missing();
        var focused = new FrozenStats();
        focused.Frame(0, true);
        for (int i=1; i<=100; i++) focused.Frame(i * 12.5, true);
        focused.Frame(3000, false);
        focused.Frame(4000, true);
        string render = "NATIVE RENDER players=5 through=12299 " + focused.Report();
        string actual = Log(2, Row(Ready) + Row(Mirror(12000, 1100) + " prefetched=20 inline=4 decodeMs=12,0") + Row(Display) +
            Row(Mirror(12300, 1700) + " prefetched=318 inline=6 decodeMs=161.0") +
            Row("NATIVE SPAWN count=2 totalMs=9.10 peakMs=8,05 tick=12299 model=" + Secret + " createMs=1.25 attachMs=6,25 bindMs=0.55") +
            Row("EDGE REPAIR notices=301 recoveredBytes=12800") +
            Row("EDGE REPAIR notices=302 recoveredBytes=2 " + Secret) +
            Row(render) + Row("chat " + render.Replace("players=5", "players=1")) +
            Row(Secret + " password=12345678 C:\\Users\\Private-Alice"));
        // More recent v3, nested backup, wrong file type, or hyperlink.
        string old = Log(3, Row(Display));
        File.WriteAllText(old.Replace(".log", ".prev.log"), Row(Ready));
        File.WriteAllText(old.Replace("seat4","seat9"), Row(Ready));
        Directory.CreateDirectory(Path.Combine(Root, "archive", "mod", "logs"));
        File.WriteAllText(Path.Combine(Root, "archive", "mod", "logs", Path.GetFileName(old)), Row(Ready));
        if (!OperatingSystem.IsWindows()) {
            string link = Log(4, "");
            File.Delete(link);
            File.CreateSymbolicLink(link, old.Replace(".log", ".prev.log"));
            Directory.CreateSymbolicLink(Path.Combine(Root, 5.ToString("x32")), Path.Combine(Root, "archive"));
        }
        string summary = Read();
        Check(summary.Contains("补传提前收到 12.5 KiB"));
        foreach (string sample in new[]{"5 人", "100 个帧间隔", "平均 80.0 FPS", "P95 12.5 ms", "P99 12.5 ms",
            "49.2 FPS", "30.0 TPS", "42.1 ms", "最长帧检测到失焦", "9419 行", "300 次更新平均耗时 2.00 ms",
            "后台预解码 298 次，平均 0.50 ms，主线程追帧解码 2 次", "新增 2 个实体，最慢一次 8.05 ms",
            "创建 1.25 ms，挂载 6.25 ms，绑定 0.55 ms"})
            Check(summary.Contains(sample));
        Missing(DateTime.UtcNow); // starting the game must not select a previous session
        using (var open = new FileStream(actual, FileMode.Append, FileAccess.Write, FileShare.ReadWrite)) {
            byte[] fragment = Encoding.UTF8.GetBytes(Prefix + render.Replace("players=5", "players=6"));
            open.Write(fragment, 0, fragment.Length);
            open.Flush();
            Check(Read() == summary);
        }
        File.SetLastWriteTimeUtc(actual, DateTime.UtcNow.Date.AddMinutes(-998));
        string tooLong = new string('x', 8192);
        Log(6, Row(render) + new string('x', 200000) + "\n" + Row(Ready) +
            Row(Display + tooLong) + Row(Display.Replace("49,2","NaN")) +
            Row(render.Replace("players=5","players=12345678")));
        Missing(); // no backfill from the truncated head or an older v4 game
        var paused = new FrozenStats();
        paused.Frame(0, false);
        paused.Frame(2000, false);
        Log(7, Row("NATIVE RENDER players=3 through=0 " + paused.Report()) +
            Row(Display.Replace("30,0", "0,0").Replace("42,1", "-1,0")) + Row(Mirror(12300, 1700)));
        summary = Read();
        Check(summary.Contains("3 人") && summary.Contains("暂缺有效聚焦") && !summary.Contains("P95") &&
              summary.Contains("RTT 测量中") && summary.Contains("可能在暂停") && !summary.Contains("平均耗时"));
        Log(8, Row(render));
        Check(Read().Contains("暂无最近窗口"));
        foreach (string broken in new[]{"", " prefetched=30 inline=1 decodeMs=10.0",
            " prefetched=30 inline=2 decodeMs=1.0", " prefetched=30 inline=2 decodeMs=NaN"}) {
            Log(8, Row(Mirror(100, 150) + " prefetched=10 inline=2 decodeMs=5.0") +
                Row(Mirror(120, 200) + broken));
            Check(!Read().Contains("后台预解码"));
        }
        NetworkWindows();
        ForegroundWindows(render);
        for (int i=9; i<=24; i++) Log(i, Row(Display));
        Missing(); // 16 live log candidates max
        Console.WriteLine("PASS bounded native desktop report, focus and privacy");
    }
}
'''
