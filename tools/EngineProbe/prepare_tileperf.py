"""Reduce redundant tile work and balance independent jobs in optimized cloud rooms."""

from textwrap import indent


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
    # Boot assigns ModInfo.Build after matching the actual executable.
    # Read it at the tick boundary, never cache ModInfo's GOG default at
    # class initialization. Other builds retain the serial indexing path.
    build = "/// <summary>\n\t/// Sorts this tick's shared units into tiles by their cell"
    d = _replace(d, build, CELL_JOBS + build)
    start = '\t\tint num2 = 0;\n\t\tfor (int j = 0; j < count; j++)\n\t\t{\n\t\t\tDXEntity unit = _shared[j];'
    end = '\n\t\tint num6 = 0;\n\t\t_allCount = 0;'
    if d.count(start) != 1 or d.count(end) != 1 or d.index(end) < d.index(start):
        raise ValueError('Unexpected tile indexing loop')
    serial = d[d.index(start) + len('\t\tint num2 = 0;\n'):d.index(end)]
    d = _replace(d, serial, '''		_markResident = null;
		_balanceTiles = false;
		if (ReplayClock.Optimize && ((count >= 8 * TileCellBlock && ThreadsWanted >= 4) ||
			(ThreadsWanted == 3 && TilePhase.ThreeWorkerCells && count >= 4 * TileCellBlock)) &&
			TileCells > 0 && ModInfo.Build?.Id == "gog" && ModInfo.Build.Md5 == ModInfo.ExpectedExeMd5)
			ordered = MapTileCells(count, out num2);
		else
		{
''' + indent(serial, '\t') + '''
		}''')
    # Keep the new read phase separate from the existing sort measurements.
    p = _replace(p, '"pose", "checksum", "other" };', '"pose", "checksum", "other", "cells" };')
    p = _replace(p, 'case "BuildTiles": return 1;', '''case "BuildTiles": return 1;
				case "MapTileCells": return 7;''')
    sort = 'TilePhase.ParallelFor(_allCount, _sortTile, ThreadsWanted);'
    d = _replace(d, sort, 'if (!ordered) ' + sort)
    # Only the job indices are reordered. Both near passes still visit the
    # same 2x2 groups and commit in rank order. Prepare their queue once.
    d = _replace(d, '_tilesEnts = count;', '''if (_balanceTiles) PrepareNearOrder();
		_tilesEnts = count;''')
    queue = 'for (int j = 0; j < num; j++)\n\t\t\t{\n\t\t\t\t_runOrder[j] = j;'
    d = _replace(d, queue, '''if (_balanceTiles && ReplayClock.Optimize && !_tileRev && _orderSeed == 0)
			{
				// Resident compaction mutates the shared queue. Never pass
				// that buffer to either of the two near passes.
				if (!near) QueueBySize(_runOrder, array[i], num);
				TilePhase.RunColour(array[i], num, near ? _nearOrder[i] : _runOrder, _tileEnts, body, ThreadsWanted,
					near: near, residents: _markResident == null ? null : _residentCells);
				continue;
			}
			''' + queue)
    colour = 'TilePhase.RunColour(array[i], num, _runOrder, _tileEnts, body, ThreadsWanted'
    d = _replace(d, colour + ');', colour + ', near: near, residents: _markResident == null ? null : _residentCells);')

    # SysColonists hands out destinations in turn. The game lock protects
    # its cursor but two tiles can still claim each other's destinations.
    p = _replace(p, 'public int Rank;', 'public int Rank;\n\n\t\tinternal bool HasColonist;')
    p = _replace(p, 'private static readonly Action<int> _tileJob = delegate(int i)',
                 COLONIST_TILES + 'private static readonly Action<int> _tileJob = delegate(int i)')
    p = _replace(p, 'RunTile(_run[_runOrder[i]]);', '''Tile tile = _run[_runOrder[i]];
		if (_colonistJob < 0 || !tile.HasColonist) RunTile(tile);
		else if (i == _colonistJob)
		{
			// Only the first queued resident tile owns the group. Use
			// the original ranks even when dense tiles are queued first.
			for (int rank = 0; rank < _t; ++rank)
				if (_run[rank].HasColonist) RunTile(_run[rank]);
		}''')
    p = _replace(p, 'Action<DXEntity> update, int threads, bool near = false)',
                 'Action<DXEntity> update, int threads, bool near = false, bool[] residents = null)')
    p = _replace(p, '_update = update;', '''_update = update;
		int jobs = count;
		// Explicit reverse and shuffle diagnostics also run on one worker.
		_colonistJob = !near && count > 1 && ReplayClock.Optimize && IsColonist != null
			? FindColonistJob(count, residents, ref jobs) : -1;''')
    p = _replace(p, 'ParallelFor(count, _tileJob, threads, near ?', '''if (!near && ReplayClock.Optimize && BalanceTiles && residents != null &&
			jobs >= 4 && jobs <= UnitCosts.Limit && UnitCosts.Enabled)
		{
			UnitCosts.Schedule(jobs);
			ParallelFor(jobs, UnitCosts.Measured, threads, WaitPhase.Shared);
		}
		else ParallelFor(jobs, _tileJob, threads, near ?''')
    p = _replace(p, 'private static int _colonistJob;', 'private static int _colonistJob;\n' + UNIT_COSTS)

    # All jobs in a worker generation are complete before the coordinator
    # drains the lists. Keep a worker-local diagnostic count even on failure.
    p = _replace(p, 'private static Tile _cur;', '''private static Tile _cur;

	[ThreadStatic] private static int _tilesDone;
	[ThreadStatic] private static int _writesDone;''')
    for counter, local in (('OpsCaptured', '_writesDone'), ('TilesRun', '_tilesDone')):
        op = f'Interlocked.Increment(ref {counter});'
        p = _replace(p, op, f'if (ReplayClock.Optimize) {local}++;\n\t\telse {op}')
    done = 'if (_elastic && !LeaveRound()) continue;'
    p = _replace(p, done, '''if (ReplayClock.Optimize)
			{
				if (_tilesDone != 0) Interlocked.Add(ref TilesRun, _tilesDone);
				if (_writesDone != 0) Interlocked.Add(ref OpsCaptured, _writesDone);
				_tilesDone = _writesDone = 0;
			}
			''' + done)

    driver.write_text(d, encoding='utf-8')
    phase.write_text(p, encoding='utf-8')


