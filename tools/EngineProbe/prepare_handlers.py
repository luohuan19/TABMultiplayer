"""Install the bounded event-handler index only in the cloud build."""


def apply(lab):
    path = lab / 'TABMP.Game/Engine.cs'
    source = path.read_text(encoding='utf-8')

    def replace(old, new):
        nonlocal source
        if source.count(old) != 1:
            raise ValueError('Unexpected entity handler cache')
        source = source.replace(old, new)

    replace('private sealed class HEntry\n\t{', '''private sealed class HEntry
	{
		public DXEntity Owner;
		public bool Recent;
''')
    replace('public static void FastTick(long n, int entities)\n\t{', '''public static void FastTick(long n, int entities)
	{
		if (ReplayClock.Optimize || ReplayClock.SmoothSeat)
			SweepHandlers(n);
		else
			_handlerIndex = null;
''')
    replace('private static HEntry Handlers(DXEntity e, Action ev)\n\t{', '''// Keep active handlers across the dictionary's once-a-minute clear.
	// FastTick runs before launching any tile jobs, so it can safely sweep
	// one slice per tick. Two passes remove idle owners within 1800 ticks.
	private const int HandlerSlots = 1 << 17;
	private static HEntry[] _handlerIndex;
	private static bool _shareHandlerKeys;

	private static void SweepHandlers(long tick)
	{
		if (_handlerIndex == null || tick == 0)
		{
			_shareHandlerKeys = ReplayClock.Optimize &&
				Environment.GetEnvironmentVariable("TABMP_PROBE_HANDLER_KEYS") == "1";
			_handlerIndex = new HEntry[HandlerSlots];
			return;
		}
		const int period = 900;
		int slice = (int)(tick % period);
		int end = (slice + 1) * HandlerSlots / period;
		for (int i = slice * HandlerSlots / period; i < end; i++)
		{
			var entry = _handlerIndex[i];
			if (entry == null) continue;
			if (entry.Recent) entry.Recent = false;
			else _handlerIndex[i] = null;
		}
	}

	private static HEntry Handlers(DXEntity e, Action ev)
	{
		var index = _handlerIndex;
		if (index != null)
		{
			// IDs can change or be reused. Use the ID only to select a
			// slot, and verify both references before returning a hit.
			ulong id = e.ID;
			int pos = (int)((id ^ (id >> 17)) & (HandlerSlots - 1));
			var entry = System.Threading.Volatile.Read(ref index[pos]);
			if (entry == null || ReferenceEquals(entry.Owner, e))
			{
				if (entry != null && ReferenceEquals(entry.Ev, ev))
				{
					if (!entry.Recent) entry.Recent = true;
					return entry;
				}
				var fresh = BuildHandlers(e, ev);
				System.Threading.Volatile.Write(ref index[pos], fresh);
				return fresh;
			}
		}
		// A collision must not evict an active owner on every update.
''')
    replace('Delegate[] invocationList = ev.GetInvocationList();', '''value = BuildHandlers(e, ev);
		_handlers[e] = value;
		return value;
	}

	// Units spawned together often have identical update methods with
	// different targets. Cache only methods and read-only reseed keys,
	// never delegates. Keep two patterns per length on each worker so
	// alternating unit types do not evict one another on every rebuild.
	private const int MaxPatternLength = 32;
	[ThreadStatic] private static HandlerPattern[] _handlerPatterns;

	private sealed class HandlerPattern
	{
		private readonly MethodInfo[] _methods;
		private ulong[] _keys;

		public HandlerPattern(int length) { _methods = new MethodInfo[length]; }

		public ulong[] Match(Delegate[] list)
		{
			if (_keys == null) return null;
			for (int i = 0; i < list.Length; i++)
				if (!ReferenceEquals(_methods[i], list[i].Method)) return null;
			return _keys;
		}

		public void Remember(Delegate[] list, ulong[] keys)
		{
			_keys = null;
			for (int i = 0; i < list.Length; i++) _methods[i] = list[i].Method;
			_keys = keys;
		}
	}

	private static HEntry BuildHandlers(DXEntity e, Action ev)
	{
		Delegate[] invocationList = ev.GetInvocationList();''')
    replace('ulong[] array2 = new ulong[invocationList.Length];', '''HandlerPattern pattern = null;
		ulong[] shared = null;
		if (_shareHandlerKeys && ReplayClock.Optimize && invocationList.Length <= MaxPatternLength)
		{
			var patterns = _handlerPatterns ?? (_handlerPatterns = new HandlerPattern[2 * (MaxPatternLength + 1)]);
			int slot = invocationList.Length * 2;
			shared = patterns[slot]?.Match(invocationList) ?? patterns[slot + 1]?.Match(invocationList);
			if (shared == null)
			{
				pattern = patterns[slot + 1] ?? new HandlerPattern(invocationList.Length);
				patterns[slot + 1] = patterns[slot];
				patterns[slot] = pattern;
			}
		}
		ulong[] array2 = shared ?? new ulong[invocationList.Length];''')
    key = 'array2[i] = HandlerKey(invocationList, i);'
    replace(key, 'if (shared == null) ' + key)
    replace('value = new HEntry\n\t\t{\n\t\t\tEv = ev,', '''pattern?.Remember(invocationList, array2);
		var value = new HEntry
		{
			Owner = e,
			Recent = true,
			Ev = ev,''')
    replace('_handlers[e] = value;\n\t\tHandlerListsBuilt++;', 'HandlerListsBuilt++;')
    path.write_text(source, encoding='utf-8')
