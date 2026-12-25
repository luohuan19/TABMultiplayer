using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using Algorithms;
using DXVision;

namespace TABMP.Sim;

/// <summary>
/// Path finding inside the tick. The engine solved path requests on background threads and delivered the results
/// whenever they were ready - a different frame on every PC. Here requests made during a tick are queued and solved at
/// the end of the tick (<see cref="Process"/>), in request order (high priority first), on the tick's thread, each with
/// its own random stream. The engine's recent-path cache is replaced by the mod's own, which only changes inside ticks.
/// </summary>
public static partial class Paths
{
	private static readonly List<DXWorldGrid.PathFindingRequest> _high = new List<DXWorldGrid.PathFindingRequest>();

	private static readonly List<DXWorldGrid.PathFindingRequest> _normal = new List<DXWorldGrid.PathFindingRequest>();

	private static readonly object _lock = new object();

	/// <summary>DXWorldGrid's path finders per cell size (the mod uses the first of each).</summary>
	private static readonly FieldInfo _pathFinders = typeof(DXWorldGrid).GetField("PathFinders", BindingFlags.Static | BindingFlags.NonPublic);

	public static int FindersReset;

	/// <summary>
	/// Recently solved requests (up to 2000): a new request to near the same destination from near the same origin reuses
	/// a path. This is game state - it decides paths - so it is the same on every PC only as long as every PC made the same
	/// requests (see <see cref="ClearCache"/>).
	/// </summary>
	private static readonly LinkedList<DXWorldGrid.PathFindingRequest> _cache = new LinkedList<DXWorldGrid.PathFindingRequest>();

	public static long CacheHits;

	public static long CacheResets;

	public static long CacheResetsIgnored;

	/// <summary>Requests made outside a tick (from drawing / UI): solved by the engine as before, counted for the log.</summary>
	public static long OutsideRequests;

	public static int Pending
	{
		get
		{
			lock (_lock)
			{
				return _high.Count + _normal.Count;
			}
		}
	}

	/// <summary>Queues a request from the tick (in the multi-core simulation, a tile worker's request is captured and queued in tile order).</summary>
	public static void Enqueue(DXWorldGrid.PathFindingRequest r, bool high)
	{
		if (TilePhase.Capture(delegate
		{
			Enqueue(r, high);
		}))
		{
			return;
		}
		lock (_lock)
		{
			(high ? _high : _normal).Add(r);
		}
	}

	/// <summary>Cancels the queued requests of an owner (the game cancels a unit's request when it gets a new order).</summary>
	public static void Cancel(object userData)
	{
		if (TilePhase.Capture(delegate
		{
			Cancel(userData);
		}))
		{
			return;
		}
		lock (_lock)
		{
			foreach (DXWorldGrid.PathFindingRequest item in _high)
			{
				if (item.UserData == userData)
				{
					item.Cancel = true;
					item.Status = DXWorldGrid.PathFindingRequest.TStatus.Cancelled;
				}
			}
			foreach (DXWorldGrid.PathFindingRequest item2 in _normal)
			{
				if (item2.UserData == userData)
				{
					item2.Cancel = true;
					item2.Status = DXWorldGrid.PathFindingRequest.TStatus.Cancelled;
				}
			}
		}
	}

	/// <summary>Solves every queued request, high priority first, each in its own reseed (0x9A7400 + n), and calls its callback.</summary>
	public static void Process()
	{
		Dictionary<int, PathFinderFast[]> dictionary = (Dictionary<int, PathFinderFast[]>)_pathFinders.GetValue(null);
		int num = 0;
		while (true)
		{
			DXWorldGrid.PathFindingRequest pathFindingRequest = null;
			lock (_lock)
			{
				if (_high.Count > 0)
				{
					pathFindingRequest = _high[0];
					_high.RemoveAt(0);
				}
				else if (_normal.Count > 0)
				{
					pathFindingRequest = _normal[0];
					_normal.RemoveAt(0);
				}
			}
			if (pathFindingRequest == null)
			{
				return;
			}
			if (++num > 100000)
			{
				break;
			}
			if (pathFindingRequest.Cancel)
			{
				continue;
			}
			SimContext.Reseed(10122240uL + (ulong)num, 0uL);
			try
			{
				pathFindingRequest.Status = DXWorldGrid.PathFindingRequest.TStatus.Computing;
				if (dictionary != null && dictionary.TryGetValue(pathFindingRequest.CellSize, out var value) && value != null && value.Length != 0)
				{
					Solve(pathFindingRequest, value[0]);
				}
				pathFindingRequest.Status = DXWorldGrid.PathFindingRequest.TStatus.Computed;
				pathFindingRequest.OnPathFound?.Invoke(pathFindingRequest);
				pathFindingRequest.Status = DXWorldGrid.PathFindingRequest.TStatus.Finished;
			}
			catch (Exception e)
			{
				Log.Error("Path request failed", e);
				pathFindingRequest.Status = DXWorldGrid.PathFindingRequest.TStatus.Finished;
			}
		}
		Log.Warn("Path queue runaway; dropping remaining requests");
		Clear();
	}

