using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Drawing;
using System.Linq;
using System.Reflection;
using System.Runtime.ExceptionServices;
using System.Runtime.InteropServices;
using System.Security;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// Rebuilds the physics (Chipmunk) space in a canonical order. The native space keeps its bodies, shapes and
/// collision pairs in the order they were added; a game loaded from a save, one that has run for an hour and one that
/// was repaired add them in different orders, and the solver's results depend on that order. At tick 0 of every start
/// state (and at a repair) every body is read, sorted by a canonical key and created again in a new space, so every PC
/// steps physics identically.
/// <para>It also aligns the static walls with the host's (<see cref="ReconcileWalls"/>) and runs the physics actions
/// the engine queued (<see cref="RunQueue"/>) at a fixed point.</para>
/// </summary>
public static class PhysicsRebuild
{
	/// <summary>
	/// The canonical sort key: group (0 = a shared unit's own body, 1 = another entity's body, 2 = an extra body of an
	/// entity, 3 = no entity), then the unit's id, type, shape, position and size.
	/// </summary>
	private struct Key : IComparable<Key>
	{
		public int Group;

		public ulong Id;

		public string Type;

		public float X;

		public float Y;

		public float W;

		public float H;

		public int Shape;

		public int CompareTo(Key o)
		{
			int num = Group.CompareTo(o.Group);
			if (num != 0)
			{
				return num;
			}
			num = Id.CompareTo(o.Id);
			if (num != 0)
			{
				return num;
			}
			num = string.CompareOrdinal(Type, o.Type);
			if (num != 0)
			{
				return num;
			}
			num = Shape.CompareTo(o.Shape);
			if (num != 0)
			{
				return num;
			}
			num = X.CompareTo(o.X);
			if (num != 0)
			{
				return num;
			}
			num = Y.CompareTo(o.Y);
			if (num != 0)
			{
				return num;
			}
			num = W.CompareTo(o.W);
			if (num != 0)
			{
				return num;
			}
			return H.CompareTo(o.H);
		}
	}

	/// <summary>Everything needed to recreate one body (read from the native body before the old space is dropped).</summary>
	private sealed class Rec
	{
		public DXPhysicBody B;

		public IntPtr Handle;

		public IntPtr UserData;

		public PointF Pos;

		public PointF Vel;

		public PointF Force;

		public SizeF Size;

		public float Mass;

		public float Angle;

		public DXBodyType Type;

		public uint Cat;

		public uint Col;

		public Key K;
	}

	/// <summary>A static wall body: position, size, mass and collision masks (sent in start.bin).</summary>
	public struct StaticRect
	{
		public float X;

		public float Y;

		public float W;

		public float H;

		public float Mass;

		public uint Cat;

		public uint Col;
	}

	/// <summary>DXVision's native physics API (internal), called by name.</summary>
	private static readonly Type N = typeof(DXGame).Assembly.GetType("DXVision.DXPhysicsNative");

	/// <summary>How each shape's radius follows from the entity size (learned from the existing bodies, see LearnRadius).</summary>
	private static readonly Dictionary<DXPhysicalShape, Func<SizeF, float>> _radius = new Dictionary<DXPhysicalShape, Func<SizeF, float>>();

	/// <summary>The old handles, to put back if the rebuild fails half way.</summary>
	private static readonly List<(DXPhysicBody, IntPtr)> _undo = new List<(DXPhysicBody, IntPtr)>();

