"""Compare the isolated server's tile layout, ID ranks and write order with the original."""

import os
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
        colour = 'TilePhase.RunColour(array[i], num, _runOrder, _tileEnts, body, ThreadsWanted'
        scheduled = colour + ', near: near, residents: _markResident == null ? null : _residentCells);'
        self.assertEqual(after.count(scheduled), 1)
        dispatch = after.split('private static void RunPass')[1]
        guard = 'if (_balanceTiles && ReplayClock.Optimize && !_tileRev && _orderSeed == 0)'
        self.assertIn(guard, dispatch)
        self.assertIn('TilePhase.RunColour(array[i], num, near ? _nearOrder[i] : _runOrder,', dispatch)
        ordinary = dispatch[:dispatch.index(guard)] + dispatch[dispatch.index('for (int j = 0; j < num; j++)'):]
        self.assertEqual(before.split('private static void RunPass')[1],
                         ordinary.replace(scheduled, colour + ');'))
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

    def test_isolated_cell_barrier(self):
        before = self.driver.read_text()
        prepare_tileperf.apply(self.lab)
        after = self.driver.read_text()
        self.assertEqual(after.count('Environment.GetEnvironmentVariable('), before.count('Environment.GetEnvironmentVariable('))
        self.assertIn('ReplayClock.Optimize && ((count >= 8 * TileCellBlock && ThreadsWanted >= 4)', after)
        self.assertIn('ThreadsWanted == 3 && TilePhase.ThreeWorkerCells && count >= 4 * TileCellBlock', after)
        self.assertIn('TileCells > 0 && ModInfo.Build?.Id == "gog" && ModInfo.Build.Md5 == ModInfo.ExpectedExeMd5', after)
        jobs = after.split('private static readonly Action<int> _readTileCells =')[1].split(
            'private static bool MapTileCells')[0]
        self.assertIn('_shared[start - 1].ID', jobs)
        self.assertNotIn('new ', jobs)
        for forbidden in ('_tileCount', '_tileFill', '_tileEnts', 'SimContext', '_tileMax', '_runOrder'):
            self.assertNotIn(forbidden, jobs)
        self.assertEqual(after.split('int num6 = 0;\n\t\t_allCount = 0;')[1].split('TilePhase.ParallelFor')[0],
                         before.split('int num6 = 0;\n\t\t_allCount = 0;')[1].split('TilePhase.ParallelFor')[0]
                         + 'if (!ordered) ')
        self.assertIn('case "MapTileCells": return 7;', self.phase.read_text())

    def _build_harness(self):
        original = self.driver.read_text()
        ref_start = original.index('private static void BuildTiles')
        ref_end = original.index('/// <summary>', ref_start)
        reference = original[ref_start:ref_end].replace('void BuildTiles(', 'void ReferenceTiles(')
        prepare_tileperf.apply(self.lab)
        driver = self.driver.read_text()
        fields = driver[driver.index('public static int TileCells'):driver.index('private static readonly Action<DXEntity> _tileUpdate')]
        sort = driver[driver.index('private static readonly Comparer<DXEntity> _byIdCmp'):driver.index('private const int Chunk')]
        build = driver[driver.index('private const int TileCellBlock'):driver.index('private static void ClearTiles')]
        # Keep the real build table so a Steam or unrecognized executable
        # cannot inherit eligibility from the initially selected GOG build.
        mod = Path(__file__).resolve().parents[2] / 'mod/TABMP.LS2/TABMP'
        for source in ('ModInfo.cs', 'GameBuild.cs'):
            shutil.copyfile(mod / source, self.lab / source)
        shutil.copyfile(Path(__file__).with_name('EntityChecks.cs'), self.lab / 'EntityChecks.cs')
        (self.lab / 'Checksum.cs').write_text(
            'namespace TABMP.Sim { class Checksum { public struct Row { public ulong Id; } } }')
        # Count actual sort jobs and allow a failure after a successful read.
        sort = sort.replace('TilePhase.Tile tile = _allTiles[i];', '''
            Interlocked.Increment(ref sorts);
            if (failSort && i == 0) throw new ApplicationException("sort failure");
            TilePhase.Tile tile = _allTiles[i];''')
        prelude = WORKERS.split('    class Test {')[0].replace(
            'public bool Disposed;', ENTITY)
        self.driver.write_text('using System.Collections.Generic; using System.Drawing; using DXVision;\n' +
                               prelude + TEST.replace('// GENERATED', fields + sort + reference + build))

    @skipUnless(shutil.which('dotnet'), 'Requires .NET SDK')
    def test_original_and_optimized_traces(self):
        self._build_harness()
        (self.lab / 'Test.csproj').write_text(
            '<Project Sdk="Microsoft.NET.Sdk"><PropertyGroup><TargetFramework>net8.0</TargetFramework>'
            '<AllowUnsafeBlocks>true</AllowUnsafeBlocks><OutputType>Exe</OutputType>'
            '<NuGetAudit>false</NuGetAudit></PropertyGroup></Project>')
        subprocess.run(['dotnet', 'build', '--configuration', 'Release'], cwd=self.lab, check=True, timeout=90)
        binary = self.lab / 'bin/Release/net8.0/Test.dll'

        def run(threads=4, elastic=1, barriers=0, schedule=None, three=0, balance=0, costs=0):
            env = {k: v for k, v in os.environ.items() if not k.startswith('TABMP_PROBE_')}
            env.update(TILE_TEST_THREADS=str(threads), TABMP_PROBE_ELASTIC=str(elastic),
                       TABMP_PROBE_BARRIER=str(barriers), TABMP_PROBE_THREE_CELLS=str(three),
                       TABMP_PROBE_TILE_BALANCE=str(balance), TABMP_PROBE_UNIT_COSTS=str(costs))
            if schedule is not None:
                env['TABMP_PROBE_TILE_SCHEDULE'] = str(schedule)
            return subprocess.run(['dotnet', binary], cwd=self.lab, check=True, timeout=90,
                                  env=env, text=True, stdout=subprocess.PIPE).stdout

        for threads, elastic in ((1, 1), (2, 0), (3, 1), (4, 0), (4, 1), (6, 1)):
            self.assertIn(f'cells={threads >= 4} traces=ok', run(threads, elastic))
        self.assertIn('cells=True traces=ok', run(schedule=0))
        measured = run(barriers=1)
        self.assertIn('part=cells calls=2 jobs=38 ', measured)
        self.assertIn('part=sort calls=1 ', measured)
        self.assertNotIn('part=cells ', run(threads=3, barriers=1))
        self.assertIn('part=cells calls=2 jobs=38 ', run(threads=3, three=1, barriers=1))
        self.assertIn('cells=True traces=ok', run(threads=3, three=1))
        self.assertIn('cells=True traces=ok', run(threads=3, three=1, elastic=0, schedule=0))
        self.assertIn('cells=False traces=ok', run(threads=2, three=1))
        for elastic in (0, 1):
            self.assertIn('cells=True traces=ok', run(threads=3, three=1, elastic=elastic, balance=1))
            self.assertIn('cells=True traces=ok', run(threads=3, three=1, elastic=elastic, balance=1, costs=1))
        self.assertIn('cells=False traces=ok', run(threads=3, balance=1))
        self.assertIn('cells=True traces=ok', run(threads=4, balance=1))


