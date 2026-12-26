"""Compare the isolated server's tile layout, ID ranks and write order with the original."""

from pathlib import Path
import shutil
import subprocess
from tempfile import TemporaryDirectory
from unittest import TestCase, skipUnless

import prepare_tileperf
import prepare_workers
from test_workers import HARNESS as WORKERS


class TileHooks(TestCase):
    def setUp(self):
        tmp = TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.lab = Path(tmp.name)
        src = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP.Sim'
        dest = self.lab / 'TABMP.Sim'
        dest.mkdir()
        self.driver, self.phase = dest / 'Driver.cs', dest / 'TilePhase.cs'
        for file in self.driver, self.phase:
            shutil.copyfile(src / file.name, file)
        prepare_workers.apply(self.lab)

    def test_order_guard_and_barrier(self):
        before = self.driver.read_text()
        prepare_tileperf.apply(self.lab)
        after = self.driver.read_text()
        self.assertIn('bool ordered = ReplayClock.Optimize || ReplayClock.SmoothSeat;', after)
        self.assertIn('ordered && TileCells == 16;', after)
        self.assertIn('id <= previousId) ordered = false;', after)
        self.assertIn('if (!ordered) TilePhase.ParallelFor(_allCount, _sortTile, ThreadsWanted);', after)
        self.assertEqual(before.split('private static void RunPass')[1],
                         after.split('private static void RunPass')[1])
        phase = self.phase.read_text()
        for counter in ('OpsCaptured', 'TilesRun'):
            self.assertIn('else Interlocked.Increment(ref ' + counter + ');', phase)
            self.assertLess(phase.index('Interlocked.Add(ref ' + counter),
                            phase.index('Interlocked.Decrement(ref _pending)'))

    def test_patch_rejects_partial_input(self):
        before = self.driver.read_text()
        self.phase.write_text(self.phase.read_text().replace('ref TilesRun', 'ref Unknown'))
        broken = self.phase.read_text()
        with self.assertRaises(ValueError):
            prepare_tileperf.apply(self.lab)
        self.assertEqual(self.driver.read_text(), before)
        self.assertEqual(self.phase.read_text(), broken)

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_original_and_optimized_traces(self):
        prepare_tileperf.apply(self.lab)
        driver = self.driver.read_text()
        fields = driver[driver.index('public static int TileCells'):driver.index('private static readonly Action<DXEntity> _tileUpdate')]
        sort = driver[driver.index('private static readonly Comparer<DXEntity> _byIdCmp'):driver.index('private const int Chunk')]
        build = driver[driver.index('private static void BuildTiles'):driver.index('private static void ClearTiles')]
        # Count actual sort jobs without changing either scheduling policy.
        sort = sort.replace('TilePhase.Tile tile = _allTiles[i];', 'Interlocked.Increment(ref sorts); TilePhase.Tile tile = _allTiles[i];')
        prelude = WORKERS.split('    class Test {')[0].replace(
            'public bool Disposed;', 'public bool Disposed; public ulong ID; public System.Drawing.Point Cell;')
        self.driver.write_text('using System.Collections.Generic; using System.Drawing; using DXVision;\n' +
                               prelude + TEST.replace('// GENERATED', fields + sort + build))
        (self.lab / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<OutputType>Exe</OutputType><NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        subprocess.run(['dotnet', 'run', '--configuration', 'Release'], cwd=self.lab, check=True, timeout=90)


TEST = r'''
    class Test {
        const int ThreadsWanted = 4;
        static int sorts;
        static ulong _orderSeed;
        static readonly List<DXEntity> _shared = new();
        // GENERATED
        static string Run(bool fast, bool sorted, bool desktop = false) {
            ReplayClock.Optimize = fast;
            ReplayClock.SmoothSeat = desktop;
            SimContext.NextId = 9;
            TilePhase.OpsCaptured = TilePhase.TilesRun = 0;
            sorts = 0;
            BuildTiles(7);
            if (sorts != ((fast || desktop) && sorted ? 0 : TilesUsed)) throw new Exception("incorrect fast path");
            var log = new System.Text.StringBuilder();
            foreach (bool near in new[] {false, true}) {
                RunPass(7, unit => {
                    if (!TilePhase.TryNextSimId(out var id)) throw new Exception("missing tile");
                    TilePhase.Capture(() => log.Append(unit.ID).Append(':').Append(id).Append(' '));
                }, near);
            }
            if (TilePhase.OpsCaptured != _shared.Count * 2 || TilePhase.TilesRun != TilesUsed * 2)
                throw new Exception("diagnostic count");
            for (int i = 0; i < TilesUsed; ++i) log.Append(_allTiles[i].Key).Append(',');
            return log.Append(SimContext.NextId).ToString();
        }
        static void Compare(bool sorted) {
            string original = Run(false, sorted);
            if (original != Run(true, sorted) || original != Run(false, sorted, true))
                throw new Exception("tile trace mismatch");
        }
        static void Main() {
            Compare(true);
            for (int i = 0; i < 4200; i++) {
                var unit = new DXEntity { ID=(ulong)i, Cell=new Point(i % 550 - 10, (i * 17) % 810) };
                _shared.Add(unit);
            }
            _shared[3000].Cell = new Point(int.MaxValue, int.MinValue);
            foreach (int width in new[] {16, 7}) {
                TileCells = width;
                Compare(true);
                _shared[2048].ID = 2047;
                Compare(false);
                _shared[2048].ID = 0;
                Compare(false);
                _shared[2048].ID = 2048;
            }
        }
    }
}
'''
