"""Reserve each native HUD order before playing any local success feedback."""


def apply(lab):
    patches, session, minimap = lab / 'TABMP/Patches.cs', lab / 'TABMP.MP/Session.cs', lab / 'NativeMinimap.cs'
    seat, clock = lab / 'SeatConnection.cs', lab / 'ReplayClock.cs'
    files = {path: path.read_text(encoding='utf-8') for path in (patches, session, minimap, seat, clock)}

    def replace(path, old, new):
        if files[path].count(old) != 1:
            raise ValueError(f'Unexpected native order hook in {path.name}: {old}')
        files[path] = files[path].replace(old, new)

    # While paused, the authority has not occupied the wall tile yet. The
    # HUD can call Execute every render for the same valid-looking preview.
    # Keep a held placement suppressed even over a long pause or a gap in
    # callbacks. A new physical left press is a new gesture immediately.
    mouse = 'private static bool HudMouseDown_Prefix(DXMouseState.TButton __0, ref bool __result)\n\t{'
    replace(patches, mouse, mouse + '''
		if (ReplayClock.NativeSeat && __0 == DXMouseState.TButton.Left)
		{
			_pausedDrag = null;
			_lastPlacement = default;
			_lastCapture = null;
		}''')
    # A held placement may revisit non-adjacent tiles. Distinguish a new
    # manual pause even when no clicks occur in the live interval between
    # pauses. Repeated heartbeats for one pause share the same marker.
    replace(seat, 'volatile Hold hold;', '''volatile Hold hold;
    object placementPause;
    internal object PlacementPause => native && hold == Hold.Manual ? placementPause : null;''')
    replace(seat, 'manual = serial => { hold = Hold.Manual; ReplyToPause(serial); last = 0; };',
            '''manual = serial =>
        {
            if (native && hold != Hold.Manual && (hold != Hold.SavingPaused || placementPause == null))
                placementPause = new object();
            hold = Hold.Manual;
            ReplyToPause(serial);
            last = 0;
        };''')
    replace(session, 'public sealed partial class Session\n{',
            'public sealed partial class Session\n{\n\tinternal object NativePlacementPause => seat?.PlacementPause;\n')
    replace(clock, 'NativeMinimap.Install(h);', '''NativeMinimap.Install(h);
            if (NativeSeat) h.Patch(G.M("Class54::method_59"),
                new HarmonyMethod(typeof(Patches), nameof(Patches.CancelPausedDrag)));''')
    replace(patches, 'private static double _lastCaptureAt;', '''private static double _lastCaptureAt;

	// A wall drag has one issuing selection and up to PauseOrderLimit
	// accepted sites. Cursor pixels change even on the same wall tile.
	private sealed class PausedDrag
	{
		private readonly object pause, hud, command;
		private readonly int id, keys;
		private readonly ulong[] selection;
		private readonly HashSet<(PointF, SizeF, PointF, ulong, ulong)> sites = new();

		internal PausedDrag(object token, object owner, object value, HudSnapshot input)
		{
			pause = token; hud = owner; command = value;
			id = input.CommandId; keys = input.Extra;
			selection = input.Selection;
		}

		internal bool Matches(object token, object owner, object value, HudSnapshot input) =>
			ReferenceEquals(pause, token) && ReferenceEquals(hud, owner) && ReferenceEquals(command, value) &&
			id == input.CommandId && keys == input.Extra && selection.SequenceEqual(input.Selection);

		internal static (PointF, SizeF, PointF, ulong, ulong) Site(HudSnapshot input) =>
			(input.Target.Pos, input.Target.Size, input.Target.Origin, input.Target.Entity, input.MouseEntity);

		internal bool Seen(HudSnapshot input) => sites.Contains(Site(input));
		internal void Accepted(HudSnapshot input)
		{
			if (sites.Count < SeatConnection.PauseOrderLimit) sites.Add(Site(input));
		}
	}

	private static PausedDrag _pausedDrag;
	private static (object Hud, object Command, HudSnapshot Input) _lastPlacement;

	// The game's own exit-targeting method handles right click, Escape
	// and toolbar cancellation without a new physical left press.
	internal static void CancelPausedDrag()
	{
		if (_pausedDrag == null) return;
		_pausedDrag = null;
		_lastPlacement = default;
		_lastCapture = null;
	}
''')
    replace(patches, 'bool flag2 = MouseHeld();', '''bool flag2 = MouseHeld();
			if (ReplayClock.NativeSeat)
			{
				object pause = flag ? Session.Instance.NativePlacementPause : null;
				if (pause == null || !(flag2 || DXMouseState.Current?.Buttons.Contains(DXMouseState.TButton.Left) == true))
					_pausedDrag = null;
				else if (_pausedDrag == null || !_pausedDrag.Matches(pause, __instance, value, hudSnapshot))
				{
					CancelPausedDrag();
					_pausedDrag = new PausedDrag(pause, __instance, value, hudSnapshot);
					// A live press can cross the pause edge. Only carry over
					// an exact match, never the rounded legacy text key alone.
					if (_lastPlacement.Input == null ||
						!_pausedDrag.Matches(pause, _lastPlacement.Hud, _lastPlacement.Command, _lastPlacement.Input) ||
						!PausedDrag.Site(hudSnapshot).Equals(PausedDrag.Site(_lastPlacement.Input)))
						_lastCapture = null;
				}
				else if (_pausedDrag.Seen(hudSnapshot))
				{
					LocalCommandUiTail(__instance, value);
					return false;
				}
				else _lastCapture = null; // Different exact geometry even if the legacy text keys coincide.
			}''')
    replace(patches, '_lastCapture != null && now - _lastCaptureAt < 1000.0 && array2.SequenceEqual(_lastCapture)',
            '_lastCapture != null && (now - _lastCaptureAt < 1000.0 || (ReplayClock.NativeSeat && flag && flag2)) '
            '&& array2.SequenceEqual(_lastCapture)')
    # A gesture already accepted immediately before the pause remains
    # held. Seed the manual-pause cache from that one successful request.
    replace(patches, 'if (!flag)\n\t\t\t\t{\n\t\t\t\t\t_lastCaptureAt = now;',
            'if (ReplayClock.NativeSeat) _pausedDrag?.Accepted(hudSnapshot);\n'
            '\t\t\t\tif (!flag)\n\t\t\t\t{\n\t\t\t\t\t_lastCaptureAt = now;')

    # Preserve the old capture, serializer and feedback on every other
    # path. Do not cache a refused placement in the held-click filter:
    # the very next click on the same tile must be eligible for retry.
    start = '_lastCapture = array2;'
    end = 'Session.Instance.QueueCommand(CmdKind.HudExecute, array ?? hudSnapshot.Serialize());'
    text = files[patches]
    existing = text[text.index(start):text.index(end, text.index(start)) + len(end)]
    if existing.count('Feedback.OnCommand(') != 1 or existing.count('_lastCaptureAt = now;') != 1:
        raise ValueError('Unexpected HUD execute feedback')
    replace(patches, existing, '''if (ReplayClock.NativeSeat)
			{
				if (!Session.Instance.SubmitNativeHud(CmdKind.HudExecute, __instance, value, hudSnapshot, array))
					return false;
				_pausedDrag?.Accepted(hudSnapshot);
				_lastPlacement = flag ? (__instance, value, hudSnapshot) : default;
				_lastCapture = array2;
				_lastCaptureAt = now;
			}
			else
			{
				''' + existing.replace('\n', '\n\t') + '''
			}''')
    right = '''if (Feedback.OnRightClick(__instance, hudSnapshot))
			{
				hudSnapshot.Extra |= 256;
			}
			Session.Instance.QueueCommand(CmdKind.HudRightClick, hudSnapshot.Serialize());'''
    replace(patches, right, '''if (ReplayClock.NativeSeat)
			{
				if (!Session.Instance.SubmitNativeHud(CmdKind.HudRightClick, __instance, null, hudSnapshot))
					return false;
			}
			else
			{
				''' + right.replace('\n', '\n\t') + '''
			}''')
    replace(minimap, '''if (Feedback.OnRightClick(Hud.Current(), input)) input.Extra |= Feedback.Played;
            Session.Instance.QueueCommand(CmdKind.HudRightClick, input.Serialize());''',
            'Session.Instance.SubmitNativeHud(CmdKind.HudRightClick, Hud.Current(), null, input);')
    anchor = '_holdNoticeAt = DateTime.UtcNow.AddSeconds(3.0);'
    replace(session, anchor, anchor + '''
		if (ReplayClock.NativeSeat)
		{
			Instance?.NativeOrderHeld();
			return;
		}''')
    for path, source in files.items():
        path.write_text(source, encoding='utf-8')


