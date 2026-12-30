"""Prepare a separate diagnostic build tree without changing the regular Mod."""

import shutil
import tempfile
from pathlib import Path
import prepare_handlers
import prepare_input
import prepare_shared
import prepare_reseed
import prepare_physops
import prepare_body_lookahead
import prepare_plainread
import prepare_sharedloop
import prepare_event_slots
import prepare_sprite_loop
import prepare_coverage_scan
import prepare_queue
import prepare_snapshot
import prepare_interpolation
import prepare_workers
import prepare_localperf
import prepare_checksum
import prepare_tileperf
import prepare_animationperf
import prepare_end
import prepare_dispatch
import prepare_orderlog
import prepare_hiteffects
import prepare_power
import prepare_paths
import prepare_deferred
import prepare_enhancers
import prepare_phases


def prepare(root):
    mod = root / 'mod' / 'TABMP.LS2'
    boot = (mod / 'TABMP' / 'Boot.cs').read_text(encoding='utf-8')
    anchor = 'private static void InstallHarness(Assembly game, Config cfg)'
    prefix, body = boot.split(anchor)
    hook = 'Patches.Install();'
    if body.count(hook) != 1:
        raise ValueError('Expected one patch installation in InstallHarness')
    probes = ('SceneDrawProbe', 'ReplayClock')
    body = body.replace(hook, hook + ''.join(f'\n\t\t{name}.Install(cfg);' for name in probes))

    output = root / 'dist'
    output.mkdir(exist_ok=True)
    project = Path(tempfile.mkdtemp(prefix='engine-probe-', dir=output))
    for name in ('TABMP.LS2', 'TABMP.LS2.Launcher'):
        shutil.copytree(root / 'mod' / name, project / 'mod' / name,
                        ignore=shutil.ignore_patterns('bin', 'obj', 'logs', 'runs'))

    lab = project / 'mod' / 'TABMP.LS2'
    (lab / 'TABMP' / 'Boot.cs').write_text(prefix + anchor + body, encoding='utf-8')
    for name in (*probes, 'NullPlatform', 'ProbeRecording', 'ProbeSnapshots', 'Continuation', 'AuthorityProbe',
                 'AuthorityWire', 'AuthorityBenchmark', 'ViewDelta', 'ViewTrace', 'ViewLive', 'SpectatorFeed', 'SpectatorStats', 'EntityChecks', 'OrderTrace', 'Extension',
                 'AuthorityPacing', 'SeatPacing', 'SeatFrameStats', 'SeatFrameLimiter',
                 'DesktopSeat', 'SeatConnection', 'EdgeRepairStream', 'RoomProbe', 'MayorBallot', 'RoomMayors',
                 'CloudImport', 'CloudSave', 'RoomPassword', 'ResumeStream', 'FrozenStats', 'FrozenDisplay',
                 'NativePacket', 'NativeColony', 'NativeVisual', 'NativeWalls', 'NativeZombieAudio', 'NativeInfection', 'NativeGrid', 'NativeOrders', 'NativeOrderBinding', 'NativeSlot',
                 'NativeEvents', 'NativeNoticeText', 'NativeEffects', 'NativeWonder', 'NativeEnd', 'NativeResult',
                 'NativeScore', 'NativeMusic', 'NativeAmbience',
                 'NativeReturns', 'NativeRecall', 'RouteBatch', 'RouteHeap',
                 'NativeAnimation', 'NativeCamera', 'NativePlayTest', 'NativeMayors', 'NativeWorld', 'NativeDecode', 'NativePacing', 'NativeSeat', 'NativeRecovery',
                 'NativeSelection', 'NativeSupply', 'NativeMinimap', 'NativeArmyCounters', 'NativeSocial', 'NativeParticipants', 'NativePreferences',
                 'NativeFanout', 'NativeWarnings', 'NativeFire', 'FireClock', 'NativePower', 'NativeGarrison', 'CloudSnapshot'):
        shutil.copyfile(root / 'tools' / 'EngineProbe' / f'{name}.cs', lab / f'{name}.cs')

    # Reuse the normal bot's order builders, without running its co-op timers.
    bot = lab / 'TABMP.MP' / 'Bot.cs'
    text = bot.read_text(encoding='utf-8')
    declaration = 'public static class Bot\n{'
    if text.count(declaration) != 1:
        raise ValueError('Expected one Bot declaration')
    # The headless seat queues Build and Train directly, bypassing the HUD
    # capture path. Bind the chosen offer while the same command is selected.
    # Keep QueueCommand so tests do not play local feedback or update the UI.
    queue_hud = 's.QueueCommand(CmdKind.HudExecute, snap.Serialize());'
    if text.count(queue_hud) != 2:
        raise ValueError('Expected Bot.Build and Bot.Train HUD orders')
    text = text.replace(queue_hud, 'if (!QueueProbeHud(s, cmd, snap)) return false;')
    text = text.replace(declaration, '''public static partial class Bot
{
	private static bool QueueProbeHud(Session s, object cmd, HudSnapshot snap)
	{
		byte[] data = snap.Serialize();
		if (ReplayClock.TestSeat && ReplayClock.NativeSeat && !NativeSlot.Bind(cmd, snap, ref data))
			return false;
		s.QueueCommand(CmdKind.HudExecute, data);
		return true;
	}
''')
    bot.write_text(text, encoding='utf-8')

    # Reuse the normal save loader and HUD builders. Streaming starts with no
    # recorded commands or hashes and releases only one completed tick at a time.
    session = lab / 'TABMP.MP' / 'Session.cs'
    text = session.read_text(encoding='utf-8')
    for anchor, extra in [
        ('_lastTick = ((_refHashes.Count == 0) ? (-1) : _refHashes.Keys.Max());',
         'if (ReplayClock.Streaming) _lastTick = AuthorityWire.Bound(Cfg.MaxTicks) - 1;'),
        ('public void QueueCommand(CmdKind kind, byte[] data)\n\t{',
         'if (ReplayClock.Display) { OrderHeld("display"); return; }\n\t\t'
         'if (ProbeSubmit != null) { ProbeSubmit(kind, data); return; }'),
        ('private void StartContinueLoad()\n\t{', 'if (TryFrozenLoad()) return;\n\t\tif (TryCloudLoad()) return;'),
    ]:
        if text.count(anchor) != 1:
            raise ValueError(f'Expected one Session hook for {anchor}')
        text = text.replace(anchor, anchor + '\n\t\t' + extra)
    session.write_text(text, encoding='utf-8')

    def patch_once(path, old, new):
        text = path.read_text(encoding='utf-8')
        if text.count(old) != 1:
            raise ValueError(f'Unexpected {path.name} hook: {old}')
        path.write_text(text.replace(old, new), encoding='utf-8')

    # A live room checks every hash against the incoming frame directly.
    # Do not serialize the replay-only buckets, globals and world snapshots
    # indefinitely. Retain the boundary count and the normal Checksum ring.
    patch_once(session, 'Checksum.Snapshot snap = Checksum.Get(tick);',
               'if (ReplayClock.Unlimited) { _compared++; return; }\n\t\tChecksum.Snapshot snap = Checksum.Get(tick);')

    # Supply commands to the benchmark one tick at a time via AuthorityStep.
    preload = 'Lock.Preload(_refCmds.Where('
    patch_once(session, preload,
               'if (ReplayClock.Seat) Lock.Preload(new Dictionary<long, List<NetCommand>>(), -1L);\n'
               '\t\telse if (!ReplayClock.Benchmark) ' + preload)

    # A seat loads a replay's initial world but has no precommitted frames.
    # Never fall through to the replay's success path on disconnect or quit.
    def before(file, anchor, code, tabs=3):
        patch_once(file, anchor, code + '\n' + '\t' * tabs + anchor)

    # The room reuses the native shared-colony window and between-ticks
    # dispatcher. Offline recordings and ordinary LAN votes keep their hooks.
    mayors = lab / 'TABMP.MP/Mayors.cs'
    parameters = lab / 'TABMP.MP/ColonyParams.cs'
    for kind, source in (('DXEntity', 'g.EntitiesOfType(t)'), ('T', 'g.EntitiesOfType<T>()')):
        line = f'IEnumerable<{kind}> enumerable = {source};'
        patch_once(parameters, line,
                   f'if (NativeMayors.ParametersOnly) return Array.Empty<{kind}>();\n\t\t' + line)
    # A display-only client borrows the loader but must never enter its
    # record, replay or game simulation paths, even during the first frame.
    before(session, 'if (!Recording && _preloadsLeft > 0)',
           'if (ReplayClock.Display) { BeginFrozen(); return; }')
    before(session, 'else if (Recording && State != SessionState.Saving && State != SessionState.Loading)',
           'else if (ReplayClock.Display) FailSeat(new InvalidDataException("Unexpected display load"));', 2)
    before(session, 'End("left the level");', 'if (ReplayClock.Display) FailSeat(new InvalidOperationException("Display closed before the report"));')
    before(session, 'if (CatchingUp)\n\t\t{\n\t\t\tif (_replay != null && DXGame.Current.Paused)',
           'if (ReplayClock.Display || ReplayClock.NativeSeat) return;', 2)
    before(session, 'if (DateTime.UtcNow < _holdNoticeAt)', 'if (ReplayClock.Display) return;', 2)
    # A cold graphics driver can still be creating textures when the regular
    # menu retry fires. Never queue a second load over a private scene.
    before(session, 'if (_loadRetries++ >= 2)',
           'if (ReplayClock.Display || ReplayClock.NativeSeat) { '
           'FailSeat(new TimeoutException("Display load timed out")); return; }', 2)
    patch_once(session, 'Now - _loadRequestedAt < 45000.0',
               'Now - _loadRequestedAt < (ReplayClock.Display || ReplayClock.NativeSeat ? 240000.0 : 45000.0)')
    patch_once(session, 'if (Recording && _runDir != null)',
               'if (Recording && !ReplayClock.Display && _runDir != null)')
    before(mayors, 'if (Session.Instance.CatchingUp) return false;', 'if (ReplayClock.Display) return false;', 2)
    patch_once(mayors, 'public static class Mayors\n', 'public static partial class Mayors\n')
    before(mayors, 'yield return item;', 'foreach (var op in OfferPatch(item)) yield return op;')
    patch_once(lab / 'TABMP.MP/Lockstep.cs', 'public sealed class Lockstep : ILockstep',
               'public sealed partial class Lockstep : ILockstep')
    patch_once(lab / 'TABMP.MP/Feedback.cs', 'Session.Instance != null && !Session.Instance.Replaying',
               'Session.Instance != null && (ReplayClock.NativeSeat || !Session.Instance.Replaying)')
    patch_once(lab / 'TABMP.MP/OrderMarkers.cs', 'Session.Instance != null && Session.Instance.Coop',
               'Session.Instance != null && (ReplayClock.NativeSeat || Session.Instance.Coop)')
    # Keep the solo simulation slot untouched. Names, colours, map pings
    # and build previews use the zero-based index of the actual sender.
    patch_once(session, 'public string PlayerNameOf(int slot)\n\t{',
               'public string PlayerNameOf(int slot)\n\t{\n\t\tif (ReplayClock.NativeSeat) return NativeName(slot);')
    patch_once(session, 'public void OnLocalPauseChanged(bool paused)\n\t{',
               'public void OnLocalPauseChanged(bool paused)\n\t{\n'
               '\t\tif (ReplayClock.NativeSeat) { NativePause(paused); return; }')
    patch_once(lab / 'TABMP/Overlay.cs', '_listShown && instance != null && instance.Coop) ? instance.PlayerListText()',
               '_listShown && instance != null && (instance.Coop || ReplayClock.NativeSeat)) ? '
               '(ReplayClock.NativeSeat ? instance.NativePlayerList() : instance.PlayerListText())')
    pings = lab / 'TABMP/Pings.cs'
    patch_once(pings, 'instance.Replaying || _broken', '(instance.Replaying && !ReplayClock.NativeSeat) || _broken')
    patch_once(pings, 'Show(instance.Me, pointF.Value, own: true);',
               'Show(ReplayClock.NativeSeat ? instance.NativeIndex : instance.Me, pointF.Value, own: true);\n'
               '\t\t\t\t\t\tif (ReplayClock.NativeSeat) instance.NativePing(pointF.Value);')
    ghosts = lab / 'TABMP.MP/Ghosts.cs'
    patch_once(ghosts, 'item.Key == s.Me)', 'item.Key == (ReplayClock.NativeSeat ? s.NativeIndex : s.Me))')
    patch_once(ghosts, 's.CoopSendGhost(s.Me,',
               'if (ReplayClock.NativeSeat) s.NativeGhost(s2.On, s2.Area, s2.Valid, s2.Bad0, s2.Bad1);\n'
               '\t\t\telse s.CoopSendGhost(s.Me,')
    before(mayors, 'if (Session.Instance.CatchingUp) return false;',
           'if (ReplayClock.Seat) { RoomClick(__instance, __0); return false; }', 2)
    # The ordinary game catches errors from its choice callback. A room
    # cannot acknowledge the decision unless the native callback succeeded.
    before(mayors, 'Log.Error("ChooseMayor apply failed", ex2.InnerException ?? ex2);',
           'if (ReplayClock.Streaming) { Replay.Active = active; throw; }')
    before(session, 'Log.Error("Between-ticks event failed", e);',
           'if (ReplayClock.Streaming && c.Kind == (ushort)CmdKind.ChooseMayor) throw;', 4)
    # A room ZIP is an external input even though it uses the replay loader.
    patch_once(session, 'private string ReplaySlot => _restoring?.Save.Name ?? RecSave;',
               'private string ReplaySlot => _restoring?.Save.Name ?? _cloudSlot ?? RecSave;')
    patch_once(session, 'if (_autoDone || Cfg.Mode != Mode.Host ||',
               'if (_autoDone || (Cfg.Mode != Mode.Host && !(CloudImport.Creating && _replayLoadStarted)) ||')
    patch_once(session, '_runDir = Path.Combine(RunsDir(), "rec-" + text +',
               '_runDir = CloudImport.Creating ? Cfg.Continue : Path.Combine(RunsDir(), "rec-" + text +')
    # Each offline generator has a fresh profile. Its survival progression
    # does not belong to the host. Only ignore that room-local admission
    # check for a validated new map. Never mutate the game account or theme.
    patch_once(session, 'object obj = Prop(theme, "Locked");',
               'object obj = Prop(theme, "Locked");\n'
               '\t\t\tif (CloudImport.Creating && obj is true)\n'
               '\t\t\t{\n'
               '\t\t\t\tLog.Info($"CLOUD MAP using selected theme={Cfg.NewTheme} despite fresh profile");\n'
               '\t\t\t\tobj = false;\n'
               '\t\t\t}')
    for error in ('Log.Warn($"Game setup: map theme {Cfg.NewTheme}',
                  'Log.Error("Game setup: starting the new game failed",',
                  'Log.Error("Saving the start state failed",'):
        line, = (line for line in session.read_text(encoding='utf-8').splitlines()
                 if line.lstrip().startswith(error))
        patch_once(session, line, line + '\n' + line[:len(line)-len(line.lstrip())] +
                   'if (CloudImport.Creating) Environment.Exit(3);')
    save_filter = lab / 'TABMP.Net/SaveFilter.cs'
    patch_once(save_filter, 'public static volatile bool Enforce;',
               'internal static bool Installed;\n\tpublic static volatile bool Enforce;')
    before(save_filter, 'Log.Info("Save filter: installed', 'Installed = true;', 2)
    patch_once(session, 'SaveFilter.Enforce = IsClient && Cfg.SaveFilter;',
               'SaveFilter.Enforce = CloudImport.Active || ReplayClock.Seat || (IsClient && Cfg.SaveFilter);')
    before(session, 'Log.Error("Loading failed", ex.InnerException ?? ex);',
           'if (ReplayClock.Seat || CloudImport.Active) FailSeat(ex.InnerException ?? ex);')
    before(session, 'SetStatus("Loading the start state failed',
           'if (ReplayClock.Seat || CloudImport.Active) FailSeat(new TimeoutException("Seat load timed out"));')
    before(session, 'Log.Error("Applying the recorded start state failed", ex);',
           'if (ReplayClock.Seat) FailSeat(ex);')
    patch_once(session, 'if (_replay != null && (missing != 0 || extra != 0))',
               'if ((_replay != null || ReplayClock.Seat) && (missing != 0 || extra != 0))')
    before(session, 'Log.Info("World grid vs the recording: " + text4);',
           'if (ReplayClock.Seat && (text4.Contains("missing or") || text4.Contains("not fixed") || '
           'text4.Contains("no terrain resource map") || !text4.Contains(": grid "))) '
           'throw new InvalidDataException("Incompatible seat grid: " + text4);')
    before(session, 'CopyStartFile(Path.Combine(_recDir, "session.zxsav"),',
           'if (ReplayClock.Seat) CheckSeatSaveDirectory(path);', 4)
    patch_once(session, 'File.Copy(src, dst, overwrite: true);',
               'File.Copy(src, dst, overwrite: !ReplayClock.Seat);')
    before(session, 'Log.Error("Reading the recording failed", ex);',
           'if (ReplayClock.Seat) FailSeat(ex);')
    before(session, 'long num = Math.Min(_lastTick, _stopAt);',
           'if (ReplayClock.Seat) return;')
    before(session, 'ShowNotice($"TABMP REPLAY of ',
           'if (ReplayClock.Seat) return;', 2)
    before(session, 'if (s == null || !s.Coop || s.Replaying || Replay.Active || SimContext.InSim)',
           'if (ReplayClock.Seat && !Replay.Active && !SimContext.InSim) return s?.AcceptSeatOrders != true;')
    patch_once(session, 'if (State == SessionState.Running && Replaying)',
               'if (State == SessionState.Running && Replaying && !ReplayClock.Seat)')
    patch_once(session, 'private void End(string why)\n\t{',
               'private void End(string why)\n\t{\n\t\tif (ReplayClock.Seat) CloseSeat();')
    before(lab / 'TABMP/Overlay.cs', 'StringBuilder stringBuilder = new StringBuilder();',
           'if (ReplayClock.Seat) return instance.SeatStatus;', 2)
    # Only the smooth desktop's compact status line needs a smaller texture.
    # Notices, the player list, and the classic two-line status keep their size.
    patch_once(lab / 'TABMP/Overlay.cs', '_infoW = 560f * _scale;',
               '_infoW = (ReplayClock.SmoothSeat ? 360f : 560f) * _scale;')
    # The multi-colony notice filter cannot wrap GOG's veteran method.
    # Colonies.InstallEarly precedes ReplayClock.Install, so consult the
    # launch mode here. Ordinary recordings and benchmarks keep their hooks.
    before(lab / 'TABMP.MP/ColonyHud.cs', 'MethodInfo methodInfo4 = G.M(item3);',
           'if (item3 == "ZX.Entities.Human::method_41" &&\n'
           '\t\t\t\t\t(System.Environment.GetEnvironmentVariable("TABMP_ENGINE_PROBE") switch\n'
           '\t\t\t\t\t{\n'
           '\t\t\t\t\t\t"desktop-authority" or "headless-seat" or "headless-authority" or "desktop-frozen" => true,\n'
           '\t\t\t\t\t\t"headless-record" => System.Environment.GetEnvironmentVariable("TABMP_CLOUD_IMPORT") '
           'is "new" or "convert" or "prepare",\n'
           '\t\t\t\t\t\t"headless-benchmark" => System.Environment.GetEnvironmentVariable("TABMP_PROBE_NATIVE") == "1",\n'
           '\t\t\t\t\t\t_ => false\n'
           '\t\t\t\t\t})) continue;', 4)
    # Patches.Install logs individual Harmony failures and continues. A seat
    # must never start with a local-only cancel or repair button.
    patches = lab / 'TABMP/Patches.cs'
    for hook, flag in [('Queue.Patch(_h);', 'SeatCancelInstalled'),
                       ('_h.Patch(Hud.ExecuteCommand, Pre("HudExecute_Prefix"));', 'FrozenExecuteInstalled'),
                       ('_h.Patch(Hud.RightClick, Pre("HudRightClick_Prefix"));', 'FrozenRightInstalled'),
                       ('_h.Patch(AccessTools.Method(typeof(DXGame), "UpdateGameLogic"), Pre("UpdateGameLogic_Prefix"));',
                        'FrozenLogicInstalled'),
                       ('_h.Patch(AccessTools.Method(typeof(DXGame), "LoadPhysics"), Pre("LoadPhysics_Prefix"));',
                        'FrozenPhysicsInstalled'),
                       ('_h.Patch(Hud.RepairAll, Pre("RepairAll_Prefix"));', 'SeatRepairInstalled')]:
        patch_once(patches, hook, hook + '\n\t\t\tSession.' + flag + ' = true;')
    patch_once(patches, 'Log.Error("Driver.OnFrame", e);',
               'Log.Error("Driver.OnFrame", e);\n\t\t\tif (ReplayClock.Display || ReplayClock.NativeSeat) System.Environment.Exit(3);')
    # The seat loads a replay but takes live clicks. Keep the original
    # OrdersOnHold, Replay.Active and SimContext.InSim guards, the LAN
    # serializer and the LAN identity match on replay. Resolve the order inside
    # the capture try block in case it disappeared while reading the queue.
    queue = lab / 'TABMP.MP/Queue.cs'
    patch_once(queue, 'return !(Session.Instance?.Replaying ?? true);',
               'return ReplayClock.Seat || !(Session.Instance?.Replaying ?? true);')
    patch_once(queue, 'Queue_(__instance, -1, Identity(SafeCurrent(__instance)))',
               'Queue_(__instance, -1, current: true)')
    patch_once(queue, 'Queue_(__instance, __0, Identity(OrderCommand(__instance, __0)))',
               'Queue_(__instance, __0, current: false)')
    patch_once(queue, 'Queue_(object commandable, int index, string what)',
               'Queue_(object commandable, int index, bool current)')
    before(queue, 'DXEntity dXEntity = (commandable as DXComponent)?.Entity;',
           'string what = Identity(current ? SafeCurrent(commandable) : OrderCommand(commandable, index));')
    for failure in ('if (dXEntity == null)\n\t\t\t{\n\t\t\t\t', 'Log.Error("CancelOrder capture failed", e);\n\t\t\t'):
        patch_once(queue, failure + 'return true;', failure + 'return !ReplayClock.Seat;')
    for action in ('HudExecute', 'HudRightClick', 'RepairAll'):
        error = f'Log.Error("{action} capture failed", e);\n\t\t\treturn '
        patch_once(patches, error + 'true;', error + '!ReplayClock.Seat;')
    # Room seats verify every tick and retain their own start/end snapshots.
    # They never consume the replay's extra deflated history, which otherwise
    # runs synchronously on the game thread every second.
    patch_once(session, 'bool flag = tick % 30 == 0;',
               'bool flag = tick % 30 == 0 && !ReplayClock.Seat && !(ReplayClock.Streaming && PlayerRoom)'
               ' && !AuthorityBenchmark.RoomTiming;')
    # The final type table is still written on exit. Don't rewrite it on
    # the desktop's main thread every 10 seconds during the live session.
    patch_once(session, 'if (tick % 300 == 0L)\n\t\t{\n\t\t\tWriteTypes();',
               'if (tick % 300 == 0L && !ReplayClock.SmoothSeat)\n\t\t{\n\t\t\tWriteTypes();')
    # The normal profiler switches to serial entity updates every tenth tick.
    # Retain phase timing but keep the original path on every benchmark tick.
    patch_once(lab / 'TABMP.Sim/Profiler.cs', 'Sample = On && n % 10 == 5;',
               'Sample = On && !ReplayClock.Benchmark && n % 10 == 5;')
    sort = 'Array.Sort(array, 0, num, _byId);'
    patch_once(lab / 'TABMP.Sim/Checksum.cs', sort,
               'if (TABMP.MP.AuthorityBenchmark.NeedsSort(array, num)) ' + sort)
    checksum = lab / 'TABMP.Sim/Checksum.cs'
    before(checksum, 'int[,] array2 = array;',
           'if (ReplayClock.Optimize || ReplayClock.SmoothSeat) return TABMP.MP.EntityChecks.Activity(array);', 2)
    patch_once(checksum, 'new List<long> { SimContext.NextId }',
               'new List<long>(Math.Max(128, GlobalNames.Length)) { SimContext.NextId }')
    for value in ('value2', 'value5'):
        patch_once(checksum, f'BitConverter.ToInt32(BitConverter.GetBytes({value}), 0)',
                   f'unchecked((int)Bits({value}))')
    # Type hashes are constant for the lifetime of the loaded game. Register
    # first use through the original lock, including the diagnostic type name.
    # Avoid contending on the global dictionary once a worker knows this type.
    patch_once(lab / 'TABMP.Sim/Checksum.cs', 'private static int TypeHash(Type t)', '''[ThreadStatic]
    private static Dictionary<Type, int> _workerTypeHashes;

    private static int TypeHash(Type t)
    {
        if (!ReplayClock.Optimize && !ReplayClock.SmoothSeat) return RegisterTypeHash(t);
        var hashes = _workerTypeHashes ??= new Dictionary<Type, int>();
        if (!hashes.TryGetValue(t, out int value)) hashes[t] = value = RegisterTypeHash(t);
        return value;
    }

    private static int RegisterTypeHash(Type t)''')
    prepare_workers.apply(lab)
    prepare_handlers.apply(lab)
    prepare_input.apply(lab)
    prepare_shared.apply(lab)
    prepare_reseed.apply(lab)
    prepare_snapshot.apply(lab)
    # A large capture or room admission can legitimately have no game
    # frames for 30s. Don't suspend the Wine engine from the watchdog.
    before(lab / 'TABMP/Diag.cs', 'string text = "?";',
           'if (TABMP.MP.CloudImport.Active || ReplayClock.Streaming)\n'
           '\t\t{\n\t\t\tLog.Warn($"No game frame for {num2:0} s, main thread left running");\n'
           '\t\t\treturn;\n\t\t}', 2)
    # Use the compiled type check only after clock takeover in a tuned run.
    # The classifier and checksum each have a serial and a tiled path.
    check = 'Hud.ZXEntityType.IsInstanceOfType(dXEntity)'
    fast = f'(ReplayClock.IsUnit != null ? ReplayClock.IsUnit(dXEntity) : {check})'
    for name in ('Driver', 'Checksum'):
        path = lab / 'TABMP.Sim' / f'{name}.cs'
        text = path.read_text(encoding='utf-8')
        if text.count(check) != 2:
            raise ValueError(f'Unexpected type checks in {path.name}')
        path.write_text(text.replace(check, fast), encoding='utf-8')

    # Only the desktop seat can interpolate an unpaced replay. Leave physics
    # synchronous and cap the visual offset at the next simulated tick.
    smooth = lab / 'TABMP.Sim/Smooth.cs'
    patch_once(smooth, 'instance == null || instance.Unpaced || Driver.InTick',
               'instance == null || Driver.InTick || (instance.Unpaced && '
               '(!ReplayClock.SmoothSeat || Driver.TicksRun == 0))')
    patch_once(smooth, 'Math.Min(MaxOffset,',
               'Math.Min(ReplayClock.SmoothSeat ? Driver.TickMs : MaxOffset,')
    elapsed = '(Driver.WallMs - Driver.VisualWallMs)'
    patch_once(smooth, elapsed, f'(ReplayClock.SmoothSeat ? instance.SeatPoseElapsed{elapsed} : {elapsed})')
    prepare_interpolation.apply(lab)
    for method, phase in [('Begin_Prefix', 'Capture'), ('End', 'Restore')]:
        entry = f'public static void {method}()\n\t{{'
        patch_once(smooth, entry, entry +
                   f'\n\t\tusing var measure = SeatFrameStats.TimeView(SeatFrameStats.Part.{phase});')
    # Leave normal replay unchanged as an independent check of the journal.
    driver = lab / 'TABMP.Sim' / 'Driver.cs'
    patch_once(driver, 'instance.LateUpdate();',
               'instance.LateUpdate();\n\t\tif (ReplayClock.Display) { instance.DisplayFrame(g); return; }\n'
               '\t\tif (ReplayClock.NativeSeat) { if (Session.LockstepRunning) instance.NativeFrame(g); return; }')
    before(driver, 'if (@lock is CatchUpReplay) num = 4;',
           'if (ReplayClock.Seat) num = instance.SeatFrameBudget();')
    join = 'Engine.WaitForGameLogic.Invoke(g, null);'
    patch_once(driver, '\t\t\t\t\t' + join,
               '\t\t\t\t\tif (ReplayClock.SmoothSeat && !instance.AllowSeatExtra(i)) break;\n'
               '\t\t\t\t\tusing (instance.SeatStats.Measure(SeatFrameStats.Part.Join)) ' + join)
    # Attribute the synchronous parts excluded from Driver.LastTickMs.
    # Measurements are dormant until the first verified desktop frame.
    patch_once(driver, '\n\t\tDeferred.RunDue(i);\n',
               '\n\t\tusing (s.SeatStats.Measure(SeatFrameStats.Part.Deferred)) Deferred.RunDue(i);\n')
    before(driver, 'if (_physicsDoneFor != i && PhysicsBefore(g, s, i))',
           'using (s.SeatStats.Measure(SeatFrameStats.Part.Physics))', 2)
    before(driver, 'foreach (NetCommand item in list)',
           'using (s.SeatStats.Measure(SeatFrameStats.Part.Orders))', 2)
    patch_once(lab / 'TABMP/Patches.cs', 'Overlay.Update(__instance);',
               'var stats = ReplayClock.Seat ? Session.Instance?.SeatStats : null;\n'
               '\t\t\tstats?.EndDriver(Driver.WallMs);\n'
               '\t\t\tOverlay.Update(__instance);\n'
               '\t\t\tstats?.EndOverlay(Driver.WallMs);')
    patch_once(driver, 'DeferredRanFor = i;',
               'DeferredRanFor = i;\n\t\tif (ReplayClock.Seat && !s.SeatBoundary(i)) return false;\n'
               '\t\tif (s.Replaying && ls is Lockstep roomQueue && Mayors.RoomRound > 0) '
               's.RoomBetweenTicks(i, roomQueue);')
    before(driver, 'List<NetCommand> list = ls.Take(i);',
           'if (ReplayClock.SmoothSeat) VisualWallMs = s.SeatVisualStart(wallNow);', 2)
    # Reuse the driver's actual physics threshold, including the tolerance.
    # Looking ahead must not consume a step or advance the game clock.
    condition = 'tickTime - DXPhysicWorld.LastGameTimeUpdatePhysics >= 83.33323333333333'
    if driver.read_text(encoding='utf-8').count(f'while ({condition})') != 1:
        raise ValueError('Unexpected physics cadence')
    tick_time = 'private static double TickTime(long i)'
    patch_once(driver, tick_time, 'internal static bool AuthorityPhysicsDue(long i) => '
               + condition.replace('tickTime', 'TickTime(i)') + ';\n\n\t' + tick_time)
    # Trace only the synchronous order path. Site/refund timings are nested
    # inside the game's HUD call. The driver can dispatch several orders per tick.
    replay = lab / 'TABMP.MP' / 'Replay.cs'
    builds = lab / 'TABMP.MP' / 'Builds.cs'
    patch_once(driver, 'Replay.Execute(item, s.Me);',
               'OrderTrace.Begin(i, item);\n\t\t\t\t\tusing (OrderTrace.Measure(OrderTrace.Part.Dispatch)) Replay.Execute(item, s.DispatchPlayer);')
    patch_once(driver, '\n\t\t\tDeferred.RunDue(i);\n',
               '\n\t\t\tusing (OrderTrace.Measure(OrderTrace.Part.Deferred)) Deferred.RunDue(i);\n\t\t\tOrderTrace.End();\n')
    for part, call in (
        ('Lookup', 'Hud.F_Command.SetValue(obj, Hud.CommandFromId(s.CommandId, list));'),
        ('Diagnose', 'Diagnose(obj, list, s);'),
        ('HudCall', 'Hud.ExecuteCommand.Invoke(obj, new object[1] { s.Flag });'),
        ('HudCall', 'Hud.RightClick.Invoke(obj, new object[1]);'),
    ):
        patch_once(replay, call, f'using (OrderTrace.Measure(OrderTrace.Part.{part})) {call}')
    patch_once(replay, 'Hud.RightClick.Invoke(obj, new object[1]);',
               'if (!NativeMinimap.Execute(obj, s)) Hud.RightClick.Invoke(obj, new object[1]);')
    for part, signature in (
        ('Overlap', 'public static bool SiteHasPlayerStructure(object boxedTarget, DXEntity builder, out string what)'),
        ('Site', 'public static bool SiteCheck(object e, int x, int y)'),
    ):
        head = signature + '\n\t{'
        patch_once(builds, head, head + f'\n\t\tusing var timer = OrderTrace.Measure(OrderTrace.Part.{part});')
    refund = ('object obj = _costOf.Invoke(null, new object[1] { __2 });\n'
              '\t\t\t\t_refund.Invoke(Hud.LevelState(), new object[1] { obj });')
    patch_once(builds, refund, 'using (OrderTrace.Measure(OrderTrace.Part.Refund)) {\n'
               + '\t\t\t\t' + refund + '\n\t\t\t\t}')
    # Use the existing rank-stable load scheduler. The authority can also
    # balance the near passes. Leave explicit reverse/shuffle tests alone.
    colour = 'TilePhase.RunColour(array[i], num, _runOrder, _tileEnts, body, ThreadsWanted);'
    patch_once(driver, colour,
               'if (!near && !_tileRev && _orderSeed == 0 && (ReplayClock.Optimize || ReplayClock.SmoothSeat) && ThreadsWanted > 1)\n'
               '\t\t\t\tTABMP.MP.EntityChecks.ScheduleTiles(_runOrder, array[i], num);\n\t\t\t' + colour)
    text = driver.read_text(encoding='utf-8')
    task = 'Task task = Task.Factory.StartNew(delegate'
    if text.count(task) != 1:
        raise ValueError('Expected one game logic task')
    # Keep the engine's ordinary logic task for the desktop so drawing can
    # overlap a tick. Headless and legacy modes still execute inline.
    inline = 'if (ReplayClock.Streaming && !ReplayClock.SmoothSeat) { RunTick(g, i); return true; }'
    driver.write_text(text.replace(task, inline + '\n\t\t' + task), encoding='utf-8')
    prepare_localperf.apply(lab)
    prepare_tileperf.apply(lab)
    prepare_animationperf.apply(lab)
    prepare_end.apply(lab)
    prepare_dispatch.apply(lab)
    prepare_orderlog.apply(lab)
    prepare_hiteffects.apply(lab)
    prepare_checksum.apply(lab)
    prepare_queue.apply(lab)
    prepare_queue.bind_cancellations(lab)
    # Only the cloud build can receive identity-bound HUD commands. Keep
    # Serialize() unchanged for drag deduplication and LAN compatibility.
    snapshot = lab / 'TABMP.MP' / 'HudSnapshot.cs'
    patch_once(snapshot, 'public int Extra;', '''public int Extra;
	internal uint SlotTag;
	internal ulong SlotId;''')
    patch_once(snapshot, 'hudSnapshot.Extra = binaryReader.ReadInt32();', '''if (binaryReader.BaseStream.Length - binaryReader.BaseStream.Position == NativePacket.SlotBytes + 4)
		{
			hudSnapshot.SlotTag = binaryReader.ReadUInt32();
			hudSnapshot.SlotId = binaryReader.ReadUInt64();
		}
		hudSnapshot.Extra = binaryReader.ReadInt32();''')
    # Resolve the live target before spending resources, invoking the HUD
    # or marking this cell as built-on for the rest of the tick.
    placement = 'if (Hud.IsPlacement(Hud.F_Command.GetValue(obj)))'
    patch_once(replay, placement, '''if (ReplayClock.Native && !NativeSlot.Matches(Hud.F_Command.GetValue(obj), s))
				{
					NativeDispatch.Reject(NativeDispatch.Reason.SlotChanged);
					return;
				}
				''' + placement)
    prepare_power.apply(lab)
    prepare_paths.apply(lab / 'TABMP.Sim/Paths.cs')
    prepare_paths.install_batches(lab / 'TABMP.Sim/Paths.cs')
    prepare_deferred.apply(lab / 'TABMP.Sim/Deferred.cs', patches)
    prepare_enhancers.apply(lab / 'TABMP.Sim/Enhancers.cs')
    prepare_coverage_scan.apply(lab)
    patch_once(lab / 'TABMP.Sim/LevelStats.cs', '_m53.Invoke(obj, null);',
               'Enhancers.RecomputeStats(_m53, obj);')
    prepare_phases.apply(driver)
    prepare_physops.apply(lab)
    prepare_physops.install_writeback(lab / 'TABMP.Sim')
    prepare_body_lookahead.apply(lab)
    prepare_plainread.apply(lab)
    prepare_sharedloop.apply(lab)
    prepare_event_slots.apply(lab)
    prepare_sprite_loop.apply(lab)

    # The generic object reader only creates value types. The engine's AI
    # snapshot is a class. Supply that specific destination during restore,
    # without changing how the other modes or the regular Mod decode data.
    deep = lab / 'TABMP.Sim' / 'DeepState.cs'
    text = deep.read_text(encoding='utf-8')
    call = 'Read(r, typeof(DXBehaviourData.SerializableData), null)'
    if text.count(call) != 1:
        raise ValueError('Expected one behaviour data reader')
    replacement = ('Read(r, typeof(DXBehaviourData.SerializableData), '
                   'ReplayClock.RestoringCheckpoint ? new DXBehaviourData.SerializableData() : null)')
    deep.write_text(text.replace(call, replacement), encoding='utf-8')

    # Reference the user's existing engine without copying it into dist.
    csproj = lab / 'TABMP.LS2.csproj'
    text = csproj.read_text(encoding='utf-8')
    text = text.replace('<Reference Include="System.Windows.Forms" />',
                        '<Reference Include="System.Windows.Forms" />\n    <Reference Include="System.Security" />')
    ref = '$(MSBuildThisFileDirectory)../../refs/DXVision.woven.dll'
    if text.count(ref) != 1:
        raise ValueError('Unexpected engine reference in TABMP.LS2.csproj')
    csproj.write_text(text.replace(ref, ref.replace('../../', '../../../../')), encoding='utf-8')
    return project


if __name__ == '__main__':
    print(prepare(Path(__file__).resolve().parents[2]))