ENTITY = r'''
        public bool Disposed;
        public static bool Trace = true;
        public ulong ID;
        public Point Raw;
        public int Index, Reads;
        public bool OnWorker, Fail;
        public virtual Point Cell {
            get {
                if (Trace) {
                    Reads++;
                    OnWorker = TABMP.SimContext.Entered;
                    if (Fail) throw new ApplicationException("cell failure");
                }
                return Raw;
            }
            set { Raw = value; }
        }
'''


TEST = r'''
    class Test {
        static readonly int ThreadsWanted = int.Parse(Environment.GetEnvironmentVariable("TILE_TEST_THREADS") ?? "4");
        static bool Three => ThreadsWanted == 3 && Environment.GetEnvironmentVariable("TABMP_PROBE_THREE_CELLS") == "1";
        static bool Enabled => ThreadsWanted >= 4 || Three;
        static bool Balance => Three && Environment.GetEnvironmentVariable("TABMP_PROBE_TILE_BALANCE") == "1";
        static int Cutoff => Three ? 2048 : 4096;
        static int sorts;
        static bool failSort;
        static ulong _orderSeed;
        static readonly List<DXEntity> _shared = new();
        // GENERATED
        static string Run(bool fast, bool sorted, bool desktop = false, bool reference = false, bool supported = true) {
            ReplayClock.Optimize = fast;
            ReplayClock.SmoothSeat = desktop;
            SimContext.NextId = 9;
            TilePhase.OpsCaptured = TilePhase.TilesRun = 0;
            sorts = 0;
            foreach (var unit in _shared) unit.Reads = 0;
            if (reference) ReferenceTiles(7);
            else BuildTiles(7);
            if (sorts != ((fast || desktop) && sorted ? 0 : TilesUsed)) throw new Exception("incorrect fast path");
            var log = new System.Text.StringBuilder();
            bool workers = !reference && fast && supported && Enabled && _shared.Count >= Cutoff;
            bool balanced = workers && Balance && !_tileRev && _orderSeed == 0;
            if (!reference && _balanceTiles != balanced) throw new Exception("unexpected tile schedule");
            for (int i = 0; i < _shared.Count; ++i) {
                var unit = _shared[i];
                if (unit.Reads != 1 || (!balanced && workers != unit.OnWorker) || (balanced && i < 512 && unit.OnWorker))
                    throw new Exception("cell read count or thread");
                int x = Math.Min(62, Math.Max(0, unit.Raw.X) / TileCells);
                int y = Math.Min(62, Math.Max(0, unit.Raw.Y) / TileCells);
                if (_tileOf[i] != (x | y << 6)) throw new Exception("bad key at " + i);
                log.Append(_tileEnts[i].Index).Append(',');
            }
            foreach (bool near in new[] {false, true, true}) {
                RunPass(7, unit => {
                    if (!SimContext.Entered) throw new Exception("coordinator ran a tile");
                    if (!TilePhase.TryNextSimId(out var id)) throw new Exception("missing tile");
                    TilePhase.Capture(() => log.Append(unit.ID).Append(':').Append(id).Append(' '));
                }, near);
            }
            if (TilePhase.OpsCaptured != _shared.Count * 3 || TilePhase.TilesRun != TilesUsed * 3)
                throw new Exception("diagnostic count");
            for (int i = 0; i < TilesUsed; ++i) log.Append(_allTiles[i].Key).Append(',');
            return log.Append(SimContext.NextId).ToString();
        }
        static void Compare(bool sorted) {
            string original = Run(false, sorted, reference: true);
            if (original != Run(true, sorted) || original != Run(false, sorted, true) || original != Run(false, sorted))
                throw new Exception("tile trace mismatch");
        }
        static void QueueChecks() {
            // Compare the actual authority scheduler, including equal loads,
            // both sides of the histogram cutoff, and a reused shorter prefix.
            var rng = new Random(33);
            var tiles = new TilePhase.Tile[1024];
            var order = new int[tiles.Length + 1];
            var expected = new int[order.Length];
            foreach (int count in new[] {1, 5, 64, 65, 1024, 127, 18, 512, 2}) {
                foreach (int upper in new[] {3, 510, 511, 512, 850}) {
                    for (int i = 0; i < count; ++i) {
                        tiles[i] = new TilePhase.Tile { Count = i % 5 == 0 ? upper : rng.Next(1, upper + 1) };
                        expected[i] = i;
                        order[i] = -1;
                    }
                    order[count] = -1;
                    TABMP.MP.EntityChecks.ScheduleTiles(expected, tiles, count);
                    QueueBySize(order, tiles, count);
                    for (int i = 0; i < count; ++i)
                        if (expected[i] != order[i]) throw new Exception("wrong priority or tie break");
                    if (order[count] != -1) throw new Exception("queue overflow");
                }
            }
        }
        static void ColonistOrder() {
            // Two entities per tile. Some residents are second in their tile.
            // Rank is independent of the reversed load-balancing queue.
            var tiles = new TilePhase.Tile[5];
            var units = new DXEntity[10];
            for (int i = 0; i < tiles.Length; ++i)
                tiles[i] = new TilePhase.Tile { Start = 2*i, Count = 2 };
            for (int i = 0; i < units.Length; ++i) units[i] = new DXEntity { Index = i };
            void Round(int[] residents, string expected, bool near = false) {
                int checks = 0, worker = 0;
                var trace = new List<int>();
                var commits = new List<int>();
                TilePhase.IsColonist = e => {
                    Interlocked.Increment(ref checks);
                    return Array.IndexOf(residents, e.Index) >= 0;
                };
                SimContext.NextId = 100;
                TilePhase.TilesRun = TilePhase.OpsCaptured = 0;
                TilePhase.RunColour(tiles, 5, new[] {4,3,2,1,0}, units, e => {
                    int i = e.Index;
                    if (!TilePhase.TryNextSimId(out var id) || id != 101 + i/2 + (i%2)*5)
                        throw new Exception("changed tile ID rank");
                    TilePhase.Capture(() => commits.Add(i));
                    if (!near && Array.Exists(residents, j => j/2 == i/2)) {
                        int here = Thread.CurrentThread.ManagedThreadId;
                        int prior = Interlocked.CompareExchange(ref worker, here, 0);
                        if (!SimContext.Entered || (prior != 0 && prior != here))
                            throw new Exception("resident tiles split across workers");
                        trace.Add(i);
                    }
                }, ThreadsWanted, near: near);
                if (TilePhase.TilesRun != 5 || TilePhase.OpsCaptured != 10 || SimContext.NextId != 110 ||
                    string.Join(",", commits) != "0,1,2,3,4,5,6,7,8,9") throw new Exception("tile replay or missing write");
                if (near && checks != 0) throw new Exception("resident scan during near pass");
                if (string.Join(",", trace) != expected) throw new Exception("resident tile execution order");
            }
            Round(new[] {3,4,9}, "2,3,4,5,8,9");
            Round(new[] {3,4,9}, "", near: true);
            Round(new[] {1,7}, "0,1,6,7");
            Round(new[] {9}, "8,9");
            Round(Array.Empty<int>(), "");
            TilePhase.IsColonist = null;
        }
        static void JobCosts() {
            if (!Balance || Environment.GetEnvironmentVariable("TABMP_PROBE_UNIT_COSTS") != "1") return;
            var costs = typeof(TilePhase).GetNestedType("UnitCosts", System.Reflection.BindingFlags.NonPublic);
            var history = (long[])costs.GetField("history", System.Reflection.BindingFlags.NonPublic |
                System.Reflection.BindingFlags.Static).GetValue(null);
            var tiles = new TilePhase.Tile[6];
            var units = new DXEntity[6];
            var flags = new bool[4096];
            for (int i = 0; i < 6; ++i) {
                tiles[i] = new TilePhase.Tile { Key = i + 100, Start = i, Count = 1 };
                units[i] = new DXEntity { Index = i };
                history[100+i] = 10+i;
            }
            flags[101] = flags[104] = true;
            history[4096+101] = 12;
            var order = new[] {0,1,2,3,4,5};
            TilePhase.IsColonist = e => flags[100+e.Index];
            SimContext.NextId = 0;
            var visits = new List<int>();
            var commits = new List<int>();
            TilePhase.RunColour(tiles, 6, order, units, e => {
                int j = e.Index;
                if (flags[100+j]) visits.Add(j);
                if (!TilePhase.TryNextSimId(out long id) || id != j+1) throw new Exception("unit ID");
                TilePhase.Capture(() => commits.Add(j));
            }, ThreadsWanted, residents: flags);
            // The resident job moves from first to third, before equal-weight
            // rank 2. Its two tiles must still run in increasing rank order.
            if (string.Join(",",order[..5]) != "5,3,1,2,0" || string.Join(",",visits) != "1,4" ||
                string.Join(",",commits) != "0,1,2,3,4,5") throw new Exception("unit scheduling");
            TilePhase.IsColonist = null;
        }
        static void ResidentCells() {
            // A resident is the first unit of an unordered block. Its
            // marker must survive the complement used for the sort flag.
            Grow(4609);
            bool schedule = Enabled && Environment.GetEnvironmentVariable("TABMP_PROBE_TILE_SCHEDULE") != "0";
            bool present = true;
            int workers = 0, coordinator = 0;
            TilePhase.IsColonist = e => {
                if (SimContext.Entered) Interlocked.Increment(ref workers);
                else coordinator++;
                return present && (e.Index == 512 || e.Index == 1024 || e.Index == 4608);
            };
            foreach (var e in _shared) e.Raw = new Point((e.Index % 5) * 3 * TileCells, 0);
            _shared[512].ID = 511;
            foreach (var mode in new[] {0, 1, 2, 3, 0}) {
                present = mode != 1;
                _tileRev = mode == 2;
                _orderSeed = mode == 3 ? 5UL : 0UL;
                workers = coordinator = 0;
                Run(true, false);
                bool marked = schedule && mode < 2;
                if (marked && (workers + coordinator != _shared.Count ||
                    (Balance ? coordinator < 512 : coordinator != 0)))
                    throw new Exception("duplicate or missing resident classification");
                if (!marked && (workers != 0 || coordinator == 0))
                    throw new Exception("unsupported resident scheduling");
                if (marked) foreach (var tile in _colourTiles[0]) {
                    if (tile == null) continue;
                    bool wanted = present && (tile.Key == 6 || tile.Key == 9 || tile.Key == 12);
                    if (tile.HasColonist != wanted) throw new Exception("stale resident mask");
                }
            }
            if (schedule) {
                // 922 + 922 + 921 outweighs both independent tiles. The
                // serial job moves first, then the other two keep rank order.
                var order = new int[] {0,1,2,3,4};
                var visits = new List<int>();
                var commits = new List<int>();
                SimContext.NextId = 0;
                TilePhase.RunColour(_colourTiles[0], 5, order, _tileEnts, e => {
                    int rank = e.Index % 5;
                    if (rank >= 2) visits.Add(rank);
                    if (!TilePhase.TryNextSimId(out long id) || (id-1)%5 != rank)
                        throw new Exception("compaction changed ID stride");
                    TilePhase.Capture(() => commits.Add(rank));
                }, ThreadsWanted, residents: _residentCells);
                if (order[0] != 2 || order[1] != 0 || order[2] != 1 ||
                    visits.Count != 2765 || commits.Count != _shared.Count)
                    throw new Exception("resident job priority or count");
                foreach (var trace in new[] {visits, commits})
                    for (int i = 1; i < trace.Count; ++i)
                        if (trace[i-1] > trace[i]) throw new Exception("resident or commit order");
            }
            TilePhase.IsColonist = null;
            _shared.Clear();
        }
        static void Grow(int n) {
            while (_shared.Count < n) {
                int i = _shared.Count;
                Point p = new Point(i % 550 - 10, (i * 17) % 810);
                if (i == 0) p = new Point(int.MinValue, -1);
                if (i == 1) p = new Point(int.MaxValue, int.MaxValue);
                if (i == 2) p = new Point(62 * 16 - 1, 62 * 16);
                if (i == 3000) p = new Point(int.MaxValue, int.MinValue);
                _shared.Add(new DXEntity { ID=(ulong)i, Cell=p, Index=i });
            }
        }
        static void Failure() {
            ReplayClock.Optimize = true;
            ReplayClock.SmoothSeat = false;
            _shared[4096].Fail = true;
            long tick = _tilesTick;
            try {
                BuildTiles(91);
                throw new Exception("failure swallowed");
            }
            catch (ApplicationException) when (!Enabled) {}
            catch (InvalidOperationException ex) when (Enabled && ex.InnerException is ApplicationException) {}
            if (tick != _tilesTick) throw new Exception("published partial tile data");
            if (Enabled && Array.Exists(_tileCount, n => n != 0)) throw new Exception("counted before barrier");
            _shared[4096].Fail = false;
            Compare(true);
            // An unsorted list needs a second worker generation to sort.
            // That phase must propagate its own error and recover as well.
            ReplayClock.Optimize = true;
            _shared[512].ID = 511;
            failSort = true;
            tick = _tilesTick;
            try {
                BuildTiles(92);
                throw new Exception("sort failure swallowed");
            }
            catch (InvalidOperationException ex) when (ex.InnerException?.Message == "sort failure") {}
            finally { failSort = false; }
            if (tick != _tilesTick) throw new Exception("published partial sort");
            Compare(false);
            _shared[512].ID = 512;
        }
        static void Builds() {
            var gog = ModInfo.BuildFor(ModInfo.ExpectedExeMd5);
            var steam = Array.Find(ModInfo.Builds, build => build.IsSteam);
            if (gog == null || steam == null || gog.IsSteam) throw new Exception("missing known builds");
            var unknown = new GameBuild("other", "gog", "different", null, null, null, null);
            string expected = Run(false, true, reference: true);
            foreach (var build in new[] { ModInfo.BuildFor(steam.Md5), unknown, null }) {
                ModInfo.Build = build;
                if (Run(true, true, supported: false) != expected) throw new Exception("other build changed");
            }
            ModInfo.Build = gog;
            Compare(true);
        }
        static void Fences() {
            // Exercise completed classification -> cell reads -> optional
            // sort -> a fresh parallel consumer, including growth/shrinkage
            // across the cutoff and an uneven final chunk.
            ReplayClock.Optimize = true;
            ReplayClock.SmoothSeat = false;
            int[] sizes = {2047, 2048, 2049, 4095, 4096, 4097, 4609, 4096, 4095, 6217};
            for (int round = 0; round < 84; ++round) {
                int count = sizes[round % sizes.Length];
                if (count < _shared.Count) _shared.RemoveRange(count, _shared.Count - count);
                Grow(count);
                bool reverse = (round & 1) != 0;
                TilePhase.ParallelFor((count + 63) / 64, block => {
                    if (block == 0) Thread.SpinWait(3000);
                    for (int j = block*64; j < Math.Min(count, block*64+64); j++) {
                        var unit = _shared[j];
                        unit.ID = (ulong)(reverse ? count - j : j + 1);
                        unit.Raw = new Point(((j + round) % 7) * 16, ((j / 7 + round) % 9) * 16);
                        unit.Reads = 0;
                    }
                }, ThreadsWanted);
                sorts = 0;
                BuildTiles(100 + round);
                if (sorts != (reverse ? _allCount : 0)) throw new Exception("wrong sort generation");
                int seen = 0;
                TilePhase.ParallelFor(_allCount, t => {
                    var tile = _allTiles[t];
                    ulong prev = 0;
                    for (int j = tile.Start; j < tile.Start + tile.Count; j++) {
                        var unit = _tileEnts[j];
                        int index = unit.Index;
                        int expected = (index + round) % 7 | (((index / 7 + round) % 9) << 6);
                        if (unit.Reads != 1 || (!_balanceTiles && unit.OnWorker != (Enabled && count >= Cutoff)) ||
                            (_balanceTiles && index < 512 && unit.OnWorker) ||
                            tile.Key != expected || _tileOf[index] != expected || unit.ID <= prev)
                            throw new Exception("stale key, generation or order");
                        prev = unit.ID;
                    }
                    Interlocked.Add(ref seen, tile.Count);
                }, ThreadsWanted);
                if (seen != count) throw new Exception("lost entries between generations");
            }
        }
        static void FillParallel() => TilePhase.ParallelFor(1, i => {}, ThreadsWanted);
        static void Diagnostics() {
            Grow(9419);
            BuildTiles(0);
            _shared[512].ID = 511;
            BuildTiles(1);
            for (int i = 0; i < 100; ++i) FillParallel();
        }
        static void Measure() {
            ReplayClock.Optimize = true;
            ReplayClock.SmoothSeat = false;
            DXEntity.Trace = false;
            TileCells = 16;
            TileK = 3;
            _shared.Clear();
            Grow(9419);
            // Report latency tails separately. A worker being descheduled
            // can dominate the mean, especially on a shared build host.
            var times = new long[512];
            for (int i = 0; i < 128; i++) BuildTiles(i);
            var keys = _tileOf;
            long start = System.Diagnostics.Stopwatch.GetTimestamp(), previous = start;
            long before = GC.GetAllocatedBytesForCurrentThread();
            for (int i = 0; i < times.Length; i++) {
                BuildTiles(i);
                long now = System.Diagnostics.Stopwatch.GetTimestamp();
                times[i] = now - previous;
                previous = now;
            }
            long allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            if (!ReferenceEquals(keys, _tileOf) || allocated != 0)
                throw new Exception("new per-frame allocation: " + allocated);
            Array.Sort(times);
            double us = 1000000.0 / System.Diagnostics.Stopwatch.Frequency;
            double Percentile(int n) => times[(times.Length * n + 99) / 100 - 1] * us;
            Console.WriteLine($"cells={Enabled} traces=ok coordinatorBytes={allocated} meanUs={(previous-start)*us/times.Length:F1} " +
                              $"p50Us={Percentile(50):F1} p95Us={Percentile(95):F1} p99Us={Percentile(99):F1} maxUs={Percentile(100):F1}");
        }
        static void Main() {
            // Configure the authority pool first, then compare all three
            // passes under each mode without creating a second pool.
            Environment.SetEnvironmentVariable("TABMP_PROBE_SPIN_US", "2000");
            Environment.SetEnvironmentVariable("TABMP_PROBE_COORD_US", "500");
            Environment.SetEnvironmentVariable("TABMP_PROBE_NEAR_COORD_US", "50");
            ReplayClock.Optimize = true;
            TilePhase.ParallelFor(1, i=>{}, ThreadsWanted);
            if (Environment.GetEnvironmentVariable("TABMP_PROBE_BARRIER") == "1") { Diagnostics(); return; }
            QueueChecks();
            ColonistOrder();
            JobCosts();
            ResidentCells();
            Compare(true);
            foreach (int n in new[] {1, 4095, 4096, 4097, 4609, 6217}) {
                Grow(n);
                Compare(true);
            }
            Builds();
            Failure();
            foreach (int width in new[] {16, 7, 1, 31}) {
                TileCells = width;
                _tileRev = width == 7;
                _orderSeed = width == 31 ? 17UL : 0UL;
                TileK = width == 1 ? 4 : 3;
                Compare(true);
                foreach (int index in new[] {512, 2048, 6144, 6216}) {
                    _shared[index].ID = (ulong)index - 1;
                    Compare(false);
                    _shared[index].ID = (ulong)index;
                }
            }
            foreach (var unit in _shared) unit.Cell = new Point(-1, -1);
            _shared[6216].ID = ulong.MaxValue;
            Compare(true);
            _shared[1].ID = _shared[513].ID = _shared[2048].ID = _shared[6144].ID = 0;
            Compare(false);
            TileCells = 16;
            _orderSeed = 0;
            Fences();
            Measure();
        }
    }
}
'''
