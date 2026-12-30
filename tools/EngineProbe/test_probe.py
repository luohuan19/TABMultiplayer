"""Checks that do not require a game install, a display, or a Wine prefix."""

from io import BytesIO
from pathlib import Path
from tempfile import TemporaryDirectory
from unittest import TestCase
from xml.etree import ElementTree
import shutil
import re

from check_replay import ROW, check_clock, compare
from prepare import prepare
from rates import window


class ReplayChecks(TestCase):
    def test_ordered_rows_and_prefix(self):
        self.assertEqual(ROW.size, 528)
        first, second = (ROW.pack(i, *range(65)) for i in (0, 1))
        data = first + second
        compare(BytesIO(data), BytesIO(first), 1)
        compare(BytesIO(data), BytesIO(data), 2)
        for invalid in (first, data[:-1], data + first, first * 2, second + first,
                        data[:-1] + b'\xff', first + second[:8] + b'\xff' + second[9:]):
            with self.assertRaises(ValueError):
                compare(BytesIO(data), BytesIO(invalid), 2)

    def test_clock_must_take_over_and_stop_drawing(self):
        lines = [
            'HEADLESS platform selected',
            'HEADLESS images=10 drawRequests=200 bitmaps=1',
            'CLOCK PROBE took over at 0, thread=1',
            'HEADLESS images=10 drawRequests=200 bitmaps=1',
            'CLOCK PROBE tick=900 advanced=900 elapsedMs=30317 TPS=29.686',
            'Replay finished: MATCH: all 900 compared ticks (0..899)',
        ]
        correct = '\n'.join(lines)
        self.assertEqual(check_clock(correct, 900), (30317, 0))
        saved = '\n'.join(lines[:-1] + ['PROBE SAVED ticks=900 elapsedMs=520'])
        self.assertEqual(check_clock(saved, 900, recording=True), (30317, 0))
        with self.assertRaises(ValueError):
            check_clock(saved, 900)
        with self.assertRaises(ValueError):
            check_clock(correct, 900, recording=True)
        with_handles = correct.replace('images=10', 'images=2', 1)
        self.assertEqual(check_clock(with_handles, 900), (30317, 8))
        with self.assertRaises(ValueError):
            check_clock(with_handles, 900, strict_images=True)
        for invalid in (correct.replace('at 0,', 'at 4,'), correct.replace('advanced=900', 'advanced=895'),
                        correct.replace('drawRequests=200', 'drawRequests=199', 1),
                        correct.replace('bitmaps=1', 'bitmaps=0', 1),
                        correct.replace('MATCH', 'DIVERGED'), correct + '\nDIVERGED at tick 0'):
            with self.assertRaises(ValueError):
                check_clock(invalid, 900)

    def test_rate_window_excludes_pauses_gaps_and_resets(self):
        def sample(t, n):
            return f'{t} stats: logic 30.0 ticks/s, game time x1.00 of wall, tick {n}, entities 50, paused=False'

        a = sample('23:59:55.000', 30)
        b = sample('00:00:05.000', 330)
        c = sample('00:00:15.000', 630)
        self.assertEqual(len(window([a, b, c], 2)), 3)
        for bad in (c.replace('False', 'True'), sample('00:00:25.000', 930), b, sample('00:00:15.000', 1)):
            with self.assertRaises(ValueError):
                window([a, b, bad], 2)