UNIT_COSTS = '''
	// Reorder only independent jobs in an already compacted colour. The
	// owner of a resident group still processes its members by original
	// rank. Timing never enters entity order, ID assignment or commit.
	private static class UnitCosts
	{
		internal const int Limit = 96;
		internal static readonly bool Enabled =
			Environment.GetEnvironmentVariable("TABMP_PROBE_UNIT_COSTS") == "1";
		internal static readonly Action<int> Measured = Run;
		private static readonly long[] history = new long[2 * 4096];
		private static readonly long[] weights = new long[Limit];
		private static bool reported;

		// The resident job has its own history, even if its representative
		// moves to the front or the same tile becomes independent later.
		private static int Key(int rank, bool group) => _run[rank].Key + (group ? 4096 : 0);

		internal static void Schedule(int jobs)
		{
			if (!reported)
			{
				reported = true;
				Log.Info("UNIT COSTS enabled");
			}
			int group = _colonistJob < 0 ? -1 : _runOrder[_colonistJob];
			for (int i = 0; i < jobs; ++i)
			{
				int rank = _runOrder[i];
				long weight = history[Key(rank, rank == group)];
				if (weight == 0)
				{
					// Cold estimate: one microsecond per entity. Use the
					// combined count for a serial resident job.
					int count = _run[rank].Count;
					if (rank == group)
						for (int j = 0; j < _t; ++j)
							if (j != rank && _run[j].HasColonist) count += _run[j].Count;
					weight = count * Stopwatch.Frequency / 1000000;
				}
				int place = i;
				while (place > 0 && weights[place - 1] < weight)
				{
					_runOrder[place] = _runOrder[place - 1];
					weights[place] = weights[place - 1];
					--place;
				}
				_runOrder[place] = rank;
				weights[place] = weight;
			}
			if (group >= 0) _colonistJob = Array.IndexOf(_runOrder, group, 0, jobs);
		}

		private static void Run(int i)
		{
			int key = Key(_runOrder[i], i == _colonistJob);
			long start = Stopwatch.GetTimestamp();
			_tileJob(i);
			long elapsed = Stopwatch.GetTimestamp() - start;
			// Unique tile keys in this colour, followed by the normal
			// publication barrier. Limit the effect of an isolated stall.
			long previous = history[key];
			history[key] = previous == 0 ? elapsed :
				previous + (Math.Min(elapsed, 3 * previous) - previous) / 4;
		}
	}
'''


