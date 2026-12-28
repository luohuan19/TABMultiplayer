"""Use FIFO path queues and scan the last 2,000 routes in insertion order."""

from textwrap import indent


def _replace(source, old, new):
    if source.count(old) != 1:
        raise ValueError('Unexpected path queue hook: ' + old)
    return source.replace(old, new)


def apply(path):
    source = path.read_text(encoding='utf-8')
    # Keep cancellation in place. Even a cancelled request occupies a position
    # in the reseed sequence. A callback can add high-priority work at any time.
    for queue in ('_high', '_normal'):
        field = f'List<DXWorldGrid.PathFindingRequest> {queue} = new List<DXWorldGrid.PathFindingRequest>();'
        source = _replace(source, field, field.replace('List<', 'Queue<'))
        source = _replace(source,
                          f'pathFindingRequest = {queue}[0];\n\t\t\t\t\t{queue}.RemoveAt(0);',
                          f'pathFindingRequest = {queue}.Dequeue();')
    source = _replace(source, '(high ? _high : _normal).Add(r);',
                      '(high ? _high : _normal).Enqueue(r);')
    # Captures allocate a closure and a delegate. The coordinator that
    # replays the operations (and all non-tile callers) needs neither.
    # Keep the capture in a separate function so its locals are created
    # only when the thread really has an active tile.
    for call, args, params in (
        ('Enqueue', 'r, high', 'DXWorldGrid.PathFindingRequest r, bool high'),
        ('Cancel', 'userData', 'object userData'),
        ('OnCacheReset', 'mask, all', 'uint mask, bool all')
    ):
        tab = '\t\t\t' if call == 'OnCacheReset' else '\t\t'
        old = f'if (TilePhase.Capture(delegate\n{tab}{{\n{tab}\t{call}({args});\n{tab}}}))'
        new = (f'static bool Capture({params}) => TilePhase.Capture(() => {call}({args}));\n'
               f'{tab}if (TilePhase.InTile && Capture({args}))')
        source = _replace(source, old, new)
    path.write_text(_cache(source), encoding='utf-8')


def install_batches(path):
    # Leave the live cache lookup, insertion and callback on the coordinator.
    source = path.read_text(encoding='utf-8')
    call = ('DXWorldGrid.FindPath(pr.CellSize, pf, pr.Origin, pr.Destiny, '
            'pr.Mask, pr.NearPath, pr.MaxNodes, pr.UseCache)')
    source = _replace(source, 'pr.Path = ' + call + ';', 'pr.Path = SearchRoute(pr, pf);')
    begin = 'public static void Process()\n\t{'
    source = _replace(source, begin, begin + '\n\t\tClearRoutes();')
    reset = 'private static void ResetFinders()\n\t{'
    source = _replace(source, reset, reset + '\n\t\tClearRoutes();\n\t\tcopy = null;')
    path.write_text(source, encoding='utf-8')


def _cache(source):
    request = 'DXWorldGrid.PathFindingRequest'
    field = f'private static readonly LinkedList<{request}> _cache = new LinkedList<{request}>();'
    source = _replace(source, field, _RING)
    start = f'foreach ({request} item in _cache)\n\t\t\t\t{{\n'
    end = '\n\t\t\t\t}\n\t\t\t}\n\t\t\tif (pathFindingRequest != null)'
    if source.count(start) != 1 or source.count(end) != 1:
        raise ValueError('Unexpected path cache scan')
    predicate = source.split(start)[1].split(end)[0]
    # Keep the original live fields and distance predicates. A wrapped
    # ring has two contiguous ranges. A break from the first range must
    # also stop the second, and the nearest candidate spans both ranges.
    scan = '''
				var rows = _cache.Rows;
				int index = _cache.First;
				for (int stop = index + _cache.Count; stop > 0; stop -= rows.Length)
				{
					int end = Math.Min(stop, rows.Length);
					for (; index < end; index++)
					{
						var item = rows[index];
''' + indent(predicate, '\t') + '''
					}
					if (index < end) break;
					index = 0;
				}'''
    source = _replace(source, start + predicate + '\n\t\t\t\t}', scan.lstrip())
    source = _replace(source, '''_cache.AddLast(pr);
			while (_cache.Count > 2000)
			{
				_cache.RemoveFirst();
			}''', '_cache.AddLast(pr);')
    return _replace(source, '''LinkedListNode<DXWorldGrid.PathFindingRequest> linkedListNode = _cache.First;
				while (linkedListNode != null)
				{
					LinkedListNode<DXWorldGrid.PathFindingRequest> next = linkedListNode.Next;
					if ((linkedListNode.Value.Mask & mask) != 0)
					{
						_cache.Remove(linkedListNode);
					}
					linkedListNode = next;
				}''', '_cache.RemoveMask(mask);')


_RING = '''private static readonly RouteCache _cache = new RouteCache();

	// Retain live requests, not copies of their fields. Oldest-first order
	// breaks ties in Solve and is also the checkpoint's restore order.
	private sealed class RouteCache
	{
		internal readonly DXWorldGrid.PathFindingRequest[] Rows = new DXWorldGrid.PathFindingRequest[2000];
		internal int Count, First;

		internal void AddLast(DXWorldGrid.PathFindingRequest request)
		{
			int index = First + Count;
			if (index >= Rows.Length) index -= Rows.Length;
			Rows[index] = request;
			if (Count < Rows.Length) Count++;
			else if (++First == Rows.Length) First = 0;
		}

		internal void Clear()
		{
			int n = Math.Min(Count, Rows.Length - First);
			Array.Clear(Rows, First, n);
			if (n < Count) Array.Clear(Rows, 0, Count - n);
			Count = First = 0;
		}

		internal void RemoveMask(uint mask)
		{
			int read = First, write = First;
			for (int left = Count; left > 0; left--)
			{
				var request = Rows[read];
				if ((request.Mask & mask) != 0)
				{
					Rows[read] = null;
					Count--;
				}
				else
				{
					if (write != read)
					{
						Rows[write] = request;
						Rows[read] = null;
					}
					if (++write == Rows.Length) write = 0;
				}
				if (++read == Rows.Length) read = 0;
			}
		}

		// Cold path used only by CheckpointPaths.CaptureRoutes.
		public IEnumerator<DXWorldGrid.PathFindingRequest> GetEnumerator()
		{
			int index = First;
			for (int left = Count; left > 0; left--)
			{
				yield return Rows[index];
				if (++index == Rows.Length) index = 0;
			}
		}
	}'''
