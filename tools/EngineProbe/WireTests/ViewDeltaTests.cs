using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using TABMP.MP;
using Row = TABMP.Sim.Checksum.Row;
using Snapshot = TABMP.Sim.Checksum.Snapshot;

internal static class ViewDeltaTests
{
    static void Check(bool ok, string reason)
    {
        if (!ok) throw new Exception("View delta: " + reason);
    }

    static void Reject(Action action)
    {
        try { action(); }
        catch (InvalidDataException) { return; }
        throw new Exception("View delta: accepted invalid input");
    }

    static Row Unit(ulong id, int type = 1, uint x = 0, uint y = 0) =>
        new Row { Id = id, Type = type, X = x, Y = y, Extra = 0 };

    // Independent reference for Checksum.Take's entity prefix, before globals.
    static Snapshot Frame(long tick, params Row[] rows)
    {
        ulong hash = 1469598103934665603UL;
        void Mix(ulong n) => hash = unchecked((hash ^ n) * 1099511628211UL);
        foreach (Row row in rows)
        {
            Mix(row.Id);
            Mix(unchecked((uint)row.Type));
            Mix(row.X);
            Mix(row.Y);
        }
        // The pool can contain unordered stale rows after Count.
        return new Snapshot { Tick = tick, EntityHash = hash, Count = rows.Length,
            Buf = rows.Append(Unit(3)).Append(Unit(0)).ToArray() };
    }

    static void Match(ViewDelta.Reader reader, Snapshot frame)
    {
        Check(reader.Tick == frame.Tick && reader.Count == frame.Count &&
              reader.EntityHash == frame.EntityHash, "metadata changed at " + frame.Tick);
        for (int i = 0; i < frame.Count; ++i)
        {
            var expected = frame.Buf[i];
            var got = reader.Rows[i];
            Check(got.Id == expected.Id && got.Type == expected.Type &&
                  got.X == expected.X && got.Y == expected.Y, $"tick {frame.Tick} row {i}");
        }
    }

    static void Transitions()
    {
        var a = Frame(0, Unit(0, -1, 0x80000000, 1), Unit(1), Unit(5), Unit(ulong.MaxValue));
        var b = Frame(1, Unit(0, -1, 0, 1), Unit(3), Unit(5, int.MinValue),
                      Unit(ulong.MaxValue, 1, 0x7f7fffff, 0xff7fffff));
        var c = Frame(2, b.Buf[..b.Count]);
        var d = Frame(3);
        var reader = new ViewDelta.Reader();
        Check(reader.Tick == -1, "new reader already initialized");
        Check(ViewDelta.Hash(a.Buf, a.Count) == a.EntityHash, "hash includes pool tail or changed bit order");
        var key = ViewDelta.Encode(null, a);
        var delta = ViewDelta.Encode(a, b);
        Reject(() => reader.Apply(delta));
        Check(reader.Tick == -1, "failed delta initialized reader");
        reader.Apply(key);
        Match(reader, a);

        void Invalid(byte[] packet)
        {
            Reject(() => reader.Apply(packet));
            Match(reader, a);
        }
        Invalid(key);
        Invalid(ViewDelta.Encode(b, c)); // missing tick
        Invalid(ViewDelta.Encode(Frame(0, Unit(4)), b)); // right tick, wrong baseline
        for (int n = 0; n < delta.Length; ++n) Invalid(delta[..n]);
        Invalid(delta.Append((byte)0).ToArray());
        var bad = (byte[])delta.Clone();
        bad[^1] ^= 1;
        Invalid(bad);
        reader.Apply(delta);
        Reject(() => reader.Apply(delta));
        Reject(() => reader.Apply(key));
        Match(reader, b);
        reader.Apply(ViewDelta.Encode(b, c)); // unchanged
        Match(reader, c);
        reader.Apply(ViewDelta.Encode(c, d)); // all removed
        Match(reader, d);

        var empty = Frame(90);
        reader.Apply(ViewDelta.Encode(null, empty)); // recover across a gap
        Match(reader, empty);
        var restored = Frame(91, Unit(0));
        reader.Apply(ViewDelta.Encode(empty, restored));
        Match(reader, restored);
        Reject(() => ViewDelta.Encode(a, c));
        Reject(() => ViewDelta.Encode(null, Frame(-1)));
        Reject(() => ViewDelta.Encode(null, Frame(0, Unit(5), Unit(4))));
        Reject(() => ViewDelta.Encode(null, Frame(0, Unit(5), Unit(5))));
        Reject(() => ViewDelta.Encode(null, Frame(0, Unit(1, 1, 0x7fc00000))));
        Reject(() => ViewDelta.Encode(null, Frame(0, Unit(1, 1, 0, 0xff800000))));
        foreach (int count in new[] { -1, a.Buf.Length + 1, int.MaxValue })
        {
            var invalid = Frame(0);
            invalid.Count = count;
            Reject(() => ViewDelta.Encode(null, invalid));
        }
    }

