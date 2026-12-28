"""Keep a stable deferred heap and honour next-frame posts during authority drains."""


def apply(path, patches):
    text = path.read_text(encoding='utf-8')
    hooks = patches.read_text(encoding='utf-8')
    for action in ('a', 'method'):
        old = f'Deferred.Add({action}, SimContext.Tick + 1);'
        if hooks.count(old) != 1:
            raise ValueError('Unexpected next-frame hook')
        hooks = hooks.replace(old, f'Deferred.AddRelative({action}, 1L);')
    old = 'Deferred.Add(action, SimContext.Tick + Math.Max(1L, (long)Math.Ceiling((double)delayMs / 33.333333333333336)));'
    if hooks.count(old) != 2:
        raise ValueError('Unexpected delay hooks')
    hooks = hooks.replace(old, old.replace('Deferred.Add(action, SimContext.Tick + ', 'Deferred.AddRelative(action, '))
    enqueue = '_items.Add(new Item'
    anchor = 'private static void AddNow(Action a, long tick, bool visual)'
    drain = 'public static void RunDue(long tick)'
    scan = '''Item item = default(Item);
			int num = -1;
			lock (_lock)
			{
				for (int i = 0; i < _items.Count; i++)
				{
					Item item2 = _items[i];
					if (item2.Tick <= tick && (num < 0 || item2.Tick < item.Tick || (item2.Tick == item.Tick && item2.Seq < item.Seq)))
					{
						item = item2;
						num = i;
					}
				}
				if (num < 0)
				{
					break;
				}
				_items.RemoveAt(num);
			}'''
    if text.count('_items') != 7 or any(text.count(x) != 1 for x in (anchor, enqueue, scan, drain)):
        raise ValueError('Unexpected deferred queue implementation')
    text = text.replace(enqueue, 'Push(new Item').replace(anchor, HEAP + RELATIVE + anchor)
    text = text.replace(drain, DRAIN)
    text = text.replace(scan, '''Item item;
			lock (_lock)
			{
				if (_items.Count == 0 || _items[0].Tick > tick) break;
				item = Pop();
			}
			if (_drainingThrough.HasValue) _executing = item.Action;''')
    path.write_text(text, encoding='utf-8')
    patches.write_text(hooks, encoding='utf-8')


RELATIVE = '''// The pre-tick drain runs while SimContext.Tick still names the previous
	// tick. Move only a callback posting itself for the next frame. Distinct
	// actions chained from the same callback must retain their original order.
	[ThreadStatic] private static long? _drainingThrough;
	[ThreadStatic] private static Action _executing;

	internal static void AddRelative(Action action, long delay)
	{
		long due = SimContext.Tick + delay;
		if (delay == 1 && _drainingThrough is long through && due <= through && action == _executing)
			due = checked(through + 1);
		Add(action, due);
	}

	'''


DRAIN = '''public static void RunDue(long tick)
	{
		if (!ReplayClock.Native || ReplayClock.Seat)
		{
			Drain(tick);
			return;
		}
		long? outer = _drainingThrough;
		Action caller = _executing;
		_drainingThrough = outer.HasValue ? Math.Max(outer.Value, tick) : tick;
		try { Drain(tick); }
		finally { _drainingThrough = outer; _executing = caller; }
	}

	private static void Drain(long tick)'''


HEAP = '''// Both mutations run under _lock. Only remove one action before
	// unlocking: a callback may clear the queue or insert an earlier action.
	private static bool Before(Item a, Item b) =>
		a.Tick < b.Tick || (a.Tick == b.Tick && a.Seq < b.Seq);

	private static void Push(Item item)
	{
		int i = _items.Count;
		_items.Add(item);
		while (i > 0)
		{
			int parent = (i - 1) / 2;
			Item above = _items[parent];
			if (!Before(item, above)) break;
			_items[i] = above;
			i = parent;
		}
		_items[i] = item;
	}

	private static Item Pop()
	{
		Item first = _items[0];
		int count = _items.Count - 1;
		Item last = _items[count];
		_items.RemoveAt(count);
		if (count == 0) return first;
		int i = 0;
		while (i < count / 2)
		{
			int child = 2 * i + 1;
			if (child + 1 < count && Before(_items[child + 1], _items[child])) child++;
			Item below = _items[child];
			if (!Before(below, last)) break;
			_items[i] = below;
			i = child;
		}
		_items[i] = last;
		return first;
	}

	'''
