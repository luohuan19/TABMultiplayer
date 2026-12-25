using System;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
	private const int QuickCapability = 0x31514254; // TBQ1 after TBC1 in Hello
	private const int MaxQuickBytes = 64 * 1024;
	private const double QuickTimeoutMs = 1000;

	private sealed class QuickAttempt
	{
		internal readonly long At, Difference;
		internal double Since;
		internal bool Sent, Applied;
		internal byte[] Numbers;
		internal string Failure;

		internal QuickAttempt(long at, long difference, double now)
		{
			At = at;
			Difference = difference;
			Since = now;
		}
	}

	private QuickAttempt _quick;
	private bool _hostOffersQuick;
	private double _ordersStoppedAt;

	// The payload precedes the ordinary confirmation for At on the same stream.
	// A suspended client cannot consume that tick before it receives the confirmation.
	private void OnQuickNumbers(BinaryReader r)
	{
		var q = _quick;
		long length = r.BaseStream.Length - r.BaseStream.Position;
		if (!IsClient || _replay == null || q == null || q.Applied || q.Numbers != null ||
			length < 20 || length > MaxQuickBytes || r.ReadUInt64() != _cSeed ||
			r.ReadInt32() != _stoppingRound || r.ReadInt64() != q.At) return;
		q.Numbers = r.ReadBytes((int)length - 20);
	}

	// Called before physics and commands, after phase one and deferred work. Never
	// wait for the client on the host, or change scenes from inside Driver.Step.
	internal bool QuickBoundary(long tick)
	{
		var q = _quick;
		if (q == null) return true;
		if (q.Failure != null) return HostMode;
		if (tick < q.At || q.Applied || q.Sent) return true;
		try
		{
			Engine.WaitForGameLogic.Invoke(DXGame.Current, null);
			if (tick != q.At || !Driver.CheckpointSafe(tick) || Ownership.On || Colonies.On || MixedBuilds)
				throw new InvalidDataException("unsafe frame boundary");
			if (HostMode)
			{
				var packet = QuickNumbers(_attempt.Round, tick);
				_recovering.P.Send(MsgType.QuickRepair, packet);
				q.Sent = true;
				Log.Info($"Quick repair sent {packet.Length} bytes for slot {_attempt.Slot} before tick {tick}");
			}
			else
			{
				if (q.Numbers == null || _replay == null || _replay.Confirmed < tick)
					throw new InvalidDataException("missing host evidence");
				int changed = CorrectNumbers(q.Numbers);
				q.Applied = true;
				q.Numbers = null;
				Log.Info($"Quick repair boundary verified at {tick}, corrected {changed} fields");
			}
			return true;
		}
		catch (Exception ex)
		{
			q.Failure = (ex.InnerException ?? ex).Message;
			if (HostMode)
			{
				Log.Info($"Quick repair unavailable at {tick}: {q.Failure}");
				SendRecovery(Recovery.UseSave, _attempt.Round, _attempt.Slot, q.At, target: _recovering);
			}
			return HostMode;
		}
	}

	private byte[] QuickNumbers(int round, long tick)
	{
		var snap = Checksum.Take(-1);
		int count = Checksum.HashedGlobals;
		if (count < 1 || count > snap.Globals.Length || count > Checksum.GlobalNames.Length)
			throw new InvalidDataException("missing colony schema");
		using var stream = new MemoryStream();
		using var w = new BinaryWriter(stream);
		w.Write(_cSeed);
		w.Write(round);
		w.Write(tick);
		w.Write(snap.Hash);
		w.Write(snap.EntityHash);
		w.Write(snap.Count);
		w.Write(count);
		for (int i = 0; i < count; i++)
		{
			w.Write(Checksum.GlobalNames[i]);
			w.Write(snap.Globals[i]);
		}
		if (stream.Length > MaxQuickBytes) throw new InvalidDataException("colony numbers too large");
		return stream.ToArray();
	}

	// Restrict writes to the local backing field of a public scalar that the
	// game's checksum already covers. A computed property may be fixed by
	// correcting its inputs. Never execute a setter, guess a field or change IDs.
	private static FieldInfo NumberField(Type level, string name)
	{
		var prop = level.GetProperty(name, BindingFlags.Public | BindingFlags.Instance);
		var getter = prop?.GetGetMethod(true);
		var il = getter?.GetMethodBody()?.GetILAsByteArray();
		// ldarg.0, ldfld <token>, ret
		if (il == null || il.Length != 7 || il[0] != 2 || il[1] != 0x7B || il[6] != 0x2A) return null;
		var field = getter.Module.ResolveField(BitConverter.ToInt32(il, 2));
		if (field.IsStatic || field.IsInitOnly || field.FieldType != prop.PropertyType ||
			!field.DeclaringType.IsAssignableFrom(level)) return null;
		return field;
	}

	private static object NumberValue(Type type, long value)
	{
		if (type == typeof(int)) return checked((int)value);
		if (type == typeof(long)) return value;
		if (type == typeof(bool) && (value == 0 || value == 1)) return value == 1;
		if (type == typeof(float)) return BitConverter.ToSingle(BitConverter.GetBytes(checked((int)value)), 0);
		if (type == typeof(double)) return BitConverter.Int64BitsToDouble(value);
		throw new InvalidDataException("unsupported colony number");
	}

	private static int CorrectNumbers(byte[] data)
	{
		using var r = new BinaryReader(new MemoryStream(data));
		ulong expected = r.ReadUInt64();
		ulong entities = r.ReadUInt64();
		int units = r.ReadInt32(), count = r.ReadInt32();
		var local = Checksum.Take(-1);
		if (entities != local.EntityHash || units != local.Count)
			throw new InvalidDataException("different units or positions");
		if (count != Checksum.HashedGlobals || count < 1 || count > local.Globals.Length ||
			count > Checksum.GlobalNames.Length) throw new InvalidDataException("different colony schema");
		var level = Hud.LevelState() ?? throw new InvalidDataException("no colony");
		var changes = new List<(FieldInfo field, object before, object after)>();
		for (int i = 0; i < count; i++)
		{
			string name = Checksum.GlobalNames[i];
			if (r.ReadString() != name) throw new InvalidDataException("different colony property");
			long value = r.ReadInt64();
			if (i == 0 && (value != SimContext.NextId || value != local.Globals[i]))
				throw new InvalidDataException("different next entity ID");
			if (value == local.Globals[i]) continue;
			var field = NumberField(level.GetType(), name);
			if (field != null)
				changes.Add((field, field.GetValue(level), NumberValue(field.FieldType, value)));
		}
		if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException("extra colony data");
		if (local.Hash == expected && changes.Count == 0) return 0;
		int applied = 0;
		try
		{
			foreach (var change in changes)
			{
				change.field.SetValue(level, change.after);
				applied++;
			}
			if (Checksum.Take(-1).Hash != expected) throw new InvalidDataException("boundary checksum still differs");
			return applied;
		}
		catch
		{
			// No live tick can observe a partially applied correction.
			while (applied > 0)
			{
				var change = changes[--applied];
				change.field.SetValue(level, change.before);
			}
			throw;
		}
	}
}
