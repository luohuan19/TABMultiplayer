"""Prepare cloud save validation and the optional optimized per-tick checksum scan."""


def _replace(source, old, new):
    if source.count(old) != 1:
        raise ValueError('Unexpected checksum preparation hook: ' + old)
    return source.replace(old, new)


def _job(source, name):
    signature = 'private static readonly Action<int> ' + name + ' = delegate(int ci)'
    if source.count(signature) != 1:
        raise ValueError('Missing classifier or checksum worker: ' + name)
    start = source.index(signature)
    end = source.index('\n\t};', start) + len('\n\t};')
    return source[start:end]


def apply(lab):
    # Run after the cached plain-type pass, before any further specialization
    # of the plain update delegate. Keep the ordinary inner loops untouched.
    driver = lab / 'TABMP.Sim/Driver.cs'
    checksum = lab / 'TABMP.Sim/Checksum.cs'
    profiler = lab / 'TABMP.Sim/Profiler.cs'
    d, c, p = (path.read_text(encoding='utf-8') for path in (driver, checksum, profiler))
    engine = (lab / 'TABMP.Game/Engine.cs').read_text(encoding='utf-8')
    if ('value.Plain = !value.IsZX &&' not in engine or
            'private const int Chunk = 2048;' not in d or 'private const int FillChunk = 4096;' not in c):
        raise ValueError('Unexpected background classification or chunk boundaries')
    classify = _job(d, '_classify')
    short = _replace(classify, '_classify = delegate', '_shortClassify = delegate')
    # On the verified GOG build LastH is a plain, nonvirtual auto-property.
    # An identical write on an already classified plain type without an
    # event has no effect, whether the entity is live, pooled or disposed.
    # Use exact floating-point bits so -0 and NaN payloads survive unchanged.
    method = 'internal static bool UpdateKnownPlain(DXEntity e)'
    engine = _replace(engine, method, '''[MethodImpl(MethodImplOptions.AggressiveInlining)]
	internal static unsafe bool SamePlainHeight(DXEntity e)
	{
		if (_eventOnUpdateEnt(e) != null) return false;
		float current = _h(e), recorded = e.LastH;
		return *(uint*)&current == *(uint*)&recorded;
	}

	''' + method)
    live = 'if (dXEntity != null && !dXEntity.Disposed && !Engine.FreeingToPool(dXEntity))'
    short = _replace(short, live, '''if (readPlain && dXEntity != null && ReferenceEquals(known[j], dXEntity.GetType()) &&
				Engine.SamePlainHeight(dXEntity))
			{
				hits++;
				continue;
			}
			''' + live)
    short = _replace(short, 'Type[] known = PlainTypes;', '''Type[] known = PlainTypes;
		bool readPlain = known != null && Checksum.ShortCheck.ReadPlain;''')
    short = _replace(short, 'int num4 = 0;', '''int num4 = 0;
		int cursor = num;
		int[] candidates = Checksum.ShortCheck.Indices;''')
    # The only omission is an exact runtime type already proved non-ZX.
    # In particular neither the shared list nor the live flags can decide
    # who will be eligible later, after updates, pooling and ID assignment.
    known = '''if (known != null && ReferenceEquals(known[j], dXEntity.GetType()))
				{
					if (Engine.UpdateKnownPlain(dXEntity)) hits++;
					else array2[num4++] = dXEntity;'''
    short = _replace(short, known, known + '\n\t\t\t\t\tcontinue;')
    boundary = '\t\t}\n\t\tif (known != null && ReplayClock.Benchmark)'
    short = _replace(short, boundary, '''			candidates[cursor++] = j;
		}
		Checksum.ShortCheck.End[ci] = cursor + 1;
		if (known != null && ReplayClock.Benchmark)''')
    d = _replace(d, classify, classify + '\n\n\t' + short)
    dispatch = 'TilePhase.ParallelFor(num, _classify, ThreadsWanted);'
    d = _replace(d, dispatch, '''if (Checksum.ShortCheck.Enabled)
		{
			Checksum.ShortCheck.Begin(ents, count, num);
			TilePhase.ParallelFor(num, _shortClassify, ThreadsWanted,
				Checksum.ShortCheck.ReadPlain ? TilePhase.WaitPhase.Classify : TilePhase.WaitPhase.Default);
			Checksum.ShortCheck.Complete = true;
		}
		else ''' + dispatch)

    # Merge runs in the same chunk order. ArraySegment implements
    # ICollection<T>, allowing List.AddRange to bulk-copy a nonempty run.
    merge = '''			for (int j = 0; j < num2; j++)
			{
				_shared.Add(array[j]);
				array[j] = null;
			}'''
    d = _replace(d, merge, '''			if (num2 >= 32 && Checksum.ShortCheck.Enabled)
			{
				_shared.AddRange(new ArraySegment<DXEntity>(array, 0, num2));
				Array.Clear(array, 0, num2);
			}
			else
			{
''' + '\n'.join('	' + line for line in merge.splitlines()) + '''
			}''')

    fill = _job(c, '_fillChunk')
    narrow = _replace(fill, '_fillChunk = delegate', '_shortFillChunk = delegate')
    narrow = _replace(narrow, '''int num = ci * 4096;
		int num2 = Math.Min(fillList.Count, num + 4096);''', '''int stripe = ShortCheck.Stripe;
		int start = stripe > 0 ? ci : 2 * ci;
		int stop = stripe > 0 ? ci + 1 : Math.Min(ShortCheck.Blocks, start + 2);''')
    # Reuse the exact filter and row writer, including type hashing and
    # floating-point bits. Each output chunk holds at most 4096 rows.
    narrow = _replace(narrow, '''for (int i = num; i < num2; i++)
		{
			DXEntity dXEntity = fillList[i];''', '''for (int block = start; block < stop; block++)
		for (int k = stripe > 0 ? block * stripe : block * 2048,
			end = stripe > 0 ? Math.Min(k + stripe, ShortCheck.Used) : ShortCheck.End[block] - 1; k < end; k++)
		{
			int i = ShortCheck.Indices[k];
			if (i >= fillList.Count) return; // Changed range. The coordinator will rescan.
			DXEntity dXEntity = fillList[i];''')
    # TypeHash takes a global lock even on a hit. Its values are immutable
    # for the lifetime of this engine. Only the original method may create
    # a mapping or write the name table, including for a worker's first hit.
    narrow = _replace(narrow, 'Type type = null;', """var types = stripe > 0 ? ShortCheck.WorkerTypes : null;
		Type type = null;""")
    narrow = _replace(narrow, 'type2 = TypeHash(type3);', """if (types == null || !types.TryGetValue(type3, out type2))
					{
						type2 = TypeHash(type3);
						if (types != null) types[type3] = type2;
					}""")
    c = _replace(c, fill, fill + '\n\n\t' + narrow + _STATE)
    c = _replace(c, 'int FillParallel(List<DXEntity> list, ref Row[] buf)',
                 'int FillParallel(List<DXEntity> list, ref Row[] buf, long tick)')
    c = _replace(c, 'FillParallel(list, ref array);', 'FillParallel(list, ref array, tick);')
    # A paused or empty room can validate many saves between two ticks.
    # Publishing both checks as tick -1 would evict the native frame needed
    # for a return checkpoint and for the first delta after resuming.
    c = _replace(c, 'public static Snapshot Take(long tick)', '''public static Snapshot Take(long tick) => Capture(tick, true);

	internal static byte[] SaveBoundary()
	{
		Snapshot snapshot = Capture(-1, false);
		try { return Serialize(snapshot); }
		finally
		{
			Row[] rows = snapshot.Release();
			lock (_recent)
			{
				if (rows != null && _free.Count < 16) _free.Push(rows);
			}
		}
	}

	private static Snapshot Capture(long tick, bool publish)''')
    publish = '''lock (_recent)
		{
			if (_recent.TryGetValue(tick, out var value))'''
    c = _replace(c, publish, 'if (!publish) return snapshot;\n\t\t' + publish)
    # Keep both dispatches in FillParallel so CallerMemberName attributes
    # worker time to the same phase as before.
    c = _replace(c, 'TilePhase.ParallelFor(num, _fillChunk, TilePhase.Threads);',
                 '''bool reused = false;
			if (ShortCheck.Enabled)
			{
				try
				{
					ShortCheck.Total += list.Count;
					int candidates = ShortCheck.Count(list, tick);
					if (candidates >= 0)
					{
						TilePhase.ParallelFor(num, _shortFillChunk, TilePhase.Threads,
							ShortCheck.Stripe > 0 ? TilePhase.WaitPhase.Checksum : TilePhase.WaitPhase.Default);
						reused = ShortCheck.Matches(list, tick);
					}
					if (reused)
					{
						ShortCheck.Candidates += candidates;
						ShortCheck.Hits++;
					}
					else
					{
						ShortCheck.Fallback++;
						// A changed range can cross a 4096-slot boundary.
						num = (list.Count + FillChunk - 1) / FillChunk;
						if (_chunkRows.Length < num)
						{
							Array.Resize(ref _chunkRows, num);
							Array.Resize(ref _chunkN, num);
						}
					}
				}
				finally { ShortCheck.Clear(); }
			}
			if (!reused) TilePhase.ParallelFor(num, _fillChunk, TilePhase.Threads);''')
    p = _replace(p, 'Driver.PlainHits = Driver.PlainMisses = Driver.DeferredLocals = 0;',
                 '''Driver.PlainHits = Driver.PlainMisses = Driver.DeferredLocals = 0;
		Checksum.ShortCheck.Reset();''')
    report = 'num = Math.Max(1L, _sampled);'
    p = _replace(p, report, '''if (Checksum.ShortCheck.Enabled)
			stringBuilder.AppendLine(Checksum.ShortCheck.Report);
		''' + report)
    for path, text in ((driver, d), (checksum, c), (profiler, p),
                       (lab / 'TABMP.Game/Engine.cs', engine)):
        path.write_text(text, encoding='utf-8')