class IsolatedBuild(TestCase):
    def test_command_preparation_targets_exist_in_both_maps(self):
        root = Path(__file__).resolve().parents[2]
        code = (root / 'tools/EngineProbe/OrderTrace.cs').read_text()
        targets = re.findall(r'"([\w.]+::\w+)"', code)
        self.assertTrue(targets)
        self.assertEqual(len(set(targets)), len(targets))
        for name in ('TABMP.namemap.tsv', 'TABMP.namemap.steam.tsv'):
            lines = (root / 'mod/TABMP.LS2' / name).read_text(encoding='utf-8-sig').splitlines()
            methods = {line.split('\t')[1] for line in lines if line.startswith('M\t')}
            self.assertEqual(set(targets) - methods, set(), name)

    def test_display_preparation_is_scoped_and_has_real_entry_points(self):
        # Include uses reflection over declared methods and ignores unknown
        # names. Catch silent omissions when a reader gets renamed or moved.
        probe = Path(__file__).resolve().parent
        prep = (probe / 'OrderTrace.cs').read_text().split('internal static class OrderWarmup', 1)[1]
        desktop = prep.split('if (ReplayClock.SmoothSeat)', 1)[1].split('\n        }', 1)[0]
        native = desktop.split('if (ReplayClock.NativeSeat)', 1)[1]
        self.assertIn('RuntimeHelpers.PrepareMethod(method.MethodHandle)', prep)
        for forbidden in ('.Invoke(', 'CreateInstance(', 'AddToScene(', 'RunTick(', 'SetValue('):
            self.assertNotIn(forbidden, native)
        targets = set()
        for owner, names in re.findall(r'Include\(typeof\((Native\w+)\),\s*([^;]+)\);', native):
            source = (probe / (owner + '.cs')).read_text(encoding='utf-8')
            for method in re.findall(r'"(\w+)"', names):
                declaration = r'(?m)^    (?:[\w\[\]]+ )+' + method + r'\('
                self.assertRegex(source, declaration, owner + '.' + method)
                targets.add((owner, method))
        self.assertTrue({('NativeWorld', 'Read'), ('NativeWorld', 'Spawn'),
                         ('NativeEvents', 'Parse'), ('NativeEvents', 'Play'),
                         ('NativeEffects', 'Play')} <= targets)

    def test_copy_only(self):
        with TemporaryDirectory() as tmp:
            root = Path(tmp)
            source = Path(__file__).resolve().parents[2]
            # Give prepare the actual input sources, including the standalone
            # client files it must keep out of the diagnostic DLL.
            for pattern in ('tools/EngineProbe/*.cs', 'mod/TABMP.LS2*/*.csproj',
                            'mod/TABMP.LS2/*.cs', 'mod/TABMP.LS2/TABMP*/*.cs'):
                for file in source.glob(pattern):
                    target = root / file.relative_to(source)
                    target.parent.mkdir(parents=True, exist_ok=True)
                    shutil.copyfile(file, target)
            before = (root / 'mod/TABMP.LS2/TABMP/Boot.cs').read_bytes()
            copy = prepare(root)
            self.assertNotEqual(copy, prepare(root))
            self.assertEqual(before, (root / 'mod/TABMP.LS2/TABMP/Boot.cs').read_bytes())
            mod = copy / 'mod/TABMP.LS2'
            hud = Path('TABMP.MP/ColonyHud.cs')
            original = (source / 'mod/TABMP.LS2' / hud).read_text()
            self.assertEqual((root / 'mod/TABMP.LS2' / hud).read_text(), original)
            prepared = (mod / hud).read_text()
            begin = prepared.index('if (item3 == "ZX.Entities.Human::method_41" &&')
            end = prepared.index('MethodInfo methodInfo4 = G.M(item3);', begin)
            # No other patch or error logging should change, including desertion.
            self.assertEqual(prepared[:begin] + prepared[end:], original)
            guard = ' '.join(prepared[begin:end].split())
            self.assertIn('GetEnvironmentVariable("TABMP_ENGINE_PROBE") switch', guard)
            self.assertIn('"desktop-authority" or "headless-seat" or "headless-authority" or "desktop-frozen" => true', guard)
            self.assertIn('"headless-record" => System.Environment.GetEnvironmentVariable("TABMP_CLOUD_IMPORT") '
                          'is "new" or "convert" or "prepare"', guard)
            self.assertIn('"headless-benchmark" => System.Environment.GetEnvironmentVariable("TABMP_PROBE_NATIVE") == "1"', guard)
            self.assertTrue(guard.endswith('_ => false })) continue;'))
            self.assertTrue((mod / 'NullPlatform.cs').exists())
            self.assertTrue((mod / 'ProbeRecording.cs').exists())
            self.assertTrue((mod / 'Continuation.cs').exists())
            self.assertTrue((mod / 'AuthorityWire.cs').exists())
            self.assertTrue((mod / 'AuthorityProbe.cs').exists())
            self.assertTrue((mod / 'ViewDelta.cs').exists())
            self.assertTrue((mod / 'ViewTrace.cs').exists())
            self.assertTrue((mod / 'ViewLive.cs').exists())
            self.assertTrue((mod / 'SpectatorFeed.cs').exists())
            self.assertTrue((mod / 'SpectatorStats.cs').exists())
            bench = (mod / 'AuthorityBenchmark.cs').read_text()
            self.assertIn('benchmark && Option("SPECTATOR", 1) == 1', bench)
            self.assertLess(bench.index('expected.Hash != hash'), bench.index('spectator?.Publish(game, i)'))
            self.assertIn('benchmark ? Option("LIVE", 6) : 0', (mod / 'AuthorityBenchmark.cs').read_text())
            self.assertIn('benchmark && Option("VIEW", 1) == 1', (mod / 'AuthorityBenchmark.cs').read_text())
            for name in ('AuthorityProbe', 'DesktopSeat', 'AuthorityWire', 'SeatConnection'):
                room_code = (mod / (name + '.cs')).read_text()
                self.assertNotIn('ViewTrace', room_code)
                self.assertNotIn('ViewDelta', room_code)
                self.assertNotIn('ViewLive', room_code)
                self.assertNotIn('SpectatorFeed', room_code)
            self.assertTrue((mod / 'Extension.cs').exists())
            self.assertTrue((mod / 'DesktopSeat.cs').exists())
            self.assertTrue((mod / 'SeatConnection.cs').exists())
            self.assertTrue((mod / 'RoomProbe.cs').exists())
            self.assertTrue((mod / 'MayorBallot.cs').exists())
            self.assertTrue((mod / 'RoomMayors.cs').exists())
            self.assertTrue((mod / 'CloudImport.cs').exists())
            self.assertTrue((mod / 'CloudSave.cs').exists())
            self.assertIn('RoomClick(__instance, __0)', (mod / 'TABMP.MP/Mayors.cs').read_text())
            self.assertNotIn('RoomClick(', (root / 'mod/TABMP.LS2/TABMP.MP/Mayors.cs').read_text())
            self.assertFalse((mod / 'SeatDownload.cs').exists())
            self.assertFalse((mod / 'RoomTunnel.cs').exists())
            self.assertFalse((mod / 'CloudHost.cs').exists())
            project = ElementTree.parse(source / 'tools/EngineProbe/JoinRoom.csproj')
            client = {file.get('Include') for file in project.findall('.//Compile')}
            self.assertIn('CloudHost.cs', client)
            self.assertNotIn('CloudSave.cs', client)
            self.assertNotIn('CloudImport.cs', client)
            seat = (mod / 'TABMP.MP/Session.cs').read_text()
            self.assertIn('if (ReplayClock.Seat) Lock.Preload(new Dictionary<long, List<NetCommand>>(), -1L)', seat)
            self.assertIn('SaveFilter.Enforce = CloudImport.Active || ReplayClock.Seat ||', seat)
            self.assertIn('if (TryCloudLoad()) return;', seat)
            self.assertIn('?? _cloudSlot ?? RecSave', seat)
            self.assertIn('CloudImport.Creating && _replayLoadStarted', seat)
            self.assertIn('_runDir = CloudImport.Creating ? Cfg.Continue :', seat)
            guard = 'if (CloudImport.Creating && obj is true)'
            self.assertNotIn(guard, (root / 'mod/TABMP.LS2/TABMP.MP/Session.cs').read_text())
            self.assertEqual(seat.count(guard), 1)
            missing = seat.index('Game setup: map theme {Cfg.NewTheme}')
            self.assertLess(seat.index('if (CloudImport.Creating) Environment.Exit(3);', missing),
                            seat.index(guard))
            locked = seat.index('is locked for this account')
            self.assertIn('obj = false;', seat[seat.index(guard):locked])
            self.assertLess(locked, seat.index('SetProp(p, "ThemeType"'))
            cloud = (mod / 'CloudImport.cs').read_text()
            self.assertIn('Creating => Active && Phase == "new"', cloud)
            self.assertIn('cfg.NewTheme = Choice("theme", 1, 6);', cloud)
            self.assertIn('map.Theme != Cfg.NewTheme', cloud)
            recording = (mod / 'ProbeRecording.cs').read_text()
            self.assertIn('!CloudImport.ValidInput(cfg.Continue)', recording)
            self.assertLess(recording.index('CloudImport.TryPrepare(session)'), recording.index('SetLocalPaused(false)'))
            self.assertIn('if (ReplayClock.Seat) CheckSeatSaveDirectory(path);', seat)
            self.check_room_actions(mod, root / 'mod/TABMP.LS2')
            driver = (mod / 'TABMP.Sim/Driver.cs').read_text()
            # The original build, benchmark and followers never start the
            # room clock. Keep the existing sampling conditions unchanged.
            self.assertNotIn('roomTiming', (root / 'mod/TABMP.LS2/TABMP.Sim/Driver.cs').read_text())
            self.assertIn('var live = Session.Instance?.roomTiming;', driver)
            self.assertNotIn('Profiler.On = true;', driver)
            engine = (mod / 'TABMP.Game/Engine.cs').read_text()
            self.assertIn('SimContext.InvokeEventSlots(e, action, ref installed, ref context, ref stream);', engine)
            self.assertIn('SimContext.InvokeUnitHandlers(e, action, ref installed, ref context, ref stream);', engine)
            tiles = (mod / 'TABMP.Sim/TilePhase.cs').read_text()
            self.assertIn('ReferenceEquals(_update, SpritePull.OneAction) && SpritePull.UseFast', tiles)
            self.assertIn('SpritePull.RunFast(t);', tiles)
            step = (mod / 'TABMP.Sim/PhysicsStep.cs').read_text()
            self.assertIn('var field = BodyReadAhead();', step)
            self.assertEqual(step.count('_startUpdate(e);'), 2)
            self.assertIn('if (BodyWriteback.Enabled)', step)
            self.assertIn('BodyWriteback.Apply(bodies);\n\t\telse', step)
            self.assertEqual(step.count('b.OnNewPositionComputed();'), 1)
            self.assertTrue((mod / 'TABMP.Sim/BodyWriteback.cs').is_file())
            whole = step.split('public static void Whole(DXGame g)', 1)[1].split('public static void StartNative()', 1)[0]
            self.assertIn('bool profile = ReplayClock.Benchmark && Profiler.On;', whole)
            self.assertIn('bool measure = profile || live != null;', whole)
            self.assertIn('live?.StepTimes(prepared - start, solved - prepared, end - solved);', whole)
            self.assertEqual(re.findall(r'\b(Pre|Native|Post|RecordWholeStep)\(', whole),
                             ['Pre', 'Native', 'Post', 'RecordWholeStep'])
            self.assertEqual(whole.count('measure ? Profiler.T : 0'), 3)
            self.assertIn('if (profile) Profiler.RecordWholeStep(start, prepared, solved, end);', whole)
            profile = (mod / 'TABMP.Sim/Profiler.cs').read_text()
            self.assertIn('_wholeSteps = _prepareTime = _solveTime = _writeTime = 0L;', profile)
            self.assertIn('physics ms per synchronous step', profile)
            self.assertEqual(re.findall(r'live\?\.Split\(Session.RoomPhase\.(\w+)\);', driver),
                             ['Physics', 'Colony', 'Orders', 'Begin', 'Local', 'Tiles', 'Shared',
                              'Sprites', 'Systems', 'Paths', 'Interp', 'Checksum'])
            for phase, anchor in [('Physics', 'PhysicsBefore(g, s, i)'), ('Colony', 'LevelStats.Tick();'),
                                  ('Shared', 'RunPass(n, _tileUpdate);'), ('Paths', 'Paths.Process();'),
                                  ('Checksum', 'Checksum.Take(n);')]:
                self.assertLess(driver.index(anchor), driver.index('live?.Split(Session.RoomPhase.' + phase + ');'))
            self.assertLess(driver.index('DeferredRanFor = i;'), driver.index('s.SeatBoundary(i)'))
            self.assertLess(driver.index('s.SeatBoundary(i)'), driver.index('if (!ls.CanRun(i))'))
            join = driver.index('if (ReplayClock.SmoothSeat && !instance.AllowSeatExtra(i)) break;')
            self.assertLess(join, driver.index('SeatFrameStats.Part.Join'))
            self.assertLess(driver.index('SeatFrameStats.Part.Join'), driver.index('if (!Step(g, instance, @lock))'))
            for part in ('Join', 'Physics', 'Deferred', 'Orders'):
                self.assertEqual(driver.count('SeatFrameStats.Part.' + part), 1)
            self.assertIn('tick % 300 == 0L && !ReplayClock.SmoothSeat', seat)
            self.assertTrue((mod / 'SeatFrameStats.cs').is_file())
            self.assertTrue((mod / 'SeatFrameLimiter.cs').is_file())
            self.assertTrue((mod / 'SeatInterpolation.cs').is_file())
            self.assertIn('SeatFrameStats.TimeView(SeatFrameStats.Part.Capture)', (mod / 'TABMP.Sim/Smooth.cs').read_text())
            for file, parts in [('TABMP.MP/Replay.cs', ['Lookup', 'Diagnose', 'HudCall', 'HudCall']),
                                ('TABMP.MP/Builds.cs', ['Overlap', 'Site', 'Refund']),
                                ('TABMP.Sim/Driver.cs', ['Deferred', 'Dispatch'])]:
                code = (mod / file).read_text()
                self.assertEqual(code.count('OrderTrace.Measure('), len(parts))
                for part in set(parts):
                    self.assertEqual(code.count('OrderTrace.Part.' + part), parts.count(part))
                self.assertNotIn('OrderTrace', (root / 'mod/TABMP.LS2' / file).read_text())
            session = Path('TABMP.MP/Session.cs')
            for hook in ('ReplayClock.Streaming', 'ProbeSubmit', 'if (!ReplayClock.Benchmark) Lock.Preload'):
                self.assertIn(hook, (mod / session).read_text())
                self.assertNotIn(hook, (root / 'mod/TABMP.LS2' / session).read_text())
            self.assertIn('!ReplayClock.Benchmark', (mod / 'TABMP.Sim/Profiler.cs').read_text())
            self.assertIn('AuthorityBenchmark.NeedsSort', (mod / 'TABMP.Sim/Checksum.cs').read_text())
            for file, workers in [
                    ('TABMP.Sim/Driver.cs', ('_classify', '_shortClassify')),
                    ('TABMP.Sim/Checksum.cs', ('_fillChunk', '_shortFillChunk'))]:
                code = (mod / file).read_text()
                # The serial path plus every worker must preserve the engine type check.
                self.assertEqual(code.count('ReplayClock.IsUnit(dXEntity)'), 1 + len(workers))
                for worker in workers:
                    body = code.split(worker + ' = delegate(int ci)', 1)[1].split('\n\t}', 1)[0]
                    self.assertIn('ReplayClock.IsUnit(dXEntity)', body, worker)
                self.assertNotIn('ReplayClock.IsUnit', (root / 'mod/TABMP.LS2' / file).read_text())
            driver = Path('TABMP.Sim/Driver.cs')
            self.assertIn('AuthorityPhysicsDue(long i) => TickTime(i) - DXPhysicWorld.LastGameTimeUpdatePhysics',
                          (mod / driver).read_text())
            self.assertIn('!near && !_tileRev && _orderSeed == 0 && (ReplayClock.Optimize || ReplayClock.SmoothSeat)',
                          (mod / driver).read_text())
            self.assertNotIn('EntityChecks.ScheduleTiles', (root / 'mod/TABMP.LS2' / driver).read_text())
            self.assertIn('if (ReplayClock.Streaming && !ReplayClock.SmoothSeat) { RunTick(g, i); return true; }',
                          (mod / driver).read_text())
            self.assertIn('instance.SeatFrameBudget()', (mod / driver).read_text())
            self.assertIn('VisualWallMs = s.SeatVisualStart(wallNow)', (mod / driver).read_text())
            self.assertIn('!ReplayClock.Seat && !(ReplayClock.Streaming && PlayerRoom)', (mod / session).read_text())
            self.assertTrue((mod / 'SeatPacing.cs').is_file())
            smooth = Path('TABMP.Sim/Smooth.cs')
            self.assertIn('!ReplayClock.SmoothSeat || Driver.TicksRun == 0', (mod / smooth).read_text())
            self.assertIn('ReplayClock.SmoothSeat ? Driver.TickMs : MaxOffset', (mod / smooth).read_text())
            self.assertIn('ReplayClock.SmoothSeat ? instance.SeatPoseElapsed(Driver.WallMs - Driver.VisualWallMs)', (mod / smooth).read_text())
            self.assertNotIn('ReplayClock', (root / 'mod/TABMP.LS2' / smooth).read_text())
            self.assertNotIn('ReplayClock.Streaming', (root / 'mod/TABMP.LS2' / driver).read_text())
            deep = Path('TABMP.Sim/DeepState.cs')
            self.assertIn('ReplayClock.RestoringCheckpoint ?', (mod / deep).read_text())
            self.assertNotIn('ReplayClock', (root / 'mod/TABMP.LS2' / deep).read_text())
            bot = (mod / 'TABMP.MP/Bot.cs').read_text()
            self.assertIn('partial class Bot', bot)
            original_bot = (source / 'mod/TABMP.LS2/TABMP.MP/Bot.cs').read_text()
            self.assertNotIn('partial class Bot', original_bot)
            self.assertEqual((root / 'mod/TABMP.LS2/TABMP.MP/Bot.cs').read_text(), original_bot)
            for method in ('Build', 'Train'):
                action = bot.split('private static bool ' + method + '(', 1)[1].split('\n\t}', 1)[0]
                self.assertIn('if (!QueueProbeHud(s, cmd, snap)) return false;', action)
                self.assertNotIn('QueueCommand(', action)
            submit = bot.split('private static bool QueueProbeHud(', 1)[1].split('\n\t}', 1)[0]
            self.assertIn('byte[] data = snap.Serialize();', submit)
            self.assertIn('if (ReplayClock.TestSeat && ReplayClock.NativeSeat && '
                          '!NativeSlot.Bind(cmd, snap, ref data)) return false; '
                          's.QueueCommand(CmdKind.HudExecute, data);', ' '.join(submit.split()))
            self.assertNotIn('Feedback', submit)
            self.assertNotIn('SubmitNativeHud', submit)
            self.assertIn('s.QueueCommand(CmdKind.HudRightClick, snap.Serialize());', bot)
            self.assertEqual((mod / 'TABMP/Boot.cs').read_text(encoding='utf-8').count('ReplayClock.Install(cfg);'), 1)
            ref = ElementTree.parse(mod / 'TABMP.LS2.csproj').findtext('.//HintPath')
            self.assertEqual((mod / ref.replace('$(MSBuildThisFileDirectory)', '')).resolve(),
                             (root / 'refs/DXVision.woven.dll').resolve())

    def check_room_actions(self, mod, original):
        # A room reuses the LAN capture and replay code even though its
        # opening state was loaded as a replay. Only local clicks are sent.
        queue = (mod / 'TABMP.MP/Queue.cs').read_text()
        patches = (mod / 'TABMP/Patches.cs').read_text()
        desktop = (mod / 'DesktopSeat.cs').read_text()
        session = (mod / 'TABMP.MP/Session.cs').read_text()
        self.assertNotIn('BlockSeatCancel', queue + desktop)
        self.assertIn('if (!SeatCancelInstalled || !SeatRepairInstalled)', desktop)
        self.assertIn('Queue.Patch(_h);\n\t\t\tSession.SeatCancelInstalled = true;', patches)
        self.assertIn('Pre("RepairAll_Prefix"));\n\t\t\tSession.SeatRepairInstalled = true;', patches)
        self.assertIn('if (ReplayClock.Seat && !Replay.Active && !SimContext.InSim) '
                      'return s?.AcceptSeatOrders != true;', session)
        self.assertIn('Lock != null && ProbeSubmit != null', desktop)
        self.assertIn('Session.LockstepRunning && !Replay.Active && !SimContext.InSim', queue)
        self.assertIn('return ReplayClock.Seat || !(Session.Instance?.Replaying ?? true);', queue)
        self.assertEqual(queue.count('if (Session.OrdersOnHold)'), 2)
        self.assertIn('Queue_(__instance, -1, current: true)', queue)
        self.assertIn('Queue_(__instance, __0, current: false)', queue)
        capture = queue.split('private static bool Queue_(', 1)[1].split('private static object SafeCurrent', 1)[0]
        self.assertLess(capture.index('try'), capture.index('Identity(current ?'))
        self.assertIn('Session.Instance.QueueCommand(CmdKind.CancelOrder, memoryStream.ToArray());', capture)
        self.assertEqual(capture.count('return !ReplayClock.Seat;'), 2)
        self.assertNotIn('return true;', capture)
        repair = patches.split('private static bool RepairAll_Prefix()', 1)[1].split('private static string SlotText', 1)[0]
        self.assertIn('if (Session.OrdersOnHold)', repair)
        self.assertIn('if (!Session.LockstepRunning || Replay.Active)', repair)
        self.assertIn('Session.Instance.QueueCommand(CmdKind.RepairAll, new byte[0]);', repair)
        self.assertEqual(patches.count('return !ReplayClock.Seat;'), 3)
        self.assertIn('return !ReplayClock.Seat;', repair)
        for file in ('TABMP.MP/Queue.cs', 'TABMP/Patches.cs'):
            self.assertNotIn('ReplayClock.Seat', (original / file).read_text())
        execute = 'public static void Execute(byte[] data)'
        observed = re.sub(r'(?m)^\t+NativeDispatch\.Reject\(NativeDispatch\.Reason\.\w+\);\n',
                          '', queue.split(execute, 1)[1])
        native = '\t\t\tif (ReplayClock.Native) { ExecuteBound(obj, num2, text); return; }\n'
        self.assertEqual(observed.count(native), 1)
        self.assertLess(observed.index(native), observed.index('if (num2 < 0)'))
        observed = observed.replace(native, '')
        self.assertEqual(observed, (original / 'TABMP.MP/Queue.cs').read_text().split(execute, 1)[1])