COLONIST_TILES = '''internal static Func<DXEntity, bool> IsColonist;
	private static int _colonistJob;
	internal static readonly bool ScheduleResidents =
		Environment.GetEnvironmentVariable("TABMP_PROBE_TILE_SCHEDULE") != "0";
	internal static readonly bool ThreeWorkerCells =
		Environment.GetEnvironmentVariable("TABMP_PROBE_THREE_CELLS") == "1";

	// The coordinator owns these flags up to the existing colour barrier.
	// No worker waits for another, and RunTile keeps its ID range and writes.
	private static int FindColonistJob(int count, bool[] residents, ref int jobs)
	{
		if (residents != null)
		{
			// All resident tiles constitute ONE serial job. Queue it by
			// total size, not by the largest member. Only compact the job
			// list: rank, ID stride and the post-barrier drain use count.
			int group = -1, weight = 0, kept = 0;
			for (int i = 0; i < count; ++i)
			{
				int rank = _runOrder[i];
				Tile tile = _run[rank];
				tile.HasColonist = residents[tile.Key];
				if (!tile.HasColonist) continue;
				if (group < 0) group = i;
				weight += tile.Count;
			}
			if (group < 0 || weight == _run[_runOrder[group]].Count) return -1;
			int owner = _runOrder[group];
			for (int i = group + 1; i < count; ++i)
			{
				int rank = _runOrder[i];
				if (!_run[rank].HasColonist) _runOrder[group + 1 + kept++] = rank;
			}
			jobs = group + 1 + kept;
			while (group > 0 && _run[_runOrder[group - 1]].Count < weight)
			{
				_runOrder[group] = _runOrder[group - 1];
				--group;
			}
			_runOrder[group] = owner;
			return group;
		}
		int first = -1, found = 0;
		for (int i = 0; i < count; ++i)
		{
			Tile tile = _run[_runOrder[i]];
			tile.HasColonist = false;
			int end = tile.Start + tile.Count;
			for (int j = tile.Start; j < end; ++j)
			{
				if (!IsColonist(_ents[j])) continue;
				tile.HasColonist = true;
				if (found++ == 0) first = i;
				break;
			}
		}
		return found > 1 ? first : -1;
	}

	'''