	/// <summary>0.13.8: forgets the recent paths and resets the path finders' search state, as at a session start (a repair:
	/// both games at the same point between ticks; no requests are queued then).</summary>
	public static int ClearCache()
	{
		int n;
		lock (_cache)
		{
			n = _cache.Count;
			_cache.Clear();
		}
		ResetFinders();
		return n;
	}

	/// <summary>Empties the queues and the cache and resets the finders (a new session).</summary>
	public static void Clear()
	{
		lock (_lock)
		{
			_high.Clear();
			_normal.Clear();
		}
		lock (_cache)
		{
			_cache.Clear();
		}
		ResetFinders();
	}

	/// <summary>
	/// Calls PathFinderFast.ResetSearchState (added by the woven / rebuilt engine) on every finder: their node grids keep
	/// markers from earlier searches, which can change a later search's result.
	/// </summary>
	private static void ResetFinders()
	{
		try
		{
			if (!(_pathFinders.GetValue(null) is IDictionary dictionary))
			{
				return;
			}
			MethodInfo method = typeof(PathFinderFast).GetMethod("ResetSearchState");
			if (method == null)
			{
				Log.Warn("Path finders: this engine has no ResetSearchState (original engine?)");
				return;
			}
			int num = 0;
			foreach (object value in dictionary.Values)
			{
				if (!(value is PathFinderFast[] array))
				{
					continue;
				}
				PathFinderFast[] array2 = array;
				foreach (PathFinderFast pathFinderFast in array2)
				{
					if (pathFinderFast != null)
					{
						method.Invoke(pathFinderFast, null);
						num++;
					}
				}
			}
			FindersReset = num;
			Log.Info($"Path finders: {num} reset (node grid and markers) for the session");
		}
		catch (Exception ex)
		{
			Log.Warn("Path finders reset: " + ex.Message);
		}
	}

	/// <summary>Solves one request: a cached path if one fits (destination within distance/10 cells, 1-12; nearest origin), otherwise a search, which is then cached.</summary>
	private static void Solve(DXWorldGrid.PathFindingRequest pr, PathFinderFast pf)
	{
		if (pr.UseCache)
		{
			int num = DXMath.Limit(1, pr.Origin.DistanceFast(pr.Destiny) / 10, 12);
			int num2 = num;
			DXWorldGrid.PathFindingRequest pathFindingRequest = null;
			lock (_cache)
			{
				foreach (DXWorldGrid.PathFindingRequest item in _cache)
				{
					if (item.CellSize == pr.CellSize && item.Mask == pr.Mask && item.Destiny.InRange(pr.Destiny, num))
					{
						int num3 = item.Origin.DistanceFast(pr.Origin);
						if (num3 <= 1)
						{
							pathFindingRequest = item;
							break;
						}
						if (num3 < num2)
						{
							num2 = num3;
							pathFindingRequest = item;
						}
					}
				}
			}
			if (pathFindingRequest != null)
			{
				pr.Path = pathFindingRequest.Path;
				CacheHits++;
				return;
			}
		}
		pr.Path = DXWorldGrid.FindPath(pr.CellSize, pf, pr.Origin, pr.Destiny, pr.Mask, pr.NearPath, pr.MaxNodes, pr.UseCache);
		if (pr.Path == null)
		{
			return;
		}
		lock (_cache)
		{
			_cache.AddLast(pr);
			while (_cache.Count > 2000)
			{
				_cache.RemoveFirst();
			}
		}
	}

	/// <summary>The game resets its path cache (the map changed): the mod's cache follows, but only from inside a tick (outside, the reset would happen at a different point on each PC).</summary>
	public static void OnCacheReset(uint mask, bool all)
	{
		if (!SimContext.InSim)
		{
			CacheResetsIgnored++;
		}
		else
		{
			if (TilePhase.Capture(delegate
			{
				OnCacheReset(mask, all);
			}))
			{
				return;
			}
			CacheResets++;
			lock (_cache)
			{
				if (all)
				{
					_cache.Clear();
					return;
				}
				LinkedListNode<DXWorldGrid.PathFindingRequest> linkedListNode = _cache.First;
				while (linkedListNode != null)
				{
					LinkedListNode<DXWorldGrid.PathFindingRequest> next = linkedListNode.Next;
					if ((linkedListNode.Value.Mask & mask) != 0)
					{
						_cache.Remove(linkedListNode);
					}
					linkedListNode = next;
				}
			}
		}
	}
}
