"""End-to-end numeric evidence for a five-seat Windows acceptance run."""

from contextlib import redirect_stdout, redirect_stderr
from io import StringIO
from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
import unittest
from unittest.mock import patch

from five_seats import audit, main
from test_verify_native import D, state


HERE = Path(__file__).resolve().parent
SCRIPT = HERE / 'export_five.ps1'
RENDER = ('NATIVE RENDER players=5 through=599 frames=1201 focusedFrames=1201 unfocusedFrames=0 '
          'focusLosses=0 intervals=1200 elapsedMs=15000.0 focusedMs=15000.0 fps=80.00 '
          'p95FrameMs=12.5 p99FrameMs=12.5 over50ms=0 maxFrameMs=12.5')
EVENTS = ('NATIVE EVENTS tick=599 messages=2 alerts=24 effects=278 unavailable=0 droppedSounds=0 '
          'droppedNotices=0 positional=278 emptyGroups=0 mixerCalls=278 mixerAccepted=14 soundMissing=0 soundErrors=0')
PEAK = ' sessionRttPeak=59.2/88.6/4'
LOW = ' fgLow=61.0/28.5/54.0/0/1 fgWindow=2000.0/122/12.5 fgFrame=35.0/80.0/81.0/2'


def write(path, lines):
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_bytes((''.join('12:34:56.789 [INF] [T3] ' + x + '\r\n' for x in lines)).encode('utf-8-sig'))


def client(slot):
    return [f'SEAT OPENING local={D} restored={D}', f'NATIVE BEGIN source=False count=7025 rows={D}',
            f'SEAT READY slot={slot} players=5 start={D}', f'NATIVE READY authorityTick=0 authorityHash={D} localTicks=0',
            *(state('MIRROR', i) for i in (1, 300, 600)), EVENTS,
            state(f'COMPLETE slot={slot} localTicks=0', 600), 'SEAT RECONNECT restored=0', RENDER]


