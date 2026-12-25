using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Additional evidence is negotiated separately. Never change the ordinary
// checksum, recordings, or replays for clients that do not know this format.
internal sealed class UnitEvidence
{
	private const ulong Offset = 1469598103934665603UL;
	private const int Stripes = 30;
	internal const int RowSize = 20;
	internal const int Limit = 100000;
	private static ulong Mix(ulong h, ulong v) => unchecked((h ^ v) * 1099511628211UL);

	private static class Members
	{
		internal static readonly Type Life = G.T("ZX.Components.CLife");
		internal static readonly Type Commandable = G.T("ZX.Components.CCommandable");
		// A living entity contributes four ints. Avoid reflection and boxing on every sample.
		private static Func<object, int> LifeField(string name)
		{
			var field = G.F("ZX.Components.CLife::" + name);
			try
			{
				var obj = Expression.Parameter(typeof(object));
				var read = Expression.Field(Expression.Convert(obj, field.DeclaringType), field);
				return Expression.Lambda<Func<object, int>>(read, obj).Compile();
			}
			catch (Exception) { return obj => (int)field.GetValue(obj); }
		}

		internal static readonly Func<object, int>[] Damage = {
			LifeField("int_0"), LifeField("int_1"), LifeField("int_2"), LifeField("int_3")
		};
		internal static readonly FieldInfo Order = G.F("ZX.Components.CCommandable::zxcommand_0");
		internal static readonly FieldInfo Target = G.F("ZX.Components.CCommandable::zxcommandTarget_0");
		internal static readonly PropertyInfo Orders = G.P("ZX.Components.CCommandable", "OrdersQueued");
	}

	// Reuse one writer within this scan only. Hash exactly the bytes DeepState.Bytes
	// would have returned, never spare capacity or stale bytes from a longer value.
	private static ulong AddObject(ulong h, object value, BinaryWriter writer)
	{
		if (value == null) return Mix(h, 0);
		var stream = (MemoryStream)writer.BaseStream;
		stream.SetLength(0);
		DeepState.Write(writer, value);
		writer.Flush();
		int length = (int)stream.Length;
		var bytes = stream.GetBuffer();
		h = Mix(h, (ulong)length);
		for (int i = 0; i < length; i++) h = Mix(h, bytes[i]);
		return h;
	}

	private static ulong Signature(Checksum.Row row, BinaryWriter writer)
	{
		var entity = DXGame.Current.GetEntityByID(row.Id);
		if (entity == null || entity.Disposed || entity.ID != row.Id)
			throw new InvalidDataException("unit disappeared during comparison");
		ulong h = Mix(Mix(Offset, row.X), row.Y);
		var components = entity.Components;
		if (components == null) return h;
		foreach (var component in components)
		{
			if (component == null) continue;
			if (Members.Life.IsInstanceOfType(component))
			{
				h = Mix(h, 1);
				foreach (var f in Members.Damage) h = Mix(h, unchecked((uint)f(component)));
			}
			else if (Members.Commandable.IsInstanceOfType(component))
			{
				h = Mix(h, 2);
				h = AddObject(h, Members.Order.GetValue(component), writer);
				h = AddObject(h, Members.Target.GetValue(component), writer);
				if (Members.Orders.GetValue(component) is IList orders)
				{
					lock (orders)
					{
						h = Mix(h, (ulong)orders.Count);
						if (orders.Count != 0) h = AddObject(h, orders, writer);
					}
				}
				else h = Mix(h, 0);
			}
		}
		return h;
	}

	private static ulong AddRow(ulong h, Checksum.Row row, ulong signature) =>
		Mix(Mix(Mix(h, row.Id), unchecked((uint)row.Type)), signature);

	// Rotate over the checksum's already ordered rows. No all-unit reflection scan on live ticks.
	internal static ulong Sample(Checksum.Snapshot snapshot, long tick)
	{
		using var writer = new BinaryWriter(new MemoryStream());
		ulong h = Offset;
		for (int i = (int)(tick % Stripes); i < snapshot.Count; i += Stripes)
		{
			var row = snapshot.Buf[i];
			h = AddRow(h, row, Signature(row, writer));
		}
		return h;
	}

	// At a hold every peer checks all rows. Only a peer whose digest differs uploads
	// the compact ID/type/signature vector. A row's identity must match before any write.
	private readonly (ulong id, int type, ulong signature)[] _rows;
	internal readonly ulong Units, Grid;
	internal UnitEvidence(Checksum.Snapshot snapshot)
	{
		if (snapshot.Count > Limit) throw new InvalidDataException("too many units for short repair");
		_rows = new (ulong, int, ulong)[snapshot.Count];
		using var writer = new BinaryWriter(new MemoryStream());
		ulong h = Offset;
		for (int i = 0; i < snapshot.Count; i++)
		{
			var row = snapshot.Buf[i];
			if (i > 0 && row.Id <= _rows[i - 1].id) throw new InvalidDataException("unit IDs not ordered");
			ulong signature = Signature(row, writer);
			_rows[i] = (row.Id, row.Type, signature);
			h = AddRow(h, row, signature);
		}
		Units = h;
		Grid = Mix(GridSync.Hash(), GridSync.ResourceHash());
		if (snapshot.Globals.Length > Checksum.HashedGlobals)
			Grid = Mix(Grid, unchecked((ulong)snapshot.Globals[snapshot.Globals.Length - 1]));
	}

	internal byte[] Rows()
	{
		using var stream = new MemoryStream(8 + _rows.Length * RowSize);
		using var w = new BinaryWriter(stream);
		w.Write(Grid);
		foreach (var row in _rows)
		{
			w.Write(row.id);
			w.Write(row.type);
			w.Write(row.signature);
		}
		return stream.ToArray();
	}

	internal List<ulong> Different(byte[] bytes, out bool sameGrid)
	{
		if (bytes.Length != 8 + _rows.Length * RowSize) throw new InvalidDataException("different unit count or incomplete rows");
		using var r = new BinaryReader(new MemoryStream(bytes));
		sameGrid = r.ReadUInt64() == Grid;
		var ids = new List<ulong>();
		foreach (var row in _rows)
		{
			if (r.ReadUInt64() != row.id || r.ReadInt32() != row.type)
				throw new InvalidDataException("different unit ID or type");
			if (r.ReadUInt64() != row.signature) ids.Add(row.id);
		}
		return ids;
	}
}

internal sealed class ProbeHistory
{
	// Bound the side channel independently of tick values supplied by the network.
	private readonly (long tick, ulong entities, ulong sample, bool present)[] _ring =
		new (long, ulong, ulong, bool)[64];

	internal void Store(long tick, ulong entities, ulong sample) =>
		_ring[tick & 63] = (tick, entities, sample, true);

	internal bool TryGet(long tick, out ulong entities, out ulong sample)
	{
		var row = _ring[tick & 63];
		entities = row.entities;
		sample = row.sample;
		return row.present && row.tick == tick;
	}
}