def bind_cancellations(lab):
    """Bind native cancellations to the view the player actually clicked."""
    queue, clock, orders = lab / 'TABMP.MP/Queue.cs', lab / 'ReplayClock.cs', lab / 'NativeOrders.cs'
    files = {path: path.read_text(encoding='utf-8') for path in (queue, clock, orders)}

    def replace(path, old, new):
        if files[path].count(old) != 1:
            raise ValueError(f'Unexpected native cancellation hook in {path.name}: {old}')
        files[path] = files[path].replace(old, new)

    replace(queue, 'public static class Queue\n', 'public static partial class Queue\n')
    identity = 'string what = Identity(current ? SafeCurrent(commandable) : OrderCommand(commandable, index));'
    replace(queue, identity, identity + '\n\t\t\tif (ReplayClock.NativeSeat) what = Stamp(Session.Instance.NativeCancelView, what);')
    # Stay inside the existing owner lookup, Replay.Active and exception
    # guards. Never enter the legacy type-based fallback on a native seat.
    replace(queue, 'if (num2 < 0)\n', 'if (ReplayClock.Native) { ExecuteBound(obj, num2, text); return; }\n\t\t\tif (num2 < 0)\n')
    replace(clock, 'NativeWorld.Install(h);',
            'NativeWorld.Install(h);\n            if (!NativeSeat) Queue.InstallOrderBindings(h);')
    replace(orders, 'if (CaptureQueue(Orders(controller))) mask |= Queue;',
            'var orders = Orders(controller);\n        if (CaptureQueue(orders)) mask |= Queue;\n'
            '        TABMP.MP.Queue.PublishOrders(controller, command, orders);')
    for path, source in files.items():
        path.write_text(source, encoding='utf-8')
