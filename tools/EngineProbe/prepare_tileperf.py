"""Avoid a redundant tile pass and contended counters in optimized cloud rooms."""


def _replace(source, old, new):
    if source.count(old) != 1:
        raise ValueError('Unexpected tile scheduling hook: ' + old)
    return source.replace(old, new)


def apply(lab):
    driver = lab / 'TABMP.Sim/Driver.cs'
    phase = lab / 'TABMP.Sim/TilePhase.cs'
    d = driver.read_text(encoding='utf-8')
    p = phase.read_text(encoding='utf-8')
    d = _replace(d, 'Array.Clear(_tileCount, 0, _tileCount.Length);', '''Array.Clear(_tileCount, 0, _tileCount.Length);
		// The scatter into _tileEnts is stable. A strictly sorted source
		// makes every tile sorted, including tiles spanning several chunks.
		bool ordered = ReplayClock.Optimize || ReplayClock.SmoothSeat;
		bool shift16 = ordered && TileCells == 16;
		ulong previousId = 0;''')
    d = _replace(d, '''Point cell = _shared[j].Cell;
			int num3 = Math.Max(0, cell.X) / TileCells;
			int num4 = Math.Max(0, cell.Y) / TileCells;''', '''DXEntity unit = _shared[j];
			Point cell = unit.Cell;
			if (ordered)
			{
				ulong id = unit.ID;
				if (j > 0 && id <= previousId) ordered = false;
				previousId = id;
			}
			int x = Math.Max(0, cell.X), y = Math.Max(0, cell.Y);
			int num3 = shift16 ? x >> 4 : x / TileCells;
			int num4 = shift16 ? y >> 4 : y / TileCells;''')
    sort = 'TilePhase.ParallelFor(_allCount, _sortTile, ThreadsWanted);'
    d = _replace(d, sort, 'if (!ordered) ' + sort)

    # All jobs in a worker generation are complete before the coordinator
    # drains the lists. Keep a worker-local diagnostic count even on failure.
    p = _replace(p, 'private static Tile _cur;', '''private static Tile _cur;

	[ThreadStatic] private static int _tilesDone;
	[ThreadStatic] private static int _writesDone;''')
    for counter, local in (('OpsCaptured', '_writesDone'), ('TilesRun', '_tilesDone')):
        op = f'Interlocked.Increment(ref {counter});'
        p = _replace(p, op, f'if (ReplayClock.Optimize) {local}++;\n\t\telse {op}')
    done = 'if (Interlocked.Decrement(ref _pending) == 0 && (ReplayClock.Optimize || ReplayClock.SmoothSeat))'
    p = _replace(p, done, '''if (ReplayClock.Optimize)
			{
				if (_tilesDone != 0) Interlocked.Add(ref TilesRun, _tilesDone);
				if (_writesDone != 0) Interlocked.Add(ref OpsCaptured, _writesDone);
				_tilesDone = _writesDone = 0;
			}
			''' + done)

    driver.write_text(d, encoding='utf-8')
    phase.write_text(p, encoding='utf-8')