CELL_JOBS = '''private const int TileCellBlock = 512;
	private const int ResidentFlag = 1 << 12;
	private static readonly bool[] _residentCells = new bool[ResidentFlag];
	private static Func<DXEntity, bool> _markResident;
	private static bool _balanceTiles;
	private static readonly int[][] _nearOrder = new int[4][];
	private static readonly int[] _sizeBins = new int[512];

	// Same descending size and ascending rank as ScheduleTiles. Avoid
	// allocating a comparer and closure even for a dense late-wave tile.
	private static void QueueBySize(int[] order, TilePhase.Tile[] tiles, int count)
	{
		const int dense = 511;
		int largest = 0;
		for (int i = 0; i < count; ++i)
		{
			int size = Math.Min(dense, tiles[i].Count);
			++_sizeBins[size];
			if (size > largest) largest = size;
		}
		int heavy = _sizeBins[dense], next = 0;
		for (int size = largest; size >= 0; --size)
		{
			int length = _sizeBins[size];
			_sizeBins[size] = next;
			next += length;
		}
		for (int i = 0; i < count; ++i)
			order[_sizeBins[Math.Min(dense, tiles[i].Count)]++] = i;
		Array.Clear(_sizeBins, 0, largest + 1);
		// Only the first bucket can include different sizes.
		for (int i = 1; i < heavy; ++i)
		{
			int rank = order[i], j = i;
			while (j > 0 && tiles[order[j - 1]].Count < tiles[rank].Count)
			{
				order[j] = order[j - 1];
				--j;
			}
			order[j] = rank;
		}
	}

	private static void PrepareNearOrder()
	{
		for (int i = 0; i < _groupCount.Length; ++i)
		{
			int count = _groupCount[i];
			if (count == 0) continue;
			int[] order = _nearOrder[i];
			if (order == null || order.Length < count)
				order = _nearOrder[i] = new int[_groupTiles[i].Length];
			QueueBySize(order, _groupTiles[i], count);
		}
	}

	// The checked GOG build reads _Cell and _ID without lazy writes. The
	// shared list is complete at this barrier. Workers never update an
	// entity, a tile count, a rank or a random stream in this pass.
	private static readonly Action<int> _readTileCells = delegate(int block)
	{
		int start = block * TileCellBlock;
		int end = Math.Min(start + TileCellBlock, _shared.Count);
		int width = TileCells;
		var resident = _markResident;
		bool ordered = true;
		// Include the pair across the block boundary in the strict ID check.
		ulong previous = start == 0 ? 0 : _shared[start - 1].ID;
		for (int j = start; j < end; ++j)
		{
			var unit = _shared[j];
			Point cell = unit.Cell;
			ulong id = unit.ID;
			if (j > 0 && id <= previous) ordered = false;
			previous = id;
			int x = Math.Max(0, cell.X), y = Math.Max(0, cell.Y);
			int column = width == 16 ? x >> 4 : x / width;
			int row = width == 16 ? y >> 4 : y / width;
			int key = Math.Min(62, column) | (Math.Min(62, row) << 6);
			// The low 12 bits hold a key. Keep this bit in the worker's
			// private range until the existing cell barrier has completed.
			if (resident != null && resident(unit)) key |= ResidentFlag;
			_tileOf[j] = key;
		}
		// Keys are nonnegative. Tag only this worker's first key rather
		// than updating a shared flag or allocating a second results array.
		if (!ordered) _tileOf[start] = ~_tileOf[start];
	};

	private static bool MapTileCells(int count, out int extent)
	{
		bool normal = !_tileRev && _orderSeed == 0;
		if (normal && TilePhase.ScheduleResidents) _markResident = TilePhase.IsColonist;
		TilePhase.ParallelFor((count + TileCellBlock - 1) / TileCellBlock, _readTileCells, ThreadsWanted,
			normal ? TilePhase.WaitPhase.Cells : TilePhase.WaitPhase.Default);
		// ParallelFor initializes the pool options even on the first tick.
		_balanceTiles = normal && TilePhase.BalanceTiles;
		bool ordered = true;
		for (int start = 0; start < count; start += TileCellBlock)
		{
			if (_tileOf[start] >= 0) continue;
			_tileOf[start] = ~_tileOf[start];
			ordered = false;
		}
		extent = 0;
		if (_markResident != null) Array.Clear(_residentCells, 0, _residentCells.Length);
		for (int j = 0; j < count; ++j)
		{
			int key = _tileOf[j];
			if (key >= ResidentFlag)
			{
				_tileOf[j] = key -= ResidentFlag;
				_residentCells[key] = true;
			}
			_tileCount[key]++;
			int column = key & 63, row = key >> 6;
			if (column >= extent) extent = column + 1;
			if (row >= extent) extent = row + 1;
		}
		return ordered;
	}

	'''