class FiveWindows(unittest.TestCase):
    def setUp(self):
        temp = TemporaryDirectory()
        self.addCleanup(temp.cleanup)
        self.root = Path(temp.name)
        self.server = self.root / 'native-authority.log'
        self.host = [f'AUTH READY slot=0 players=5 start={D}', f'NATIVE BEGIN source=True count=7025 rows={D}',
                     f'AUTH START verified=5 tick=0 hash={D}', *(state('PUBLISH', i) for i in (1, 300, 600)),
                     EVENTS.replace('emptyGroups=0', 'emptyGroups=8'), state('SOURCE', 600),
                     *(f'AUTH FINAL slot={s} ack=599 duplicates=0 failure=none' for s in range(1, 6)),
                     'AUTH COMPLETE ticks=600 slot=0']
        write(self.server, self.host)
        self.files = [self.root / f'five-seat-{s}.txt' for s in range(1, 6)]
        for s, file in enumerate(self.files, 1):
            write(file, client(s) + ['SEAT' + PEAK, 'SEAT' + LOW])

    def test_success_and_privacy(self):
        report, ok = audit(self.root)
        self.assertTrue(ok)
        text = '\n'.join(report)
        for field in ('5/5', '14/278', '空音效组 8', 'P95 12.5', '61.0 FPS', '59.2 ms', '实际听感'):
            self.assertIn(field, text)
        self.assertNotIn(D, text)
        self.assertNotIn(str(self.root), text)
        self.assertEqual(text.count('80.00 FPS'), 5)

    def test_receipts_required_and_cannot_mix_rooms(self):
        for old, new in [
                ('players=5', 'players=4'), ('rows=' + D, 'rows=' + '0' * 16),
                ('authorityHash=' + D, 'authorityHash=' + 'F' * 16), ('slot=2', 'slot=5'),
                ('start=' + D, 'start=' + '0' * 16),
                ('MIRROR ticks=300', 'MIRROR ticks=299'), ('hash=' + D, 'hash=' + '0' * 16),
                ('NATIVE READY', 'NATIVE RETURN'), ('RECONNECT restored=0', 'RECONNECT restored=1'),
                ('SEAT RECONNECT', 'missing')]:
            write(self.files[1], [s.replace(old, new) for s in client(2)])
            with self.subTest(field=old), self.assertRaises(ValueError):
                audit(self.root)
        write(self.files[1], client(2))
        write(self.server, [s for s in self.host if 'slot=1 ack' not in s])
        with self.assertRaises(ValueError):
            audit(self.root)
        write(self.server, self.host)
        write(self.root / 'five-seat-5 (1).txt', client(5))
        with self.assertRaises(ValueError):
            audit(self.root)

    def test_false_foreground(self):
        for a, b in [('fps=80.00', 'fps=120.00'), ('frames=1201', 'frames=100'), ('12.5', '0.1'),
                     ('focusedFrames=1201', 'focusedFrames=12'), ('through=599', 'through=299'),
                     ('elapsedMs=15000', 'elapsedMs=100'), ('over50ms=0', 'over50ms=1')]:
            write(self.files[0], client(1)[:-1] + [RENDER.replace(a, b)])
            with self.subTest(field=a), self.assertRaises(ValueError):
                audit(self.root)
        impossible = RENDER.replace('over50ms=0 maxFrameMs=12.5', 'over50ms=200 maxFrameMs=71.0')
        for bad in [client(1) + [RENDER], client(1)[:-3] + [RENDER] + client(1)[-3:-1], client(1)[:-1] + [impossible]]:
            write(self.files[0], bad)
            with self.assertRaises(ValueError):
                audit(self.root)

    def test_brief_foreground_is_only_a_sample(self):
        brief = RENDER.replace('elapsedMs=15000', 'elapsedMs=1800000').replace('frames=1201', 'frames=1210')
        brief = brief.replace('unfocusedFrames=0', 'unfocusedFrames=9').replace('focusLosses=0', 'focusLosses=1')
        write(self.files[0], client(1)[:-1] + [brief])
        lines, ok = audit(self.root)
        self.assertFalse(ok)
        self.assertIn('前台覆盖不足', '\n'.join(lines))

    def test_incomplete_or_slow_returns_nonzero_without_hiding_other_seats(self):
        slow = (RENDER.replace('15000.0', '24000.0').replace('80.00', '50.00').replace('12.5', '20.0'))
        short = RENDER.replace('1201', '201').replace('1200', '200').replace('15000.0', '2500.0')
        write(self.files[0], [s for s in client(1) if s not in (EVENTS, RENDER)])
        write(self.files[1], client(2)[:-1] + [slow])
        write(self.files[2], client(3)[:-1] + [short])
        with patch('sys.argv', ['five_seats', str(self.root)]), redirect_stdout(StringIO()) as result, \
                self.assertRaises(SystemExit) as exc:
            main()
        self.assertEqual(exc.exception.code, 1)
        for expected in ('2/5', '未验证', '采样不足', '缺少关房', '50.00 FPS', '席位 5'):
            self.assertIn(expected, result.getvalue())
        self.files[1].unlink()
        with patch('sys.argv', ['five_seats', str(self.root)]), redirect_stderr(StringIO()), \
                self.assertRaises(SystemExit) as exc:
            main()
        self.assertNotIn(str(self.root), str(exc.exception))

    def test_launcher_and_powershell_share_one_filter(self):
        self.assertIn('<Compile Include="FiveSeatExport.cs"', (HERE / 'JoinRoom.csproj').read_text())
        launcher = (HERE / 'JoinRoom.cs').read_text()
        self.assertIn('export.Click += ExportFiveSeats;', launcher)
        self.assertIn('menu.Items.Add(export);', launcher)
        action = launcher[launcher.index('async void ExportFiveSeats('):launcher.index('async void CopyPerformance(')]
        self.assertIn('await Task.Run(() => FiveSeatExport.Read(1))', action)
        self.assertLess(action.index('folder.ShowDialog(this)'), action.index('record.Save(folder.SelectedPath)'))
        script = SCRIPT.read_text(encoding='utf-8-sig')
        self.assertIn('FiveSeatExport.cs', script)
        self.assertIn('[FiveSeatExport]::Read($Recent)', script)
        self.assertIn('$record.Save($PSScriptRoot)', script)
        code = action + script + (HERE / 'FiveSeatExport.cs').read_text()
        for forbidden in ('AllDirectories', 'System.Net', 'Clipboard', 'Process.Start', 'WriteAllText', 'Invoke-WebRequest'):
            self.assertNotIn(forbidden, code)

    @unittest.skipUnless(shutil.which('dotnet'), 'Requires a .NET SDK')
    def test_shared_filter_with_real_histogram(self):
        # Use the exact launcher exporter even on builders without PowerShell.
        code = self.root / 'build'
        code.mkdir()
        shutil.copyfile(HERE / 'FiveSeatExport.cs', code / 'FiveSeatExport.cs')
        shutil.copyfile(HERE / 'FrozenStats.cs', code / 'FrozenStats.cs')
        (code / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        (code / 'Program.cs').write_text(HARNESS)
        logs = self.root / 'TABMP' / 'probe' / ('c' * 32) / 'mod' / 'logs'
        raw = logs / 'TABMP_replay_woven_seat1.log'
        lines = [x + ' secret-username' if 'workMs=' in x else x for x in client(1)[:-2]]
        lines = [s.replace('1.5 positionsMs=0.5', '1,5 positionsMs=0,5') for s in lines]
        write(raw, [RENDER, 'secret-username', 'user: secret-username', EVENTS + ' secret-username',
                    RENDER + ' secret-username', 'SEAT DISPLAY secret-username' + PEAK + LOW + ' secret-username',
                    'NATIVE BEGIN source=False count=0 rows=secret-username', *lines])
        write(logs / 'TABMP_replay_woven_seatAlice.log', client(1))
        self.files[0].unlink()
        subprocess.run(['dotnet', 'run', '--configuration', 'Release', '--', str(self.root), str(raw)],
                       cwd=code, check=True, timeout=90)
        exported = self.files[0].read_text()
        for secret in ('secret-username', '12:34:56', 'Alice', self.root.name):
            self.assertNotIn(secret, exported)
        self.assertEqual(exported.count('NATIVE RENDER'), 1)
        self.assertIn(PEAK, exported)
        self.assertIn(LOW, exported)
        self.assertTrue(audit(self.root)[1])


HARNESS = r'''
using System;
using System.IO;
class Test {
    static void Main(string[] args) {
        var meter = new TABMP.MP.FrozenStats();
        for (int i = 0; i < 1201; ++i) meter.Frame(i * 12.5, true);
        File.AppendAllText(args[1], "12:34:56.789 [INF] [T1] NATIVE RENDER players=5 through=599 "
                                   + meter.Report() + "\r\n");
        try {
            FiveSeatExport.Read(args[0], 1);
            throw new Exception("Missing connection summary accepted");
        } catch (FiveSeatExport.Unavailable) {}
        File.AppendAllText(args[1], "12:34:56.789 [INF] [T1] SEAT RECONNECT restored=0\r\n");
        var record = FiveSeatExport.Read(args[0], 1);
        if (record.Name != "five-seat-1.txt" || record.Save(args[0]) != Path.Combine(args[0], record.Name))
            throw new Exception("Unexpected export name");
        try {
            record.Save(args[0]);
            throw new Exception("Overwrote a prior export");
        } catch (FiveSeatExport.Unavailable) {}
        var latest = Path.Combine(Path.GetDirectoryName(args[1]), "TABMP_replay_woven_seat2.log");
        File.WriteAllText(latest, "12:34:56.789 [INF] [T1] NATIVE RETURN slot=2 tick=45 localTicks=0 retained=True\r\n");
        File.SetLastWriteTimeUtc(latest, DateTime.UtcNow.AddMinutes(1));
        try {
            FiveSeatExport.Read(args[0], 1);
            throw new Exception("Silently used a prior game after an incomplete session");
        } catch (FiveSeatExport.Unavailable) {}
        if (FiveSeatExport.Read(args[0], 2).Name != record.Name) throw new Exception("Prior record lost");
        File.WriteAllText(args[1], File.ReadAllText(args[1]).Replace("RECONNECT restored=0", "RECONNECT restored=1"));
        try {
            FiveSeatExport.Read(args[0], 2);
            throw new Exception("Recovered session accepted");
        } catch (FiveSeatExport.Unavailable) {}
    }
}
'''
