using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Reflection;
using DXVision;
using TABMP.Game;

namespace TABMP.Sim;

/// <summary>
/// Copies the exact state of the shared units from one PC to another - the "start state" a joining player applies
/// after loading the host's save (the save rounds floats and drops some fields), and the data a repair sends for the
/// units that differ. For every shared unit (by id) it writes: every field of the entity and its components whose type
/// is plain data (primitives, enums, structs of them), the physics body (position, velocities, force) and, through
/// <see cref="DeepState"/>, the fields that hold objects (lists, orders, references to other units).
/// <para>Format (gzip): count, then per unit: id, the layout (0.20.0: a marker and its segments - type key and field
/// count per object; before: one hash of the field list),
/// plain fields as (index, value), the body, the deep fields as (index, bytes).</para>
/// </summary>
public static class StateSync
{
	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, bool> _supported = new System.Collections.Concurrent.ConcurrentDictionary<Type, bool>();

	private static readonly System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]> _structFields = new System.Collections.Concurrent.ConcurrentDictionary<Type, FieldInfo[]>();

	private static readonly Type _native = typeof(DXGame).Assembly.GetType("DXVision.DXPhysicsNative");

	/// <summary>The physics body's force isn't exposed by DXPhysicBody: read/written through the native physics API.</summary>
	private static readonly Func<IntPtr, PointF> _getForce = (Func<IntPtr, PointF>)Delegate.CreateDelegate(typeof(Func<IntPtr, PointF>), _native.GetMethod("Body_GetForce", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));

	private static readonly Action<IntPtr, float, float> _setForce = (Action<IntPtr, float, float>)Delegate.CreateDelegate(typeof(Action<IntPtr, float, float>), _native.GetMethod("Body_SetForce", BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic));

	private static int _deepErrors;

	/// <summary>Deep fields over 64 KB aren't copied (logged once each).</summary>
	private static readonly HashSet<string> _bigLogged = new HashSet<string>();

	internal static FieldInfo[] StructFields(Type t)
	{
		if (!_structFields.TryGetValue(t, out var value))
		{
			value = _structFields.GetOrAdd(t, t.GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic));
		}
		return value;
	}

	/// <summary>Plain data: primitives, enums, nullables and structs of those (3 levels deep at most); not pointers.</summary>
	public static bool IsPlain(Type t)
	{
		return Supported(t);
	}

	public static void WriteValue(BinaryWriter w, Type t, object v)
	{
		Write(w, t, v);
	}

	public static object ReadValue(BinaryReader r, Type t)
	{
		return Read(r, t);
	}

	private static bool Supported(Type t, int depth = 0)
	{
		if (_supported.TryGetValue(t, out var value))
		{
			return value;
		}
		bool flag;
		if (t == typeof(IntPtr) || t == typeof(UIntPtr))
		{
			flag = false;
		}
		else if (t.IsPrimitive || t.IsEnum)
		{
			flag = true;
		}
		else
		{
			Type underlyingType = Nullable.GetUnderlyingType(t);
			flag = (((object)underlyingType != null) ? Supported(underlyingType, depth + 1) : (t.IsValueType && depth < 3 && StructFields(t).All((FieldInfo f) => Supported(f.FieldType, depth + 1))));
		}
		return _supported.GetOrAdd(t, flag);
	}

	private static void Write(BinaryWriter w, Type t, object v)
	{
		if (t.IsEnum)
		{
			w.Write(Convert.ToInt64(v));
			return;
		}
		switch (Type.GetTypeCode(t))
		{
		case TypeCode.Boolean:
			w.Write((bool)v);
			return;
		case TypeCode.Byte:
			w.Write((byte)v);
			return;
		case TypeCode.SByte:
			w.Write((sbyte)v);
			return;
		case TypeCode.Int16:
			w.Write((short)v);
			return;
		case TypeCode.UInt16:
			w.Write((ushort)v);
			return;
		case TypeCode.Int32:
			w.Write((int)v);
			return;
		case TypeCode.UInt32:
			w.Write((uint)v);
			return;
		case TypeCode.Int64:
			w.Write((long)v);
			return;
		case TypeCode.UInt64:
			w.Write((ulong)v);
			return;
		case TypeCode.Single:
			w.Write((float)v);
			return;
		case TypeCode.Double:
			w.Write((double)v);
			return;
		case TypeCode.Char:
			w.Write((char)v);
			return;
		}
		Type underlyingType = Nullable.GetUnderlyingType(t);
		if (underlyingType != null)
		{
			w.Write(v != null);
			if (v != null)
			{
				Write(w, underlyingType, v);
			}
			return;
		}
		FieldInfo[] array = StructFields(t);
		foreach (FieldInfo fieldInfo in array)
		{
			Write(w, fieldInfo.FieldType, fieldInfo.GetValue(v));
		}
	}

	private static object Read(BinaryReader r, Type t)
	{
		if (t.IsEnum)
		{
			return Enum.ToObject(t, r.ReadInt64());
		}
		switch (Type.GetTypeCode(t))
		{
		case TypeCode.Boolean:
			return r.ReadBoolean();
		case TypeCode.Byte:
			return r.ReadByte();
		case TypeCode.SByte:
			return r.ReadSByte();
		case TypeCode.Int16:
			return r.ReadInt16();
		case TypeCode.UInt16:
			return r.ReadUInt16();
		case TypeCode.Int32:
			return r.ReadInt32();
		case TypeCode.UInt32:
			return r.ReadUInt32();
		case TypeCode.Int64:
			return r.ReadInt64();
		case TypeCode.UInt64:
			return r.ReadUInt64();
		case TypeCode.Single:
			return r.ReadSingle();
		case TypeCode.Double:
			return r.ReadDouble();
		case TypeCode.Char:
			return r.ReadChar();
		default:
		{
			Type underlyingType = Nullable.GetUnderlyingType(t);
			if (underlyingType != null)
			{
				if (!r.ReadBoolean())
				{
					return null;
				}
				return Read(r, underlyingType);
			}
			object obj = Activator.CreateInstance(t);
			FieldInfo[] array = StructFields(t);
			foreach (FieldInfo fieldInfo in array)
			{
				fieldInfo.SetValue(obj, Read(r, fieldInfo.FieldType));
			}
			return obj;
		}
		}
	}

	/// <summary>Never copied: the entity's list index, its id and hash code (identity, not state) and selection (this player's UI).</summary>
	private static bool Skip(string name)
	{
		if (!(name == "_Index") && !(name == "_ID") && !name.Contains("HashCode"))
		{
			return name.StartsWith("[ZX.Components.CSelectable]");
		}
		return true;
	}

	/// <summary>Every field of the entity and of each component, in a fixed order, named "[Component] field" for the log.</summary>
	private static List<(object owner, FieldInfo f, string name)> Fields(DXEntity e)
	{
		List<(object, FieldInfo, string)> list = new List<(object, FieldInfo, string)>();
		FieldInfo[] array = StateDump.FieldsOf(e.GetType());
		foreach (FieldInfo fieldInfo in array)
		{
			list.Add((e, fieldInfo, fieldInfo.Name));
		}
		List<DXComponent> components = e.Components;
		if (components != null)
		{
			foreach (DXComponent item in components)
			{
				if (item == null)
				{
					continue;
				}
				string text = G.ReadableTypeName(item.GetType()) ?? item.GetType().Name;
				array = StateDump.FieldsOf(item.GetType());
				foreach (FieldInfo fieldInfo2 in array)
				{
					if (fieldInfo2.Name != "_Entity")
					{
						list.Add((item, fieldInfo2, "[" + text + "] " + fieldInfo2.Name));
					}
				}
			}
		}
		return list;
	}

	/// <summary>A hash of the field names: two PCs' units only take each other's fields if their layouts match.</summary>
	private static int LayoutHash(List<(object owner, FieldInfo f, string name)> l)
	{
		int num = 17;
		foreach (var item in l)
		{
			// 0.14.0: build-neutral names (the obfuscated field names differ between GOG and Steam).
			num = num * 31 + Checksum.StableHash(G.NeutralTypeName(item.owner.GetType()) + "::" + G.NeutralTypeName(item.f.DeclaringType) + "::" + G.NeutralFieldName(item.f));
		}
		return num;
	}

	/// <summary>0.20.0: marks the per-object layout (segments) in place of the old single layout hash.</summary>
	private const int SegmentsMarker = -2147483647;

	/// <summary>
	/// 0.20.0 (issue #2): the field list as segments - one per object (the entity, then each component), with its type
	/// key and field count. A unit whose component set differs between the two PCs (seen in cross-play games: 60-100
	/// buildings late in a game) was skipped whole by the start state and every repair, so a value only computed at load
	/// (a sawmill's wood from the trees around it) stayed different and every resync desynced again. The fields are now
	/// matched object by object; only a component one side lacks is left out.
	/// </summary>
	private static List<(int key, int count)> Segments(List<(object owner, FieldInfo f, string name)> l)
	{
		List<(int, int)> list = new List<(int, int)>();
		object obj = null;
		for (int i = 0; i < l.Count; i++)
		{
			object item = l[i].owner;
			if (i == 0 || item != obj)
			{
				list.Add((Checksum.StableHash(G.NeutralTypeName(item.GetType())), 0));
				obj = item;
			}
			(int, int) tuple = list[list.Count - 1];
			list[list.Count - 1] = (tuple.Item1, tuple.Item2 + 1);
		}
		return list;
	}

	/// <summary>Sender field index -> this PC's index (-1: no such field here); null when the layouts are the same.</summary>
	private static int[] MapSegments(List<(int key, int count)> theirs, List<(int key, int count)> mine)
	{
		if (theirs.Count == mine.Count && theirs.SequenceEqual(mine))
		{
			return null;
		}
		Dictionary<(int, int), (int, int)> dictionary = new Dictionary<(int, int), (int, int)>();
		Dictionary<int, int> dictionary2 = new Dictionary<int, int>();
		int num = 0;
		foreach (var (num2, num3) in mine)
		{
			dictionary2.TryGetValue(num2, out var value);
			dictionary2[num2] = value + 1;
			dictionary[(num2, value)] = (num, num3);
			num += num3;
		}
		int[] array = new int[theirs.Sum(((int key, int count) x) => x.count)];
		Dictionary<int, int> dictionary3 = new Dictionary<int, int>();
		int num4 = 0;
		foreach (var (num5, num6) in theirs)
		{
			dictionary3.TryGetValue(num5, out var value2);
			dictionary3[num5] = value2 + 1;
			bool flag = dictionary.TryGetValue((num5, value2), out var value3) && value3.Item2 == num6;
			for (int i = 0; i < num6; i++)
			{
				array[num4 + i] = (flag ? (value3.Item1 + i) : (-1));
			}
			num4 += num6;
		}
		return array;
	}

	private static int _layoutLogged;

	private static void LogLayout(DXEntity e, List<(int key, int count)> theirs, List<(object owner, FieldInfo f, string name)> mine)
	{
		if (_layoutLogged >= 12)
		{
			return;
		}
		_layoutLogged++;
		try
		{
			List<string> list = new List<string>();
			object obj = null;
			foreach (var item in mine)
			{
				if (item.owner != obj)
				{
					obj = item.owner;
					list.Add(G.ReadableTypeName(obj.GetType()) ?? obj.GetType().Name);
				}
			}
			HashSet<int> theirKeys = new HashSet<int>(theirs.Select(((int key, int count) x) => x.key));
			List<(int, int)> mineSeg = Segments(mine);
			IEnumerable<string> onlyHere = list.Where((string n, int i) => i < mineSeg.Count && !theirKeys.Contains(mineSeg[i].Item1));
			HashSet<int> myKeys = new HashSet<int>(mineSeg.Select(((int, int) x) => x.Item1));
			int onlyThere = theirs.Count(((int key, int count) x) => !myKeys.Contains(x.key));
			Log.Info($"State sync: {G.ReadableTypeName(e.GetType())} #{e.ID:X} has a different component set: {mineSeg.Count} objects here, {theirs.Count} there; only here: [{string.Join(", ", onlyHere)}], {onlyThere} only there; here: {string.Join(", ", list)} - the matching ones are copied");
		}
		catch
		{
		}
	}

	/// <summary>The shared units (ZXEntity, not private), by id.</summary>
	private static List<DXEntity> Shared()
	{
		List<DXEntity> list = new List<DXEntity>();
		foreach (DXEntity item in Engine.Entities(DXGame.Current))
		{
			if (item != null && !item.Disposed && !SimContext.IsPrivate(item.ID) && Hud.ZXEntityType.IsInstanceOfType(item))
			{
				list.Add(item);
			}
		}
		list.Sort((DXEntity a, DXEntity b) => a.ID.CompareTo(b.ID));
		return list;
	}

	/// <summary>The fields that aren't plain data, each as DeepState bytes (skipped: delegates, and values DeepState can't write).</summary>
	private static void WriteDeep(BinaryWriter w, List<(object owner, FieldInfo f, string name)> fl)
	{
		List<(int, byte[])> list = new List<(int, byte[])>();
		for (int i = 0; i < fl.Count; i++)
		{
			var (obj, fieldInfo, text) = fl[i];
			if (Skip(text) || Supported(fieldInfo.FieldType) || typeof(Delegate).IsAssignableFrom(fieldInfo.FieldType))
			{
				continue;
			}
			byte[] array;
			try
			{
				array = DeepState.Bytes(fieldInfo.GetValue(obj));
			}
			catch
			{
				continue;
			}
			if (array.Length == 1 && array[0] == 9)
			{
				continue;
			}
			if (array.Length > 65536)
			{
				bool first; lock (_bigLogged) first = _bigLogged.Add(text);
				if (first)
				{
					Log.Warn($"Deep state: {text} is {array.Length / 1024} KB, not copied");
				}
			}
			else
			{
				list.Add((i, array));
			}
		}
		w.Write(list.Count);
		foreach (var (value, array2) in list)
		{
			w.Write(value);
			w.Write(array2.Length);
			w.Write(array2);
		}
	}

	private static List<(int, byte[])> ReadDeepBlobs(BinaryReader r)
	{
		int num = r.ReadInt32();
		List<(int, byte[])> list = new List<(int, byte[])>(num);
		for (int i = 0; i < num; i++)
		{
			int item = r.ReadInt32();
			int count = r.ReadInt32();
			list.Add((item, r.ReadBytes(count)));
		}
		return list;
	}

	/// <summary>The physics body's state, if the unit has a native body.</summary>
	private static void WriteBody(BinaryWriter w, DXEntity e)
	{
		DXPhysicBody body = e.Body;
		bool flag = body != null && body.Handle != IntPtr.Zero;
		w.Write(flag);
		if (flag)
		{
			P(body.PhysicPosition);
			P(body.PhysicVelocity);
			P(body.Velocity);
			P(body.PositionComputed);
			P(body.LastPositionComputed);
			P(_getForce(body.Handle));
		}
		void P(PointF p)
		{
			w.Write(p.X);
			w.Write(p.Y);
		}
	}

	private static PointF[] ReadBody(BinaryReader r)
	{
		if (!r.ReadBoolean())
		{
			return null;
		}
		PointF[] array = new PointF[6];
		for (int i = 0; i < 6; i++)
		{
			array[i] = new PointF(r.ReadSingle(), r.ReadSingle());
		}
		return array;
	}

	/// <summary>Sets a body's state; true if anything changed.</summary>
	private static bool ApplyBody(DXEntity e, PointF[] a)
	{
		DXPhysicBody body = e.Body;
		if (a == null || body == null || body.Handle == IntPtr.Zero)
		{
			return false;
		}
		bool result = false;
		if (body.PhysicPosition != a[0])
		{
			body.PhysicPosition = a[0];
			result = true;
		}
		if (body.PhysicVelocity != a[1])
		{
			body.PhysicVelocity = a[1];
			result = true;
		}
		if (body.Velocity != a[2])
		{
			body.Velocity = a[2];
			result = true;
		}
		if (body.PositionComputed != a[3])
		{
			body.PositionComputed = a[3];
			result = true;
		}
		if (body.LastPositionComputed != a[4])
		{
			body.LastPositionComputed = a[4];
			result = true;
		}
		if (_getForce(body.Handle) != a[5])
		{
			_setForce(body.Handle, a[5].X, a[5].Y);
			result = true;
		}
		return result;
	}

	public static byte[] Capture()
	{
		return Capture(null);
	}

	/// <summary>Captures the shared units' state (only those in <paramref name="only"/> if given). The game logic must be stopped.</summary>
	public static byte[] Capture(ICollection<ulong> only) => Capture(only, null);

	internal static byte[] Capture(ICollection<ulong> only, Func<bool> expired)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using (GZipStream output = new GZipStream(memoryStream, CompressionLevel.Fastest, leaveOpen: true))
		{
			using BinaryWriter binaryWriter = new BinaryWriter(output);
			List<DXEntity> list = Shared();
			if (only != null)
			{
				list = list.Where((DXEntity e) => only.Contains(e.ID)).ToList();
			}
			binaryWriter.Write(list.Count);
			// 0.11.2: each entity's fields and deep state are read in parallel (read-only; the game logic is stopped and
			// this thread waits), then written in order; the physics body is read here, on this thread. Same format.
			var parts = new (byte[] head, byte[] deep)[list.Count];
			Action<int> one = delegate(int k)
			{
				if (expired != null && expired()) throw new TimeoutException("memory snapshot capture timed out");
				DXEntity item = list[k];
				DeepState.Owner = item;
				List<(object, FieldInfo, string)> list2 = Fields(item);
				using MemoryStream ms = new MemoryStream();
				using BinaryWriter bw = new BinaryWriter(ms);
				bw.Write(item.ID);
				bw.Write(SegmentsMarker);
				List<(int key, int count)> seg = Segments(list2);
				bw.Write(seg.Count);
				foreach (var (key, count) in seg)
				{
					bw.Write(key);
					bw.Write(count);
				}
				using MemoryStream memoryStream2 = new MemoryStream();
				using BinaryWriter binaryWriter2 = new BinaryWriter(memoryStream2);
				int num = 0;
				for (int i = 0; i < list2.Count; i++)
				{
					(object, FieldInfo, string) tuple = list2[i];
					var (obj, fieldInfo, _) = tuple;
					if (!Skip(tuple.Item3) && Supported(fieldInfo.FieldType))
					{
						object value;
						try
						{
							value = fieldInfo.GetValue(obj);
						}
						catch
						{
							continue;
						}
						binaryWriter2.Write(i);
						// 0.20.0: each value with its length, so a field the other PC hasn't got can be skipped
						using (MemoryStream valueStream = new MemoryStream())
						{
							using (BinaryWriter valueWriter = new BinaryWriter(valueStream))
							{
								Write(valueWriter, fieldInfo.FieldType, value);
								valueWriter.Flush();
								binaryWriter2.Write((int)valueStream.Length);
								binaryWriter2.Write(valueStream.ToArray());
							}
						}
						num++;
					}
				}
				binaryWriter2.Flush();
				bw.Write(num);
				bw.Write((int)memoryStream2.Length);
				bw.Write(memoryStream2.ToArray());
				bw.Flush();
				using MemoryStream ms3 = new MemoryStream();
				using BinaryWriter bw3 = new BinaryWriter(ms3);
				WriteDeep(bw3, list2);
				bw3.Flush();
				parts[k] = (ms.ToArray(), ms3.ToArray());
			};
			if (Config.Current == null || Config.Current.ParallelCapture)
			{
				System.Threading.Tasks.Parallel.For(0, list.Count, new System.Threading.Tasks.ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount - 1) }, one);
			}
			else
			{
				for (int k = 0; k < list.Count; k++) one(k);
			}
			for (int k = 0; k < list.Count; k++)
			{
				if (expired != null && expired()) throw new TimeoutException("memory snapshot compression timed out");
				binaryWriter.Write(parts[k].head);
				WriteBody(binaryWriter, list[k]);
				binaryWriter.Write(parts[k].deep);
			}
		}
		byte[] array = memoryStream.ToArray();
		Log.Debug($"State capture: {array.Length / 1024} KB compressed");
		return array;
	}

	public static string Apply(byte[] data)
	{
		int missing;
		int extra;
		return Apply(data, out missing, out extra);
	}

	public static string Apply(byte[] data, out int missing, out int extra)
	{
		return Apply(data, complete: true, out missing, out extra);
	}

	/// <summary>
	/// Applies a capture to this PC's units; returns a summary of what was corrected. A field is only set if its value
	/// differs. Units this PC doesn't have are counted as <paramref name="missing"/>; with <paramref name="complete"/>,
	/// units only this PC has are counted as <paramref name="extra"/> (a capture of everything should match exactly).
	/// </summary>
	public static string Apply(byte[] data, bool complete, out int missing, out int extra)
	{
		int num = 0;
		int num2 = 0;
		int num3 = 0;
		missing = 0;
		extra = 0;
		HashSet<ulong> hashSet = new HashSet<ulong>();
		Dictionary<string, int> dictionary = new Dictionary<string, int>();
		using (GZipStream input = new GZipStream(new MemoryStream(data), CompressionMode.Decompress))
		{
			using BinaryReader binaryReader = new BinaryReader(input);
			int num4 = binaryReader.ReadInt32();
			DXGame current = DXGame.Current;
			for (int i = 0; i < num4; i++)
			{
				ulong num5 = binaryReader.ReadUInt64();
				int num6 = binaryReader.ReadInt32();
				List<(int key, int count)> theirSeg = null;
				if (num6 == SegmentsMarker)
				{
					int segCount = binaryReader.ReadInt32();
					theirSeg = new List<(int, int)>(segCount);
					for (int s2 = 0; s2 < segCount; s2++)
					{
						int k2 = binaryReader.ReadInt32();
						theirSeg.Add((k2, binaryReader.ReadInt32()));
					}
				}
				int num7 = binaryReader.ReadInt32();
				int count = binaryReader.ReadInt32();
				hashSet.Add(num5);
				byte[] buffer = binaryReader.ReadBytes(count);
				PointF[] a = ReadBody(binaryReader);
				List<(int, byte[])> list = ReadDeepBlobs(binaryReader);
				DXEntity entityByID = current.GetEntityByID(num5);
				DeepState.Owner = entityByID;
				if (entityByID == null || entityByID.Disposed)
				{
					missing++;
					continue;
				}
				if (ApplyBody(entityByID, a))
				{
					num3++;
					dictionary.TryGetValue("(physics body)", out var value);
					dictionary["(physics body)"] = value + 1;
				}
				List<(object, FieldInfo, string)> list2 = Fields(entityByID);
				int[] map = null;
				if (theirSeg == null)
				{
					// a capture of an older version: the whole layout must match
					if (LayoutHash(list2) != num6)
					{
						num2++;
						continue;
					}
				}
				else
				{
					map = MapSegments(theirSeg, Segments(list2));
					if (map != null)
					{
						num2++;
						LogLayout(entityByID, theirSeg, list2);
					}
				}
				num++;
				foreach (var (num8a, array) in list)
				{
					int num8 = ((map == null) ? num8a : ((num8a >= 0 && num8a < map.Length) ? map[num8a] : (-1)));
					if (num8 < 0 || num8 >= list2.Count)
					{
						continue;
					}
					var (obj, fieldInfo, text) = list2[num8];
					try
					{
						object value2 = fieldInfo.GetValue(obj);
						byte[] array2 = DeepState.Bytes(value2);
						if (array2.Length == array.Length && array2.SequenceEqual(array))
						{
							continue;
						}
						object obj2 = DeepState.Read(new BinaryReader(new MemoryStream(array)), fieldInfo.FieldType, value2);
						if (!DeepState.IsKeep(obj2))
						{
							if (obj2 != value2)
							{
								fieldInfo.SetValue(obj, obj2);
							}
							num3++;
							dictionary.TryGetValue(text, out var value3);
							dictionary[text] = value3 + 1;
						}
					}
					catch (Exception ex)
					{
						if (_deepErrors++ < 10)
						{
							Log.Warn("Deep state " + text + ": " + (ex.InnerException ?? ex).Message);
						}
					}
				}
				BinaryReader binaryReader2 = new BinaryReader(new MemoryStream(buffer));
				for (int j = 0; j < num7; j++)
				{
					int index0 = binaryReader2.ReadInt32();
					byte[] valueBytes = null;
					if (theirSeg != null)
					{
						valueBytes = binaryReader2.ReadBytes(binaryReader2.ReadInt32());
					}
					int index = ((map == null) ? index0 : ((index0 >= 0 && index0 < map.Length) ? map[index0] : (-1)));
					if (index < 0 || index >= list2.Count)
					{
						if (theirSeg == null)
						{
							break;
						}
						continue;
					}
					(object, FieldInfo, string) tuple3 = list2[index];
					object item = tuple3.Item1;
					FieldInfo item2 = tuple3.Item2;
					string item3 = tuple3.Item3;
					object obj3;
					try
					{
						obj3 = ((valueBytes != null) ? Read(new BinaryReader(new MemoryStream(valueBytes)), item2.FieldType) : Read(binaryReader2, item2.FieldType));
					}
					catch
					{
						if (valueBytes == null)
						{
							break;
						}
						continue;
					}
					object value4;
					try
					{
						value4 = item2.GetValue(item);
					}
					catch
					{
						continue;
					}
					if (object.Equals(value4, obj3))
					{
						continue;
					}
					try
					{
						// Size and Position go through their setters (they update the area, cell and world grid), the rest is set directly.
						if (item == entityByID && item3 == "_Size")
						{
							entityByID.Size = (SizeF)obj3;
						}
						else if (item == entityByID && item3 == "_Position")
						{
							entityByID.Position = (PointF)obj3;
						}
						else
						{
							item2.SetValue(item, obj3);
						}
						num3++;
						dictionary.TryGetValue(item3, out var value5);
						dictionary[item3] = value5 + 1;
					}
					catch
					{
					}
				}
			}
		}
		if (complete)
		{
			foreach (DXEntity item4 in Shared())
			{
				if (!hashSet.Contains(item4.ID))
				{
					extra++;
				}
			}
		}
		return $"{num3} values corrected on {num} entities ({missing} missing here, {extra} only here, {num2} with a different component layout); " + string.Join(", ", from x in dictionary.OrderByDescending((KeyValuePair<string, int> x) => x.Value).Take(15)
			select x.Key + " x" + x.Value);
	}
}
