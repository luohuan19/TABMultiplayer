"""Specialize five delegate call sites in the compiled GOG authority unit loop."""


def _replace(source, old, new):
    if source.count(old) != 1:
        raise ValueError('Unexpected unit event source: ' + old)
    return source.replace(old, new)


def apply(lab):
    # After prepare_sharedloop. Keep the old loop for all other modes.
    context = lab / 'TABMP.Sim/SimContext.cs'
    engine = lab / 'TABMP.Game/Engine.cs'
    c, e = (path.read_text(encoding='utf-8') for path in (context, engine))
    head = ('internal static void InvokeUnitHandlers(DXEntity e, Action snapshot, '
            'ref bool installed, ref ulong context, ref ulong stream)')
    resolve = '''		SeedUpdate(e.ID, 0uL, ref installed, ref context, ref stream);
		Engine.UpdateAndResolve(e, snapshot, out var list, out var keys);'''
    pair = '''			SeedUpdate(e.ID, keys[i], ref installed, ref context, ref stream);
			list[i]();'''
    loop = '''		for (int i = 0; i < list.Length; i++)
		{
''' + pair + '''
		}'''
    original = head + '\n\t{\n' + resolve + '\n' + loop + '\n\t}'
    # The common five callbacks live on the cache entry itself. Preserve
    # the live ID read between calls. Other lengths keep the general loop.
    e = _pack_entries(e)
    steps = [pair.replace('[i]', f'[{i}]').replace(f'list[{i}]', 'five.' + name)
             for i, name in enumerate('ABCDE')]
    alternate = head.replace('InvokeUnitHandlers', 'InvokeEventSlots') + '''
	{
		SeedUpdate(e.ID, 0uL, ref installed, ref context, ref stream);
		var entry = Engine.UpdateAndResolve(e, snapshot);
		var keys = entry.Keys;
		if (entry is Engine.FiveEntry five)
		{
''' + '\n'.join(steps) + '''
			return;
		}
		var list = entry.List;
''' + loop + '\n\t}'
    c = _replace(c, original, alternate + '\n\n\t' + original)

    # Set the switch only after successful binding. A failed by-ref bind
    # falls back to the original shared loop without reporting activation.
    field = 'private static bool _sharedLoopChecked;'
    e = _replace(e, field, field + '\n\tprivate static bool _eventSlots;')
    e = _replace(e, '_sharedLoopChecked = true;', '_sharedLoopChecked = true;\n\t\t_eventSlots = false;')
    enabled = 'Log.Info("UNIT LOOP enabled=" + (SharedLoop != null));'
    e = _replace(e, enabled, enabled + '''
			_eventSlots = SharedLoop != null && Environment.GetEnvironmentVariable("TABMP_PROBE_EVENT_SLOTS") == "1";
			if (_eventSlots) Log.Info("EVENT SLOTS width=5");''')
    gate = 'if (action != null && _seedHandlers && ReplayClock.Optimize)'
    call = 'SimContext.InvokeUnitHandlers(e, action, ref installed, ref context, ref stream);'
    e = _replace(e, gate + '\n\t\t\t' + call, gate + '''
		{
			if (_eventSlots)
				''' + call.replace('InvokeUnitHandlers', 'InvokeEventSlots') + '''
			else
				''' + call + '''
		}''')
    context.write_text(c, encoding='utf-8')
    engine.write_text(e, encoding='utf-8')


def _pack_entries(e):
    # Keep Owner/Ev identity checks, key sharing and collision handling in
    # Handlers unchanged. The ordinary profiling and nested update paths
    # can still ask the same entry for its Action[] in invocation order.
    e = _replace(e, 'private sealed class HEntry', '''internal sealed class FiveEntry : HEntry
	{
		internal readonly Action A, B, C, D, E;

		internal FiveEntry(Delegate[] items) : base(null)
		{
			A = (Action)items[0];
			B = (Action)items[1];
			C = (Action)items[2];
			D = (Action)items[3];
			E = (Action)items[4];
		}
	}

	internal class HEntry''')
    e = _replace(e, 'public Action[] List;', '''private Action[] _list;

		internal HEntry(Action[] list) { _list = list; }

		public Action[] List
		{
			get
			{
				var list = System.Threading.Volatile.Read(ref _list);
				if (list != null) return list;
				var five = (FiveEntry)this;
				list = new[] { five.A, five.B, five.C, five.D, five.E };
				return System.Threading.Interlocked.CompareExchange(ref _list, list, null) ?? list;
			}
		}''')
    e = _replace(e, 'Action[] array = new Action[invocationList.Length];',
                 '''bool pack = _eventSlots && ReplayClock.Optimize && invocationList.Length == 5;
		Action[] array = pack ? null : new Action[invocationList.Length];''')
    e = _replace(e, 'array[i] = (Action)invocationList[i];', 'if (!pack) array[i] = (Action)invocationList[i];')
    e = _replace(e, '''var value = new HEntry
		{
			Owner = e,
			Recent = true,
			Ev = ev,
			List = array,
			Keys = array2
		};''', '''HEntry value = pack ? new FiveEntry(invocationList) : new HEntry(array);
		value.Owner = e;
		value.Recent = true;
		value.Ev = ev;
		value.Keys = array2;''')
    resolve = 'internal static void UpdateAndResolve(DXEntity e, Action snapshot, out Action[] list, out ulong[] keys)'
    return _replace(e, resolve + '''
	{
		_onUpdate(e);
		var entry = Handlers(e, snapshot);''', '''internal static HEntry UpdateAndResolve(DXEntity e, Action snapshot)
	{
		_onUpdate(e);
		return Handlers(e, snapshot);
	}

	''' + resolve + '''
	{
		var entry = UpdateAndResolve(e, snapshot);''')