    static void PackedMotion()
    {
        int[] edges = { 0, -128, 127, -129, 128, -32768, 32767, -32769, 32768,
                       -8388608, 8388607, -8388609, 8388608, int.MinValue, int.MaxValue };
        const uint origin = 0x42800000;
        uint Add(int n) => unchecked(origin + (uint)n);
        foreach (int dx in edges)
        foreach (int dy in edges)
        {
            var a = Frame(0, Unit(0, 1, origin, origin));
            var b = Frame(1, Unit(0, 1, Add(dx), Add(dy)));
            var reader = new ViewDelta.Reader();
            reader.Apply(ViewDelta.Encode(null, a));
            var delta = ViewDelta.Encode(a, b);
            if (dx == 127 && dy == -128) Check(delta.Length == 43, "small movement expanded");
            reader.Apply(delta);
            Match(reader, b);
        }
        foreach (int count in new[] { 1, 224, 225 })
        {
            var rows = Enumerable.Range(0, count).Select(i => Unit((ulong)i)).ToArray();
            var a = Frame(0, rows);
            var b = Frame(1, rows);
            var reader = new ViewDelta.Reader();
            reader.Apply(ViewDelta.Encode(null, a));
            var delta = ViewDelta.Encode(a, b);
            Check(delta.Length == (count <= 224 ? 41 : 45), "copy run size");
            var invalid = (byte[])delta.Clone();
            invalid[40] = 31;
            Reject(() => reader.Apply(invalid));
            Match(reader, a);
            reader.Apply(delta);
            Match(reader, b);
        }
    }

    static void Poses()
    {
        static Row At(ulong id, int type, float x, float y) =>
            Unit(id, type, BitConverter.SingleToUInt32Bits(x), BitConverter.SingleToUInt32Bits(y));
        var reader = new ViewDelta.Reader();
        var poses = new ViewPoses();
        void Expect(double fraction, params Row[] rows)
        {
            var points = poses.Sample(fraction);
            Check(points.Length == rows.Length, "stale display rows");
            for (int i = 0; i < rows.Length; ++i)
                Check(points[i].Id == rows[i].Id && points[i].Type == rows[i].Type &&
                      BitConverter.SingleToUInt32Bits(points[i].X) == rows[i].X &&
                      BitConverter.SingleToUInt32Bits(points[i].Y) == rows[i].Y,
                      $"wrong display position at {fraction}, row {i}");
        }

        var start = At(2, 5, -4, 12);
        var end = At(2, 5, 12, -4);
        var stable = At(9, -1, 31, 32);
        var created = At(1, 5, 20, 10);
        var changed = At(7, 2, 22, 64);
        var a = Frame(0, start, At(4, 5, 44, 52), At(7, 1, 66, 12), stable);
        var b = Frame(1, created, end, changed, stable);
        reader.Apply(ViewDelta.Encode(null, a));
        poses.Accept(reader);
        Expect(0.5, a.Buf[..a.Count]);
        Match(reader, a);
        reader.Apply(ViewDelta.Encode(a, b));
        poses.Accept(reader);
        // The moving ID changes index. Replacement and insertion snap immediately.
        Expect(-1, created, start, changed, stable);
        Expect(0.25, created, At(2, 5, 0, 8), changed, stable);
        Expect(1, created, end, changed, stable);
        Expect(2, created, end, changed, stable);
        foreach (var invalid in new[] { double.NaN, double.NegativeInfinity, double.PositiveInfinity })
        {
            try { poses.Sample(invalid); }
            catch (ArgumentOutOfRangeException) { continue; }
            throw new Exception("View poses accepted a nonfinite fraction");
        }
        Match(reader, b);

        // Recycle both decoder arrays without publishing new poses.
        reader.Apply(ViewDelta.Encode(null, Frame(2, At(2, 5, 48, 48))));
        var recovered = At(2, 5, 200, -40);
        var key = Frame(90, recovered);
        reader.Apply(ViewDelta.Encode(null, key));
        Expect(0, created, start, changed, stable);
        Expect(0.5, created, At(2, 5, 4, 4), changed, stable);
        poses.Accept(reader);
        Expect(0, recovered);
        Match(reader, key);
        reader.Apply(ViewDelta.Encode(key, Frame(91)));
        poses.Accept(reader);
        Expect(0.5);
    }

