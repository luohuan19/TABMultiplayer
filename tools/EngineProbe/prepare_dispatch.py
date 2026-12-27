"""Attach read-only refusal observations to the generated room assembly."""

from pathlib import Path


def apply(lab):
    replay, builds, queue = [lab / 'TABMP.MP' / name for name in ('Replay.cs', 'Builds.cs', 'Queue.cs')]
    files = {path: path.read_text(encoding='utf-8') for path in (replay, builds, queue)}
    if any('NativeDispatch.' in text for text in files.values()):
        raise ValueError('Duplicate native dispatch observers')

    def replace(path, old, new, count=1):
        if files[path].count(old) != count:
            raise ValueError(f'Unexpected native dispatch hook in {path.name}: {old}')
        files[path] = files[path].replace(old, new)

    def reject(path, anchor, reason, count=1):
        indent = anchor[:len(anchor) - len(anchor.lstrip('\t'))]
        replace(path, '\n' + anchor, '\n' + indent + f'NativeDispatch.Reject(NativeDispatch.Reason.{reason});\n'
                + anchor, count)

    # Observe the same command objects that Lockstep.Take sorted. The
    # original driver still receives every exception it received before.
    head = 'public static void Execute(NetCommand c, int me)\n\t{'
    replace(replay, head, head + '''
		using var observation = NativeDispatch.Observe(c);
		try
		{
			DispatchOriginal(c, me);
		}
		catch
		{
			NativeDispatch.Reject(NativeDispatch.Reason.Exception);
			throw;
		}
	}

	private static void DispatchOriginal(NetCommand c, int me)
	{''')
    reject(replay, '\t\t\tif (_outDropped++ < 20)', 'Defeated')
    reject(replay, '\t\t\tLog.Warn("Replay: no HUD");', 'NoHud', 2)
    empty = 'if (list.Count == 0 && s.Selection.Length != 0)'
    replace(replay, empty, 'if (list.Count == 0) NativeDispatch.Reject(NativeDispatch.Reason.Selection);\n\t\t' + empty)
    reject(replay, '\t\t\t\t\t\tLog.Debug("Replay: duplicate placement on "', 'Duplicate')
    reject(replay, '\t\t\t\t\t\tLog.Info("Replay: placement overlaps "', 'Occupied')
    reject(replay, '\t\t\t\t\tLog.Warn(string.Format("Replay: command id ', 'UnknownCommand')
    reject(replay, '\t\t\tLog.Error("Replay of RepairAll failed",', 'Exception')
    reject(replay, '\t\t\tLog.Error("Replay of " + kind.ToString()', 'Exception')

    # The HUD carries two different entity references. The cursor may
    # hover over a building while placing something on an unrelated cell.
    value = '\t\t\t\tobject value9 = Hud.F_Command.GetValue(obj);'
    replace(replay, value, '\t\t\t\telse NativeDispatch.InspectTarget(game, s.Target.Entity);\n' + value)
    right = 'using (OrderTrace.Measure(OrderTrace.Part.HudCall)) if (!NativeMinimap.Execute(obj, s)) Hud.RightClick.Invoke(obj, new object[1]);'
    for call in (right, 'using (OrderTrace.Measure(OrderTrace.Part.HudCall)) Hud.ExecuteCommand.Invoke(obj, new object[1] { s.Flag });',
                 'Hud.RepairAll.Invoke(obj, null);', 'Queue.Execute(c.Data);'):
        target = 'NativeDispatch.InspectTarget(game, s.MouseEntity);\n\t\t\t\t' if call == right else ''
        replace(replay, call, target + 'using (NativeDispatch.Invoking()) ' + call)

    # Class51.method_37 is the game's rejection sound. Never infer refusal
    # from Replay.Diagnose, which probes a selection member at a time. A
    # build returning null can mean clearance followed by a deferred retry.
    sound = 'private static void ErrorSoundPrefix()\n\t{'
    replace(builds, sound, sound + '\n\t\tif (_inPlace == 0) NativeDispatch.GameError();')
    refund = '\t\tif (_replay && (_failed || flag) && __result == null && !__3)'
    replace(builds, refund, '''		if (_replay && (_failed || flag) && __result == null)
			NativeDispatch.Reject(flag ? NativeDispatch.Reason.Occupied : NativeDispatch.Reason.Placement);
''' + refund)
    reject(builds, '\t\t\tLog.Error("Exception during replayed command",', 'Exception')

    # Preserve both original LAN fallbacks. prepare_queue.bind_cancellations
    # inserts the native branch ahead of either fallback.
    reject(queue, '\t\t\tLog.Info($"CancelOrder: entity #', 'OwnerGone')
    reject(queue, '\t\t\tLog.Warn($"CancelOrder: {dXEntity.GetType().Name}', 'NoQueue')
    reject(queue, '\t\t\t\t\tLog.Info("CancelOrder: the order in progress is now ', 'OrderChanged')
    reject(queue, '\t\t\t\t\tLog.Info("CancelOrder: no ', 'OrderChanged')
    reject(queue, '\t\t\tLog.Error("CancelOrder failed",', 'Exception')
    missing = 'IList list = Orders(obj);\n\t\t\tif (list == null)\n\t\t\t{'
    replace(queue, missing, missing + '\n\t\t\t\tNativeDispatch.Reject(NativeDispatch.Reason.NoQueue);')

    # Validate all anchors before writing anything into the private tree.
    observer = Path(__file__).with_name('NativeDispatch.cs').read_text(encoding='utf-8')
    for path, text in files.items():
        path.write_text(text, encoding='utf-8')
    (lab / 'NativeDispatch.cs').write_text(observer, encoding='utf-8')
