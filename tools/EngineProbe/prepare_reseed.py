"""Opt-in authority event loop using references to the existing per-thread streams."""


def _replace(source, old, new):
    if source.count(old) != 1:
        raise ValueError('Unexpected handler reseed hook: ' + old)
    return source.replace(old, new)


def _body(source, method):
    head = method + '\n\t{\n'
    if source.count(head) != 1:
        raise ValueError('Unexpected handler reseed method: ' + method)
    return source.split(head)[1].split('\n\t}', 1)[0]


def apply(lab):
    # After prepare_shared. The entry point, random draws, constructor seeds
    # and non-entity reseeds stay exactly as they were in the prepared Mod.
    context = lab / 'TABMP.Sim/SimContext.cs'
    engine = lab / 'TABMP.Game/Engine.cs'
    c = context.read_text(encoding='utf-8')
    e = engine.read_text(encoding='utf-8')
    seed = _body(c, 'public static void Reseed(ulong a, ulong b = 0uL)')
    mix = 'private static ulong Mix(ulong z)'
    mixing = _body(c, mix)
    if 'if (Trace.Enabled) Trace.Context(a, b);' not in seed or seed.count('Mix(') != 2:
        raise ValueError('Expected prepared traced reseed and two stream mixes')
    for field, local in (('_installed', 'installed'), ('_rngState', 'stream'), ('_ctxKey', 'context')):
        seed = _replace(seed, field, local)
    seed = seed.replace('Mix(', 'HandlerMix(')
    # Keep a single source for both integer expressions. Take aliases, not
    # snapshots: nested callbacks see and can reseed the very same fields.
    end = mix + '\n\t{\n' + mixing + '\n\t}'
    c = _replace(c, end, end + '''

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static ulong HandlerMix(ulong z)
	{
''' + mixing + '''
	}

	[MethodImpl(MethodImplOptions.AggressiveInlining)]
	private static void SeedUpdate(ulong a, ulong b, ref bool installed, ref ulong context, ref ulong stream)
	{
''' + seed + '''
	}

	internal static void InvokeSeededHandlers(DXEntity e, Action snapshot)
	{
		// Resolve each TLS slot once for both OnUpdate and its handlers.
		// Callbacks may change the ID, draw, or re-enter this dispatcher.
		ref bool installed = ref _installed;
		ref ulong context = ref _ctxKey;
		ref ulong stream = ref _rngState;
		SeedUpdate(e.ID, 0uL, ref installed, ref context, ref stream);
		Engine.UpdateAndResolve(e, snapshot, out var list, out var keys);
		for (int i = 0; i < list.Length; i++)
		{
			SeedUpdate(e.ID, keys[i], ref installed, ref context, ref stream);
			list[i]();
		}
	}''')

    anchor = 'public static void FastTick(long n, int entities)\n\t{'
    e = _replace(e, anchor, anchor + '''
		if (!_seedOptionRead && ReplayClock.Optimize)
		{
			_seedHandlers = Environment.GetEnvironmentVariable("TABMP_PROBE_RESEED") == "1";
			_seedOptionRead = true;
			if (_seedHandlers) Log.Info("RESEED handler loop enabled");
		}''')
    dispatch = 'private static void DispatchUpdate(DXEntity e, Action action, bool isZX)'
    e = _replace(e, dispatch, '''private static bool _seedOptionRead, _seedHandlers;

	// Use the event captured before sprite progress. OnUpdate may have
	// changed its subscriptions or its ID by the time we build the list.
	internal static void UpdateAndResolve(DXEntity e, Action snapshot, out Action[] list, out ulong[] keys)
	{
		_onUpdate(e);
		var entry = Handlers(e, snapshot);
		list = entry.List;
		keys = entry.Keys;
	}

	''' + dispatch)
    original = '''		SimContext.Reseed(e.ID, 0uL);
		_onUpdate(e);
		if (action != null)
		{
			HEntry hEntry = Handlers(e, action);
			Action[] list = hEntry.List;
			ulong[] keys = hEntry.Keys;
			for (int i = 0; i < list.Length; i++)
			{
				SimContext.Reseed(e.ID, keys[i]);
				list[i]();
			}
		}'''
    e = _replace(e, original, '''		if (action != null && _seedHandlers && ReplayClock.Optimize)
			SimContext.InvokeSeededHandlers(e, action);
		else
		{
''' + '\n'.join('\t' + line for line in original.splitlines()) + '''
		}''')

    context.write_text(c, encoding='utf-8')
    engine.write_text(e, encoding='utf-8')
