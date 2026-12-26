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

	private static void SweepHandlers(long tick)
	{
		if (_handlerIndex == null || tick == 0)
		{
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

	private static HEntry BuildHandlers(DXEntity e, Action ev)
	{
		Delegate[] invocationList = ev.GetInvocationList();''')
    replace('value = new HEntry\n\t\t{\n\t\t\tEv = ev,', '''var value = new HEntry
		{
			Owner = e,
			Recent = true,
			Ev = ev,''')
    replace('_handlers[e] = value;\n\t\tHandlerListsBuilt++;', 'HandlerListsBuilt++;')
    path.write_text(source, encoding='utf-8')