_STATE = '''

	// A classification is consumable once, at the end of the same tick.
	// Index buffers are disjoint between workers and never hold entity state.
	internal static class ShortCheck
	{
		static readonly bool Requested = Environment.GetEnvironmentVariable("TABMP_PROBE_SHORT_CHECK") == "1";
		internal static bool Enabled => Requested && ReplayClock.Optimize;
		internal static int[] Indices, End;
		static readonly bool Balance = Environment.GetEnvironmentVariable("TABMP_PROBE_CHECK_BALANCE") == "1";
		internal static int Blocks, Stripe, Used;
		internal static long Packed;
		[System.ThreadStatic] private static Dictionary<Type, int> _workerTypes;
		internal static Dictionary<Type, int> WorkerTypes =>
			_workerTypes ?? (_workerTypes = new Dictionary<Type, int>());
		internal static bool Complete, ReadPlain;
		internal static long Hits, Fallback, Candidates, Total;
		static List<DXEntity> source;
		static List<DXEntity>.Enumerator stamp;
		static int length;
		static long tick;

		internal static string Report =>
			$"  parallel short-check hits={Hits} fallback={Fallback} candidates={Candidates} total={Total} packed={Packed}";

		internal static void Reset()
		{
			Clear();
			Hits = Fallback = Candidates = Total = Packed = 0;
		}

		internal static void Clear()
		{
			Complete = false;
			source = null;
			stamp = default;
		}

		internal static void Begin(List<DXEntity> list, int count, int blocks)
		{
			Complete = false;
			ReadPlain = ModInfo.Build?.Id == "gog" && ModInfo.Build.Md5 == ModInfo.ExpectedExeMd5;
			source = list;
			length = count;
			tick = SimContext.Tick;
			stamp = list.GetEnumerator();
			Blocks = blocks;
			if (End == null || End.Length < blocks)
			{
				End = new int[blocks];
				Indices = new int[blocks * 2048];
			}
			else Array.Clear(End, 0, blocks);
		}

		internal static bool Matches(List<DXEntity> list, long at)
		{
			if (!Complete || tick != at || !ReferenceEquals(source, list) || length != list.Count ||
				Blocks != (length + 2047) / 2048) return false;
			// A copy of the unadvanced enumerator checks List<T>'s version
			// without reading private fields, including same-count replacement.
			var check = stamp;
			try { return check.MoveNext(); }
			catch (InvalidOperationException) { return false; }
		}
		internal static int Count(List<DXEntity> list, long at)
		{
			Stripe = Used = 0;
			if (!Matches(list, at)) return -1;
			int candidates = 0;
			for (int i = 0; i < Blocks; i++)
			{
				// Zero is reserved for a missing worker result.
				int n = End[i] - 1 - i * 2048;
				if (n < 0 || n > Math.Min(2048, list.Count - i * 2048)) return -1;
				candidates += n;
			}
			if (Balance && ReadPlain && candidates >= 1024 && Blocks >= 8 && candidates < length)
			{
				// The index is consumed once. Compact after all classifier
				// jobs finish, never moving an index past an unread block.
				// Array.Copy handles a partially overlapping source range.
				for (int block = 0; block < Blocks; block++)
				{
					int start = block * 2048, n = End[block] - 1 - start;
					if (n != 0 && start != Used) Array.Copy(Indices, start, Indices, Used, n);
					Used += n;
				}
				// Retain the same number of output buffers. Even an almost
				// full index fits because candidates cannot exceed length.
				int jobs = (Blocks + 1) / 2;
				Stripe = (candidates + jobs - 1) / jobs;
				Packed++;
			}
			return candidates;
		}
	}'''
