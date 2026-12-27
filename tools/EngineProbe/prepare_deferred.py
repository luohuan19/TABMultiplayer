"""Use a stable binary heap in the generated engine's deferred action queue."""


def apply(path):
    text = path.read_text(encoding='utf-8')
    enqueue = '_items.Add(new Item'
    anchor = 'private static void AddNow(Action a, long tick, bool visual)'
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
    if text.count('_items') != 7 or any(text.count(x) != 1 for x in (anchor, enqueue, scan)):
        raise ValueError('Unexpected deferred queue implementation')
    text = text.replace(enqueue, 'Push(new Item').replace(anchor, HEAP + anchor)
    text = text.replace(scan, '''Item item;
			lock (_lock)
			{
				if (_items.Count == 0 || _items[0].Tick > tick) break;
				item = Pop();
			}''')
    path.write_text(text, encoding='utf-8')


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