    static void Sequence()
    {
        var random = new Random(451);
        var live = new SortedDictionary<ulong, Row>();
        var reader = new ViewDelta.Reader();
        Snapshot previous = null;
        for (int tick = 0; tick < 480; ++tick)
        {
            for (int i = 0; i < 12; ++i)
            {
                ulong id = (ulong)random.Next(512);
                if (random.Next(4) == 0) live.Remove(id);
                else live[id] = Unit(id, random.Next(-3, 5),
                    BitConverter.SingleToUInt32Bits(random.NextSingle() * 362),
                    BitConverter.SingleToUInt32Bits(random.NextSingle() * 362));
            }
            var next = Frame(tick, live.Values.ToArray());
            var packet = ViewDelta.Encode(tick % 120 == 0 ? null : previous, next);
            reader.Apply(packet);
            Match(reader, next);
            previous = next;
        }
    }

    static void SparseMovement()
    {
        var rows = Enumerable.Range(0, 8192).Select(i => Unit((ulong)i)).ToArray();
        var start = Frame(0, rows);
        for (int i = 0; i < rows.Length; i += 512) rows[i].Y = 0x3f800000;
        var end = Frame(1, rows);
        var key = ViewDelta.Encode(null, start);
        var delta = ViewDelta.Encode(start, end);
        Check(delta.Length < key.Length, "sparse delta retransmitted the whole view");
        // Simulate a later tick recycling each snapshot buffer before delivery.
        Array.Clear(start.Buf);
        Array.Clear(end.Buf);
        var reader = new ViewDelta.Reader();
        reader.Apply(key);
        reader.Apply(delta);
        Match(reader, Frame(1, rows));
    }

    // The transport here knows the packet size. Exercise independent decoders
    // on real sockets without changing the authority's order or ACK protocol.
    static void Loopback()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var seats = new List<(TcpClient Host, TcpClient Guest, ViewDelta.Reader Reader)>();
        try
        {
            for (int i = 0; i < 5; i++)
            {
                var guest = new TcpClient();
                guest.Connect((IPEndPoint)listener.LocalEndpoint);
                var host = listener.AcceptTcpClient();
                seats.Add((host, guest, new ViewDelta.Reader()));
                AuthorityWire.Configure(guest);
                AuthorityWire.Configure(host);
            }
            Snapshot previous = null;
            for (int tick = 0; tick < 6; tick++)
            {
                var next = Frame(tick, Unit(1, 3, (uint)tick));
                byte[] packet = ViewDelta.Encode(tick == 4 ? null : previous, next);
                foreach (var seat in seats) seat.Host.GetStream().Write(packet);
                for (int i = 0; i < seats.Count; ++i)
                {
                    var seat = seats[i];
                    var data = new byte[packet.Length];
                    seat.Guest.GetStream().ReadExactly(data);
                    if (i == 0 && tick == 2) continue; // one dropped view update
                    if (i == 0 && tick == 3)
                    {
                        Reject(() => seat.Reader.Apply(data));
                        Check(seat.Reader.Tick == 1, "missed update contaminated a seat");
                        continue;
                    }
                    seat.Reader.Apply(data);
                    Match(seat.Reader, next);
                }
                previous = next;
            }
        }
        finally
        {
            foreach (var seat in seats) { seat.Host.Dispose(); seat.Guest.Dispose(); }
        }
    }

    internal static void Run()
    {
        Transitions();
        PackedMotion();
        Poses();
        Sequence();
        SparseMovement();
        Loopback();
    }
}
