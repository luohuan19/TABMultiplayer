"""Reuse known plain scenery types in optimized cloud tile passes."""


def apply(lab):
    engine = lab / 'TABMP.Game/Engine.cs'
    driver = lab / 'TABMP.Sim/Driver.cs'
    profiler = lab / 'TABMP.Sim/Profiler.cs'
    checksum = lab / 'TABMP.Sim/Checksum.cs'
    updates = {p: p.read_text(encoding='utf-8') for p in (engine, driver, profiler, checksum)}

    def edit(path, before, after):
        if updates[path].count(before) != 1:
            raise ValueError(f'Unexpected local entity pass in {path.name}')
        updates[path] = updates[path].replace(before, after)

    # Info.Plain excludes ZX entities and overrides. Only the type is stable:
    # event subscriptions and height can both change while the object is pooled.
    edit(engine, 'if (!Info(e.GetType()).Plain || _eventOnUpdateEnt(e) != null)', '''return Info(e.GetType()).Plain && UpdateKnownPlain(e);
	}

	internal static bool UpdateKnownPlain(DXEntity e)
	{
		if (_eventOnUpdateEnt(e) != null)''')
    edit(driver, 'private static int _classifyCount;', '''private static int _classifyCount;

	// Each worker owns the same disjoint range as its input chunk. Cache no
	// entity references or decisions about ID, lifecycle, height or delegates.
	private static Type[] _plainTypes;
	private static readonly bool ReuseLocalBuffers =
		Environment.GetEnvironmentVariable("TABMP_PROBE_LOCAL_MERGE") == "1";
	private static IEnumerable<DXEntity>[] _sharedRuns;
	// CLR 4 copies ICollection<T> through a temporary T[] on every AddRange.
	// The coordinator has sole ownership of _shared after classification.
	// Append into its existing capacity, leaving growth to List<T> itself.
	private static class SharedMerge
	{
		private static readonly Action<List<DXEntity>, DXEntity[], int> Append = Bind();

		internal static bool TryAppend(DXEntity[] source, int count)
		{
			if (Append == null || count > _shared.Capacity - _shared.Count) return false;
			Append(_shared, source, count);
			return true;
		}

		private static Action<List<DXEntity>, DXEntity[], int> Bind()
		{
			var type = typeof(List<DXEntity>);
			if (Environment.Version.Major != 4 || type.Assembly.GetName().Name != "mscorlib") return null;
			const System.Reflection.BindingFlags flags = System.Reflection.BindingFlags.Instance |
				System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.DeclaredOnly;
			try
			{
				var items = type.GetField("_items", flags);
				var size = type.GetField("_size", flags);
				var version = type.GetField("_version", flags);
				if (items?.FieldType != typeof(DXEntity[]) || size?.FieldType != typeof(int) ||
					version?.FieldType != typeof(int) || size.IsInitOnly || version.IsInitOnly) return null;
				var list = System.Linq.Expressions.Expression.Parameter(type);
				var source = System.Linq.Expressions.Expression.Parameter(typeof(DXEntity[]));
				var count = System.Linq.Expressions.Expression.Parameter(typeof(int));
				var buffer = System.Linq.Expressions.Expression.Field(list, items);
				var used = System.Linq.Expressions.Expression.Field(list, size);
				var stamp = System.Linq.Expressions.Expression.Field(list, version);
				var copy = System.Linq.Expressions.Expression.Call(typeof(Array), "Copy", null,
					source, System.Linq.Expressions.Expression.Constant(0), buffer, used, count);
				var body = System.Linq.Expressions.Expression.Block(copy,
					System.Linq.Expressions.Expression.AddAssign(used, count),
					System.Linq.Expressions.Expression.PostIncrementAssign(stamp),
					System.Linq.Expressions.Expression.Empty());
				var append = System.Linq.Expressions.Expression.Lambda<Action<List<DXEntity>, DXEntity[], int>>(
					body, list, source, count).Compile();

				// Check the runtime layout against its actual AddRange on a private
				// list before allowing the compiled copy to touch the staging list.
				var probe = new List<DXEntity>(4) { null };
				var sibling = new List<DXEntity>(4) { null };
				var pair = new DXEntity[2];
				probe.AddRange(pair);
				append(sibling, pair, pair.Length);
				if (sibling.Count != probe.Count || (int)version.GetValue(sibling) != (int)version.GetValue(probe) ||
					((DXEntity[])items.GetValue(sibling)).Length != sibling.Capacity) return null;
				return append;
			}
			catch (Exception e) when (e is ArgumentException || e is InvalidOperationException ||
				e is MemberAccessException || e is NotSupportedException || e is System.Security.SecurityException)
			{
				Console.Error.WriteLine("Shared merge binding unavailable: " + e.GetType().Name);
				return null;
			}
		}
	}

	private static bool CacheScenery => ReplayClock.Optimize || ReplayClock.SmoothSeat;
	internal static Type[] PlainTypes => CacheScenery ? _plainTypes : null;
	internal static long PlainHits, PlainMisses, DeferredLocals;''')
    edit(driver, '_classifyList = ents;', '''bool reuseLocalBuffers = ReuseLocalBuffers && ReplayClock.Optimize;
		if (CacheScenery && (_plainTypes == null || _plainTypes.Length < count))
		{
			// During a wave, crossing a chunk boundary should not force all
			// previously classified scenery back through cold type discovery.
			// Each hit still requires the current slot's exact runtime type.
			if (reuseLocalBuffers && _plainTypes != null)
				Array.Resize(ref _plainTypes, (num + num / 4) * Chunk);
			else
				_plainTypes = new Type[num * Chunk];
		}
		if (reuseLocalBuffers && (_sharedRuns == null || _sharedRuns.Length < num))
			Array.Resize(ref _sharedRuns, num);
		_classifyList = ents;''')
    # prepare_checksum subsequently specializes the original merge on the
    # fallback path. Box each ArraySegment<T> only when its range changes.
    # The backing worker array is cleared after AddRange, as before.
    edit(driver, 'int num2 = _chunkSharedN[i];', '''int num2 = _chunkSharedN[i];
			if (reuseLocalBuffers && num2 >= 32)
			{
				if (!SharedMerge.TryAppend(array, num2))
				{
					var run = _sharedRuns[i];
					if (!(run is ArraySegment<DXEntity> segment) ||
						!ReferenceEquals(segment.Array, array) || segment.Count != num2)
						_sharedRuns[i] = run = new ArraySegment<DXEntity>(array, 0, num2);
					_shared.AddRange(run);
				}
				Array.Clear(array, 0, num2);
				continue;
			}''')
    edit(driver, 'List<DXEntity> classifyList = _classifyList;', '''List<DXEntity> classifyList = _classifyList;
		Type[] known = PlainTypes;
		int hits = 0, misses = 0;''')
    anchor = '\t\t\t\tif (!SimContext.IsPrivate(dXEntity.ID) && '
    # Keep the driver's original type test available to prepare.py, including
    # the separate serial path. Anchor on the entire start of this line.
    edit(driver, '\n' + anchor, '''
				if (known != null && ReferenceEquals(known[j], dXEntity.GetType()))
				{
					if (Engine.UpdateKnownPlain(dXEntity)) hits++;
					else array2[num4++] = dXEntity;
				}
				else if (!SimContext.IsPrivate(dXEntity.ID) && ''')
    end = '''				else if (!Engine.TryPlainUpdate(dXEntity))
				{
					array2[num4++] = dXEntity;
				}'''
    edit(driver, end, end + '''
				else if (known != null)
				{
					known[j] = dXEntity.GetType();
					misses++;
				}''')
    edit(driver, '_chunkSharedN[ci] = num3;', '''if (known != null && ReplayClock.Benchmark)
		{
			Interlocked.Add(ref PlainHits, hits);
			Interlocked.Add(ref PlainMisses, misses);
			Interlocked.Add(ref DeferredLocals, num4);
		}
		_chunkSharedN[ci] = num3;''')
    edit(profiler, 'Array.Clear(_phase, 0, _phase.Length);', '''Driver.PlainHits = Driver.PlainMisses = Driver.DeferredLocals = 0;
		Array.Clear(_phase, 0, _phase.Length);''')
    edit(profiler, 'num = Math.Max(1L, _sampled);', '''if (ReplayClock.Benchmark && ReplayClock.Optimize)
			stringBuilder.AppendLine($"  parallel scenery cached={Driver.PlainHits} cold={Driver.PlainMisses} deferred={Driver.DeferredLocals}");
		num = Math.Max(1L, _sampled);''')
    # A type proven plain cannot be a ZX entity. The list may have grown,
    # moved or replaced elements since classification. Recheck the exact type
    # at this index and fall through to the original filter on every miss.
    edit(checksum, 'List<DXEntity> fillList = _fillList;', '''List<DXEntity> fillList = _fillList;
		Type[] plain = Driver.PlainTypes;
		int cached = plain == null ? 0 : plain.Length;''')
    edit(checksum, 'DXEntity dXEntity = fillList[i];', '''DXEntity dXEntity = fillList[i];
			if (i < cached && dXEntity != null && ReferenceEquals(plain[i], dXEntity.GetType())) continue;''')
    for path, text in updates.items():
        path.write_text(text, encoding='utf-8')
