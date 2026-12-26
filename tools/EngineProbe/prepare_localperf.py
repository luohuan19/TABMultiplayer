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
	private static bool CacheScenery => ReplayClock.Optimize || ReplayClock.SmoothSeat;
	internal static Type[] PlainTypes => CacheScenery ? _plainTypes : null;
	internal static long PlainHits, PlainMisses, DeferredLocals;''')
    edit(driver, '_classifyList = ents;', '''if (CacheScenery && (_plainTypes == null || _plainTypes.Length < count))
			_plainTypes = new Type[num * Chunk];
		_classifyList = ents;''')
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