	private static MethodInfo M(string n)
	{
		return N.GetMethod(n, BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
	}

	private static object Call(string n, params object[] a)
	{
		return M(n).Invoke(null, a);
	}

	[HandleProcessCorruptedStateExceptions]
	[SecurityCritical]
	/// <summary>
	/// Bodies that couldn't be read (their native memory throws) would stay in the old, no-longer-stepped space: each
	/// one's entity makes a new body in the new space with its own CreateBody, as the game would.
	/// </summary>
	private static void RecreateUnreadable(List<DXPhysicBody> left, ConcurrentQueue<Action> queue)
	{
		int made = 0, skipped = 0;
		var kinds = new Dictionary<string, int>();
		foreach (DXPhysicBody b in left.ToList())
		{
			DXEntity e = b?.GameEntity;
			// the same conditions as CreateBody's, so it never just drops the body
			if (e == null || e.Disposed || e.Body != b || e.PhysicalType == 0 || e.PhysicsDisabled || !e.InScene || e.Size.IsEmpty)
			{
				skipped++;
				if (skipped <= 3)
				{
					// 0.13.8: which body, and why (one more on one PC only was seen after a repair)
					string why = b == null ? "no body" : e == null ? "no entity" : e.Disposed ? "disposed" : e.Body != b ? "the entity has another body" : e.PhysicalType == 0 ? "no physical type" : e.PhysicsDisabled ? "physics disabled" : !e.InScene ? "not in the scene" : "no size";
					Log.Info($"Physics: body left as it was: {(e == null ? "-" : e.GetType().Name + " #" + e.ID.ToString("X"))} ({why})");
				}
				continue;
			}
			try
			{
				// the old native body is left alone (it may not be readable at all): no native dispose
				b.Handle = IntPtr.Zero;
				e.CreateBody();
				int n = 0;
				while (queue != null && n < 10000 && queue.TryDequeue(out var a))
				{
					a();
					n++;
				}
				if (e.Body != null && e.Body != b && e.Body.Handle != IntPtr.Zero)
				{
					made++;
					string k = e.GetType().Name;
					kinds.TryGetValue(k, out var c);
					kinds[k] = c + 1;
				}
			}
			catch (Exception ex)
			{
				skipped++;
				if (skipped <= 3)
				{
					Log.Warn("Physics: making a new body for " + e.GetType().Name + " failed: " + (ex.InnerException ?? ex).Message);
				}
			}
		}
		if (made + skipped > 0)
		{
			Log.Info($"Physics: {made} unreadable bodies made again in the new space ({string.Join(", ", kinds.Select(x => x.Key + " x" + x.Value))}); {skipped} left as they were");
		}
	}

	private static readonly HashSet<string> _readFailLogged = new HashSet<string>();

	/// <summary>0.19.8: how much of a native body (a Chipmunk cpBody, about 0xB8 bytes) must be readable before it is read.</summary>
	private const int BodyBytes = 0xC0;

	/// <summary>0.19.8b: where a native body keeps its shape pointer, and how much of the shape the getters read (+0x3c, +0x68, +0x6c).</summary>
	private const int ShapeOffset = 0x88;

	private const int ShapeBytes = 0x70;

	/// <summary>0.19.8: the body being read (for the log if a read faults in a way .NET can't catch).</summary>
	public static DXPhysicBody Reading;

	/// <summary>0.19.8: what <see cref="Run"/> was doing; still set on the next frame if the run never finished.</summary>
	public static string Doing;

	/// <summary>0.19.8: true while <see cref="Run"/> holds DXPhysicWorld.Sync (still true if a fault skipped its exit).</summary>
	public static bool HoldsSync;

	/// <summary>0.19.8: set after a rebuild was abandoned by a fault .NET couldn't catch: later rebuilds are skipped.</summary>
	public static bool Faulted;

	/// <summary>0.19.8: a short description of the body being read, for the log.</summary>
	public static string ReadingText()
	{
		DXPhysicBody b = Reading;
		if (b == null)
		{
			return "no body";
		}
		try
		{
			DXEntity e = b.GameEntity;
			return (e == null ? "no entity" : e.GetType().Name + " #" + e.ID.ToString("X")) + ", " + b.Shape + ", handle 0x" + b.Handle.ToInt64().ToString("X");
		}
		catch (Exception ex)
		{
			return "? (" + ex.GetType().Name + ")";
		}
	}

	[HandleProcessCorruptedStateExceptions]
	[SecurityCritical]
	/// <summary>Reads a body's native state; false if reading throws (an AccessViolation for some bodies - logged once per type).</summary>
	private static bool TryRead(DXPhysicBody b, out Rec r)
	{
		r = null;
		// 0.19.8: never touch a body whose native memory isn't there (under Wine/Proton the fault can't be caught)
		Reading = b;
		string why = null;
		if (!NativeMem.CanRead(b.Handle, BodyBytes))
		{
			why = "its native memory isn't there (stale handle)";
		}
		else
		{
			// 0.19.8b: Body_GetType and the mask getters read the body's shape (cpBody+0x88, same in the Steam and GOG
			// DLLs) without a null check: a body without a valid shape (the Ravens) faults there
			IntPtr shape = Marshal.ReadIntPtr(b.Handle, ShapeOffset);
			if (!NativeMem.CanRead(shape, ShapeBytes))
			{
				why = (shape == IntPtr.Zero) ? "it has no native shape" : "its native shape isn't there";
			}
		}
		if (why != null)
		{
			string k0 = b?.GameEntity?.GetType().Name ?? "no entity";
			if (_readFailLogged.Add(k0))
			{
				Log.Info("Physics: a " + k0 + " body can't be read: " + why);
			}
			return false;
		}
		try
		{
			IntPtr handle = b.Handle;
			Rec rec = new Rec
			{
				B = b,
				Handle = handle
			};
			rec.Pos = b.PhysicPosition;
			rec.Size = b.PhysicSize;
			rec.Mass = b.PhysicMass;
			if (float.IsInfinity(rec.Mass) || float.IsNaN(rec.Mass) || rec.Mass <= 0f)
			{
				rec.Mass = 1f;
			}
			rec.Type = b.BodyType;
			rec.Cat = b.CategoryMask;
			rec.Col = b.CollisionMask;
			rec.UserData = (IntPtr)Call("Body_GetUserData", handle);
			rec.Angle = b.PhysicAngle;
			rec.Vel = b.PhysicVelocity;
			rec.Force = b.PhysicForce;
			r = rec;
			return true;
		}
		catch (Exception ex)
		{
			string k = b?.GameEntity?.GetType().Name ?? "no entity";
			if (_readFailLogged.Add(k))
			{
				Log.Info("Physics: a " + k + " body can't be read: " + ex.GetType().Name + ": " + ex.Message);
			}
			return false;
		}
	}

	/// <summary>The body's canonical key (see <see cref="Key"/>).</summary>
	private static Key KeyOf(Rec r)
	{
		DXPhysicBody b = r.B;
		PointF pos = r.Pos;
		SizeF size = r.Size;
		DXEntity gameEntity = b.GameEntity;
		Key key = default(Key);
		key.X = pos.X;
		key.Y = pos.Y;
		key.W = size.Width;
		key.H = size.Height;
		key.Shape = (int)b.Shape;
		key.Type = "";
		Key result = key;
		if (gameEntity != null)
		{
			result.Type = G.NeutralTypeName(gameEntity.GetType());   // 0.14.0: build-neutral (sort key)
			bool flag = gameEntity.Body == b;
			bool flag2 = Hud.ZXEntityType.IsInstanceOfType(gameEntity) && !SimContext.IsPrivate(gameEntity.ID);
			result.Group = (flag ? ((!flag2) ? 1 : 0) : 2);
			if (flag2)
			{
				result.Id = gameEntity.ID;
			}
		}
		else
		{
			result.Group = 3;
		}
		return result;
	}

	/// <summary>Finds, per round shape, whether the native radius is half the width, the width, or something else, from the bodies that exist.</summary>
	private static void LearnRadius(List<Rec> recs)
	{
		DXPhysicalShape[] array = new DXPhysicalShape[2]
		{
			DXPhysicalShape.Circle,
			DXPhysicalShape.None
		};
		foreach (DXPhysicalShape dXPhysicalShape in array)
		{
			int num = 0;
			int num2 = 0;
			int num3 = 0;
			foreach (Rec rec in recs)
			{
				DXPhysicBody b = rec.B;
				DXEntity gameEntity = b.GameEntity;
				if (gameEntity == null || gameEntity.Body != b || b.Shape != dXPhysicalShape || gameEntity.PhysicalType == DXBodyType.Static)
				{
					continue;
				}
				float num4 = gameEntity.Size.Width / 2f;
				float width = rec.Size.Width;
				if (!(num4 <= 0f))
				{
					if (Math.Abs(width - num4) < 0.0001f)
					{
						num++;
					}
					else if (Math.Abs(width - 2f * num4) < 0.0001f)
					{
						num2++;
					}
					else
					{
						num3++;
					}
					if (num + num2 + num3 >= 50)
					{
						break;
					}
				}
			}
			if (num > 0 && num2 == 0)
			{
				_radius[dXPhysicalShape] = (SizeF s) => s.Width;
			}
			else if (num2 > 0 && num == 0)
			{
				_radius[dXPhysicalShape] = (SizeF s) => s.Width / 2f;
			}
			Log.Info($"Physics: {dXPhysicalShape} bodies - size is radius {num}, diameter {num2}, neither {num3}");
		}
		if (!_radius.ContainsKey(DXPhysicalShape.None) && _radius.TryGetValue(DXPhysicalShape.Circle, out var value))
		{
			_radius[DXPhysicalShape.None] = value;
		}
		if (!_radius.ContainsKey(DXPhysicalShape.Circle) && _radius.TryGetValue(DXPhysicalShape.None, out var value2))
		{
			_radius[DXPhysicalShape.Circle] = value2;
		}
	}

	/// <summary>The most queued physics actions run in one go (a guard against an action that queues itself again).</summary>
	private const int QueueGuard = 20000000;

	internal static bool HasPendingActions()
	{
		lock (DXPhysicWorld.Sync)
		{
			var manager = typeof(DXPhysicWorld).GetField("PostMethods", BindingFlags.Static | BindingFlags.NonPublic)?.GetValue(null);
			if (manager == null) return true;
			var jobs = typeof(DXPostMethodManager).GetField("_PendingMethods", BindingFlags.Instance | BindingFlags.NonPublic)?.GetValue(manager);
			return !(jobs is ConcurrentQueue<Action> queue) || !queue.IsEmpty;
		}
	}

	/// <summary>Runs the physics actions the engine queued (body creation etc.) now, so they don't run at a frame-dependent time.</summary>
	public static void RunQueue(string where)
	{
		lock (DXPhysicWorld.Sync)
		{
			DXPostMethodManager obj = typeof(DXPhysicWorld).GetField("PostMethods", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) as DXPostMethodManager;
			ConcurrentQueue<Action> concurrentQueue = typeof(DXPostMethodManager).GetField("_PendingMethods", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(obj) as ConcurrentQueue<Action>;
			int num = 0;
			Action result;
			// 0.16.1: the cap was 100000, which a big map's start passes (a x2 map queues about 106000 actions): the
			// rest ran later, after the host had captured the start state with those bodies missing, so the joining
			// game's copy of those units lost their bodies and the game desynced at once. The cap is now only a
			// guard against an action that keeps queuing itself.
			while (concurrentQueue != null && num < QueueGuard && concurrentQueue.TryDequeue(out result))
			{
				result();
				num++;
			}
			Log.Info($"Physics: ran {num} queued physics actions ({where})" + ((concurrentQueue != null && !concurrentQueue.IsEmpty) ? $" - STOPPED with {concurrentQueue.Count} left" : ""));
		}
	}

	/// <summary>The static wall rectangles (bodies without an entity: the map's walls), for the start state.</summary>
	public static List<StaticRect> StaticWalls()
	{
		List<StaticRect> list = new List<StaticRect>();
		lock (DXPhysicWorld.Sync)
		{
			foreach (DXPhysicBody body in DXPhysicWorld.Bodies)
			{
				if (body != null && !(body.Handle == IntPtr.Zero) && body.GameEntity == null && body.Shape == DXPhysicalShape.Rectangle && TryRead(body, out var r) && r.Type == DXBodyType.Static)
				{
					list.Add(new StaticRect
					{
						X = r.Pos.X,
						Y = r.Pos.Y,
						W = Math.Abs(r.Size.Width),
						H = Math.Abs(r.Size.Height),
						Mass = r.Mass,
						Cat = r.Cat,
						Col = r.Col
					});
				}
			}
		}
		list.Sort(delegate(StaticRect a, StaticRect c)
		{
			int num = a.X.CompareTo(c.X);
			if (num != 0)
			{
				return num;
			}
			num = a.Y.CompareTo(c.Y);
			if (num != 0)
			{
				return num;
			}
			num = a.W.CompareTo(c.W);
			return (num == 0) ? a.H.CompareTo(c.H) : num;
		});
		return list;
	}

	/// <summary>A client makes its static walls the host's: removes the ones the host doesn't have and adds the missing ones.</summary>
	public static void ReconcileWalls(List<StaticRect> host)
	{
		lock (DXPhysicWorld.Sync)
		{
			List<(DXPhysicBody, StaticRect)> list = new List<(DXPhysicBody, StaticRect)>();
			foreach (DXPhysicBody item2 in DXPhysicWorld.Bodies.ToList())
			{
				if (item2 != null && !(item2.Handle == IntPtr.Zero) && item2.GameEntity == null && item2.Shape == DXPhysicalShape.Rectangle && TryRead(item2, out var r2) && r2.Type == DXBodyType.Static)
				{
					list.Add((item2, new StaticRect
					{
						X = r2.Pos.X,
						Y = r2.Pos.Y,
						W = Math.Abs(r2.Size.Width),
						H = Math.Abs(r2.Size.Height),
						Mass = r2.Mass,
						Cat = r2.Cat,
						Col = r2.Col
					}));
				}
			}
			Dictionary<string, int> dictionary = new Dictionary<string, int>();
			foreach (StaticRect item3 in host)
			{
				dictionary.TryGetValue(K(item3), out var value);
				dictionary[K(item3)] = value + 1;
			}
			int num = 0;
			int num2 = 0;
			foreach (var item4 in list)
			{
				DXPhysicBody item = item4.Item1;
				string key = K(item4.Item2);
				if (dictionary.TryGetValue(key, out var value2) && value2 > 0)
				{
					dictionary[key] = value2 - 1;
					continue;
				}
				item.Dispose();
				num++;
			}
			foreach (StaticRect item5 in host)
			{
				string key2 = K(item5);
				if (dictionary.TryGetValue(key2, out var value3) && value3 > 0)
				{
					dictionary[key2] = value3 - 1;
					DXPhysicBody dXPhysicBody = DXPhysicBody.CreateRectangle(item5.Mass, new RectangleF(item5.X - item5.W / 2f, item5.Y - item5.H / 2f, item5.W, item5.H), DXBodyType.Static);
					if (dXPhysicBody != null && dXPhysicBody.Handle != IntPtr.Zero)
					{
						dXPhysicBody.CategoryMask = item5.Cat;
						dXPhysicBody.CollisionMask = item5.Col;
						num2++;
					}
				}
			}
			Log.Info($"Physics walls: host {host.Count}, here {list.Count}; removed {num}, added {num2}");
		}
		static string K(StaticRect r)
		{
			return $"{r.X:R},{r.Y:R},{r.W:R},{r.H:R},{r.Cat},{r.Col}";
		}
	}

	[HandleProcessCorruptedStateExceptions]
	[SecurityCritical]
	/// <summary>
	/// The rebuild: run the queued actions, read every body, sort them canonically, create a new space with the same
	/// callbacks, create every body again in that order with its state, switch the engine to the new space and reorder
	/// its body list to match. On any failure the old handles are restored.
	/// </summary>
	public static void Run()
	{
		string text = "start";
		_undo.Clear();
		bool flag = false;
		if (Faulted)
		{
			Log.Warn("Physics rebuild skipped (an earlier one was stopped by a native fault)");
			return;
		}
		NativeMem.Reset();
		Reading = null;
		Doing = "start";
		try
		{
			lock (DXPhysicWorld.Sync)
			{
				HoldsSync = true;
				try
				{
				DXPostMethodManager obj = typeof(DXPhysicWorld).GetField("PostMethods", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null) as DXPostMethodManager;
				ConcurrentQueue<Action> concurrentQueue = typeof(DXPostMethodManager).GetField("_PendingMethods", BindingFlags.Instance | BindingFlags.NonPublic).GetValue(obj) as ConcurrentQueue<Action>;
				Log.Info($"Physics: running {concurrentQueue?.Count ?? (-1)} queued physics actions");
				int num = 0;
				Action result;
				while (concurrentQueue != null && num < QueueGuard && concurrentQueue.TryDequeue(out result))
				{
					result();
					num++;
				}
				Log.Info($"Physics: ran {num} queued actions, {concurrentQueue?.Count ?? (-1)} left");
				text = Doing = "listing bodies";
				List<DXPhysicBody> list = DXPhysicWorld.Bodies.Where((DXPhysicBody b) => b != null && b.Handle != IntPtr.Zero).ToList();
				List<Rec> list2 = new List<Rec>(list.Count);
				Dictionary<string, int> dictionary = new Dictionary<string, int>();
				foreach (DXPhysicBody item4 in list)
				{
					if (TryRead(item4, out var r2))
					{
						list2.Add(r2);
						continue;
					}
					string key = item4.GameEntity?.GetType().Name ?? "no entity";
					dictionary.TryGetValue(key, out var value);
					dictionary[key] = value + 1;
				}
				Log.Info($"Physics: {list.Count} bodies with a native handle, {list2.Count} readable" + ((dictionary.Count > 0) ? ("; unreadable: " + string.Join(", ", dictionary.Select((KeyValuePair<string, int> x) => x.Key + " x" + x.Value))) : ""));
				Log.Info("Physics bodies: " + string.Join(", ", from x in list2
					group x by string.Format("{0}/{1}/{2}", x.B.Shape, x.Type, (x.B.GameEntity == null) ? "no entity" : ((x.B.GameEntity.Body == x.B) ? "main" : "extra")) into g
					select g.Key + " x" + g.Count()));
				text = Doing = "learning sizes";
				LearnRadius(list2);
				List<DXPhysicalShape> list3 = (from x in list2
					where x.B.Shape != DXPhysicalShape.Rectangle && !_radius.ContainsKey(x.B.Shape)
					select x.B.Shape).Distinct().ToList();
				if (list3.Count > 0)
				{
					Log.Warn("Physics rebuild skipped (unknown size semantics for " + string.Join(",", list3) + ")");
					return;
				}
				text = Doing = "sorting";
				foreach (Rec item5 in list2)
				{
					item5.K = KeyOf(item5);
				}
				list2.Sort((Rec a, Rec c) => a.K.CompareTo(c.K));
				text = Doing = "creating space";
				IntPtr intPtr = (IntPtr)Call("Space_Create", 0f, 0f, 10);
				object value2 = typeof(DXPhysicWorld).GetField("CollisionCallback", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
				object value3 = typeof(DXPhysicWorld).GetField("SeparationCallback", BindingFlags.Static | BindingFlags.NonPublic).GetValue(null);
				Call("Space_SetCollisionCallback", intPtr, value2);
				Call("Space_SetSeparationCallback", intPtr, value3);
				int num2 = 0;
				int num3 = 0;
				int num4 = 0;
				text = Doing = "recreating bodies";
				foreach (Rec item6 in list2)
				{
					DXPhysicBody b2 = item6.B;
					if (num2 % 1000 == 0)
					{
						text = string.Format("recreating body {0} ({1}, {2})", num2, b2.Shape, b2.GameEntity?.GetType().Name ?? "no entity");
					}
					IntPtr intPtr2 = b2.Shape switch
					{
						DXPhysicalShape.Circle => (IntPtr)Call("Body_CreateCircle", intPtr, item6.Mass, item6.Pos.X, item6.Pos.Y, _radius[b2.Shape](item6.Size)), 
						DXPhysicalShape.Rectangle => (IntPtr)Call("Body_CreateRectangle", intPtr, item6.Mass, item6.Pos.X, item6.Pos.Y, Math.Abs(item6.Size.Width), Math.Abs(item6.Size.Height)), 
						_ => (IntPtr)Call("Body_Create", intPtr, item6.Mass, item6.Pos.X, item6.Pos.Y, _radius[b2.Shape](item6.Size)), 
					};
					if (intPtr2 == IntPtr.Zero)
					{
						num3++;
						continue;
					}
					_undo.Add((b2, item6.Handle));
					b2.Handle = intPtr2;
					Call("Body_SetUserData", intPtr2, item6.UserData);
					b2.BodyType = item6.Type;
					b2.CategoryMask = item6.Cat;
					b2.CollisionMask = item6.Col;
					if (b2.GameEntity != null && b2.GameEntity.BodyCollisionCallbackActive)
					{
						Call("Body_SetCollisionCallbackType", intPtr2, 1u);
					}
					b2.PhysicAngle = item6.Angle;
					b2.PhysicVelocity = item6.Vel;
					b2.PhysicForce = item6.Force;
					if (b2.PhysicPosition != item6.Pos)
					{
						b2.PhysicPosition = item6.Pos;
					}
					if (b2.PhysicSize != item6.Size)
					{
						num4++;
						if (num4 <= 5)
						{
							Log.Warn($"Physics: size changed on rebuild {item6.Size} -> {b2.PhysicSize} ({b2.Shape})");
						}
					}
					num2++;
				}
				List<(DXPhysicBody, Key)> list4 = list2.Select((Rec r) => (b: r.B, k: r.K)).ToList();
				text = Doing = "switching space";
				DXPhysicWorld.Handle = intPtr;
				flag = true;
				text = Doing = "reordering list";
				FieldInfo field = typeof(DXPhysicBody).GetField("_Index", BindingFlags.Instance | BindingFlags.NonPublic);
				List<DXPhysicBody> bodies = DXPhysicWorld.Bodies;
				HashSet<DXPhysicBody> moved = new HashSet<DXPhysicBody>(list4.Select<(DXPhysicBody, Key), DXPhysicBody>(((DXPhysicBody b, Key k) k) => k.b));
				List<DXPhysicBody> list5 = bodies.Where((DXPhysicBody b) => b == null || !moved.Contains(b)).ToList();
				bodies.Clear();
				foreach (var item7 in list4)
				{
					DXPhysicBody item = item7.Item1;
					bodies.Add(item);
				}
				bodies.AddRange(list5);
				for (int i = 0; i < bodies.Count; i++)
				{
					if (bodies[i] != null)
					{
						field.SetValue(bodies[i], i);
					}
				}
				Log.Info($"Physics space rebuilt: {num2} bodies in canonical order ({num3} failed, {num4} changed size, {list5.Count} without native body)");
				// 0.12.4: bodies that couldn't be read stayed in the old space, which is no longer stepped: their units froze
				// (colonists that were inside a building at a resync walked on the spot once they came out). Each one's
				// entity now makes a fresh body in the new space, the way the game makes one (its own CreateBody).
				if (Config.Current == null || Config.Current.BodyFix)
				{
					RecreateUnreadable(list5, concurrentQueue);
				}
				}
				finally
				{
					HoldsSync = false;
				}
			}
			Doing = null;
		}
		catch (Exception ex)
		{
			Doing = null;
			Log.Error("Physics rebuild failed while " + text, ex.InnerException ?? ex);
			if (!flag && _undo.Count > 0)
			{
				foreach (var item8 in _undo)
				{
					DXPhysicBody item2 = item8.Item1;
					IntPtr item3 = item8.Item2;
					item2.Handle = item3;
				}
				Log.Warn($"Physics rebuild undone ({_undo.Count} bodies back on their original handles)");
			}
		}
		_undo.Clear();
	}
}
