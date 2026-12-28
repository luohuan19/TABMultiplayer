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
            if (got.Id != expected.Id || got.Type != expected.Type ||
                got.X != expected.X || got.Y != expected.Y || got.Extra != 0)
                throw new Exception($"View delta: tick {frame.Tick} row {i}");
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
        using (var packet = new MemoryStream())
        using (var writer = new BinaryWriter(packet))
        {
            writer.Write((byte)123);
            ViewDelta.WriteFramed(writer, null, a);
            ViewDelta.WriteFramed(writer, a, b);
            writer.Write(456);
            byte[] raw = packet.ToArray();
            int offset = 5 + key.Length + 4;
            Check(raw.Length == offset + delta.Length + 4 && raw[0] == 123 &&
                  BitConverter.ToInt32(raw, raw.Length - 4) == 456, "damaged outer message");
            Check(BitConverter.ToInt32(raw, 1) == key.Length && raw.AsSpan(5, key.Length).SequenceEqual(key) &&
                  BitConverter.ToInt32(raw, offset - 4) == delta.Length &&
                  raw.AsSpan(offset, delta.Length).SequenceEqual(delta), "in-place row bytes changed");
            var nested = new ViewDelta.Reader();
            Reject(() => nested.Apply(raw, -1, key.Length));
            Reject(() => nested.Apply(raw, int.MaxValue, key.Length));
            Reject(() => nested.Apply(raw, 5, int.MaxValue));
            nested.Apply(raw, 5, key.Length);
            Reject(() => nested.Apply(raw, offset, delta.Length - 1));
            Reject(() => nested.Apply(raw, offset, delta.Length + 1));
            Match(nested, a);
            nested.Apply(raw, offset, delta.Length);
            Array.Clear(raw);
            Match(nested, b);
        }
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

    const uint PredictedMagic = 0x33564d54u;
    const uint PhaseMagic = 0x34564d54u;
    const uint ActiveMagic = 0x35564d54u;

    static byte[] Motion(Snapshot previous, Snapshot current, ViewDelta.MotionHistory history = null)
    {
        using var bytes = new MemoryStream();
        using var w = new BinaryWriter(bytes);
        w.Write((byte)0xc3); // unaligned length and payload
        if (history == null) ViewDelta.WriteMotionFramed(w, previous, current);
        else history.WriteFramed(w, previous, current);
        w.Write(0x12345678);
        var data = bytes.ToArray();
        int length = BitConverter.ToInt32(data, 1);
        Check(data.Length == 5 + length + 4 && data[0] == 0xc3 &&
              BitConverter.ToInt32(data, data.Length - 4) == 0x12345678, "motion framing");
        uint magic = BitConverter.ToUInt32(data, 5);
        Check(length >= 40 && (length & 3) == 0 &&
              (previous == null ? magic == 0x31564d54u :
               magic == 0x32564d54u || (history != null &&
               (magic == PredictedMagic || magic == PhaseMagic || magic == ActiveMagic))),
              "motion header");
        var packet = data[5..^4];
        if (previous == null) Check(packet.SequenceEqual(ViewDelta.Encode(null, current)), "changed TMV1 keyframe");
        return packet;
    }

    // Independent wire oracle. Place one bit at a time, without the codec's
    // word accumulator, to catch matching encoder/decoder mistakes.
    static byte[] MotionBits(Snapshot previous, Snapshot current, params (uint Value, int Width)[] fields)
    {
        using var bytes = new MemoryStream();
        using var w = new BinaryWriter(bytes);
        w.Write(0x32564d54u);
        w.Write(current.Tick);
        w.Write(previous.Tick);
        w.Write(previous.EntityHash);
        w.Write(current.EntityHash);
        w.Write(current.Count);
        var words = new byte[((fields.Sum(pair => pair.Width) + 31) / 32) * 4];
        int bit = 0;
        foreach (var (value, width) in fields)
            for (int i = 0; i < width; ++i, ++bit)
                if (((value >> i) & 1) != 0) words[bit / 8] |= (byte)(1 << (bit % 8));
        w.Write(words);
        return bytes.ToArray();
    }

    static void MotionWidths()
    {
        static uint Zig(int n) => n < 0 ? (uint)(-2L * n - 1) : (uint)n * 2;
        var edges = new HashSet<int> { int.MinValue, int.MaxValue, 0 };
        for (int bit = 0; bit <= 16; bit++)
        {
            int n = 1 << bit;
            edges.UnionWith(new[] { -n - 1, -n, n - 1, n });
        }
        const uint origin = 0x42800000;
        var a = Frame(382, Unit(0, -1, origin, origin));
        var key = Motion(null, a);
        foreach (int dx in edges)
        foreach (int dy in edges)
        {
            var b = Frame(383, Unit(0, -1, unchecked(origin + (uint)dx), unchecked(origin + (uint)dy)));
            uint x = Zig(dx), y = Zig(dy);
            int n = 0;
            for (uint value = x | y; value != 0; value >>= 1) n++;
            int width = n <= 13 ? n : n <= 16 ? 16 : 32;
            uint code = n <= 13 ? (uint)n : n <= 16 ? 14u : 15u;
            var expected = n == 0 ? MotionBits(a, b, (0, 1)) :
                MotionBits(a, b, (1, 1), (code, 4), (x, width), (y, width));
            var packet = Motion(a, b);
            Check(packet.SequenceEqual(expected), "incorrect motion width or bit order");
            var reader = new ViewDelta.Reader();
            reader.ApplyMotion(key, 0, key.Length);
            reader.ApplyMotion(packet, 0, packet.Length);
            Match(reader, b);
        }
    }

    static void MotionRecovery()
    {
        var a = Frame(0, Unit(0, -1, 0x80000000, 1), Unit(3), Unit(7), Unit(ulong.MaxValue));
        var b = Frame(1, Unit(0, -1, 0, 0x80000001), Unit(2), Unit(7, int.MinValue),
                      Unit(ulong.MaxValue, 1, 0x7f7fffff, 0xff7fffff));
        var c = Frame(2, b.Buf[..b.Count]);
        var reader = new ViewDelta.Reader();
        var key = Motion(null, a);
        var delta = Motion(a, b);
        void Apply(byte[] packet) => reader.ApplyMotion(packet, 0, packet.Length);
        void Bad(Snapshot baseline, Action action)
        {
            var rows = reader.Rows;
            bool wasKey = reader.IsKeyframe, wasStable = reader.SameRoster;
            Reject(action);
            Check(ReferenceEquals(reader.Rows, rows) && reader.IsKeyframe == wasKey &&
                  reader.SameRoster == wasStable, "failed motion republished rows");
            Match(reader, baseline);
        }
        Reject(() => Apply(delta));
        Check(reader.Tick == -1, "unbased motion initialized reader");
        Apply(key);
        Check(reader.IsKeyframe && !reader.SameRoster, "key not reported");
        Bad(a, () => Apply(key));
        Bad(a, () => Apply(ViewDelta.Encode(a, b)));
        Bad(a, () => reader.Apply(delta));
        Bad(a, () => Apply(Motion(b, c)));
        Bad(a, () => Apply(Motion(Frame(0, Unit(2)), b)));
        Bad(a, () => reader.ApplyMotion(null, 0, 0));
        Bad(a, () => reader.ApplyMotion(delta, -1, delta.Length));
        Bad(a, () => reader.ApplyMotion(delta, int.MaxValue, delta.Length));
        Bad(a, () => reader.ApplyMotion(delta, 0, int.MaxValue));
        Bad(a, () => reader.ApplyMotion(delta, 0, -1));
        foreach (int offset in new[] { 0, 4, 12, 20, 28, 36, 39, 40 })
        {
            var damaged = (byte[])delta.Clone();
            damaged[offset] ^= 0x80;
            Bad(a, () => Apply(damaged));
        }
        foreach (int count in new[] { -1, ViewDelta.MaxRows + 1, int.MaxValue })
        {
            var damaged = (byte[])delta.Clone();
            BitConverter.GetBytes(count).CopyTo(damaged, 36);
            Bad(a, () => Apply(damaged));
        }
        var fakeKey = Motion(null, b);
        fakeKey[3] = (byte)'2';
        Bad(a, () => Apply(fakeKey));
        var nested = new byte[3 + delta.Length + 4];
        delta.CopyTo(nested, 3);
        for (int n = 0; n < delta.Length; ++n)
            Bad(a, () => reader.ApplyMotion(nested, 3, n));
        Bad(a, () => reader.ApplyMotion(nested, 3, delta.Length + 4));
        nested[^4] = 0xff;
        reader.ApplyMotion(nested, 3, delta.Length);
        Array.Clear(nested);
        Match(reader, b);
        Check(!reader.IsKeyframe && !reader.SameRoster, "equal counts concealed a different roster");
        Bad(b, () => Apply(delta));
        var copy = Motion(b, c);
        // Four stationary rows consume precisely four bits. Even a single
        // nonzero bit elsewhere in the final word must be rejected.
        for (int bit = 4; bit < 32; bit++)
        {
            var padded = (byte[])copy.Clone();
            padded[40 + bit / 8] |= (byte)(1 << (bit % 8));
            Bad(b, () => Apply(padded));
        }
        Bad(b, () => Apply(MotionBits(b, c, (97, 7)))); // reserved escape
        Bad(b, () => Apply(MotionBits(b, c, (1, 7), (25, 18)))); // copy past source and target
        Bad(b, () => Apply(MotionBits(b, c, (3, 5), (0, 2), (0, 3)))); // noncanonical zero movement
        Bad(b, () => Apply(MotionBits(b, Frame(2), (0, 1)))); // no destination left
        Bad(b, () => Apply(MotionBits(b, Frame(2), (65, 7)))); // insertion without space
        Apply(copy);
        Match(reader, c);
        Check(reader.SameRoster, "stationary rows lost their roster");
        Bad(c, () => Apply(delta));
        var late = Frame(89999, Unit(ulong.MaxValue, 4, 0x007fffff, 0x80000000));
        var next = Frame(90000, Unit(ulong.MaxValue, 4, 0x00800000, 0));
        Apply(Motion(null, late)); // a returning process need not have any intervening deltas
        Match(reader, late);
        Check(reader.IsKeyframe && !reader.SameRoster, "return key not reported");
        var first = Motion(late, next);
        Bad(late, () => Apply(delta));
        Apply(first);
        Match(reader, next);
        Check(reader.SameRoster, "position-only edit rebuilt the roster");
        reader = new ViewDelta.Reader();
        Apply(Motion(null, late));
        Apply(first);
        Match(reader, next);

        // Supply the matching hash even for an illegal row. A hash
        // mismatch must not be the only reason a bad insertion fails.
        var empty = Frame(90001);
        Apply(Motion(next, empty));
        const ulong id = 0x1122334455667788UL;
        Snapshot Inserted(uint x) => Frame(90002, Unit(id, int.MinValue, x, 1));
        byte[] Insertion(uint x) => MotionBits(empty, Inserted(x), (65, 7), (0x55667788, 32),
            (0x11223344, 32), (0x80000000, 32), (x, 32), (1, 32));
        foreach (uint bits in new[] { 0x7f800000u, 0xff800000u, 0x7fc00001u })
            Bad(empty, () => Apply(Insertion(bits)));
        var row = Inserted(0xff7fffff);
        var insert = Insertion(0xff7fffff);
        Check(insert.SequenceEqual(Motion(empty, row)), "unaligned insert field order");
        var remove = (byte[])insert.Clone();
        remove[40] = 33; // no source left
        Bad(empty, () => Apply(remove));
        Apply(insert);
        Match(reader, row);
        Reject(() => Motion(a, c));
        Reject(() => Motion(a, Frame(1, Unit(1, 1, 0x7f800000))));
        Reject(() => Motion(a, Frame(1, Unit(1), Unit(1))));
        Reject(() => Motion(a, Frame(1, Unit(3), Unit(2))));
    }

    static void MotionRuns()
    {
        foreach (int count in new[] { 0, 1, 24, 25, 26, 31, 32, 33, 4097, ViewDelta.MaxRows })
        {
            var rows = Enumerable.Range(0, count).Select(i => Unit((ulong)i)).ToArray();
            var a = Frame(0, rows);
            var b = new Snapshot { Buf = a.Buf, Count = count, Tick = 1, EntityHash = a.EntityHash };
            var key = Motion(null, a);
            var reader = new ViewDelta.Reader();
            reader.ApplyMotion(key, 0, key.Length);
            var packet = Motion(a, b);
            var expected = count <= 25 ? MotionBits(a, b, (0, count)) : MotionBits(a, b, (1, 7), ((uint)count - 1, 18));
            Check(packet.SequenceEqual(expected), "stationary run encoding");
            if (count == 25)
            {
                var wrong = MotionBits(a, b, (1, 7), (24, 18));
                Reject(() => reader.ApplyMotion(wrong, 0, wrong.Length));
                Match(reader, a);
            }
            reader.ApplyMotion(packet, 0, packet.Length);
            Match(reader, b);
        }
    }

    static void MotionTraffic()
    {
        var live = new ViewDelta.Reader();
        var legacy = new ViewDelta.Reader();
        var history = new ViewDelta.MotionHistory();
        var adaptive = new ViewDelta.Reader();
        Snapshot previous = null;
        void Publish(Snapshot next, bool dense = false)
        {
            var original = ViewDelta.Encode(previous, next);
            var packet = Motion(previous, next);
            var selected = Motion(previous, next, history);
            Check(selected.Length <= packet.Length, "motion history increased the packet size");
            legacy.Apply(original);
            live.ApplyMotion(packet, 0, packet.Length);
            adaptive.ApplyMotion(selected, 0, selected.Length);
            Match(legacy, next);
            Match(live, next);
            Match(adaptive, next);
            if (dense) Check(packet.Length * 4 < original.Length * 3, "dense motion saved less than 25%");
            previous = next;
        }
        var rows = Enumerable.Range(0, 8192).Select(i =>
            Unit((ulong)i, i % 7, BitConverter.SingleToUInt32Bits(128 + i % 128),
                 BitConverter.SingleToUInt32Bits(64 + i % 120))).ToArray();
        Publish(Frame(0, rows));
        for (int i = 0; i < rows.Length; i++)
        {
            rows[i].X += (uint)(130 + i % 994);
            rows[i].Y -= (uint)(140 + i % 511);
        }
        Publish(Frame(1, rows), true);
        for (int i = 0; i < rows.Length; i++) rows[i].Type = ~rows[i].Type;
        Publish(Frame(2, rows)); // same IDs, every type replaced
        for (int i = 0; i < rows.Length; i++) rows[i].Id += 1UL << 48;
        Publish(Frame(3, rows)); // all old IDs disappear before the first new ID
        Publish(Frame(4));
        Publish(Frame(5));

        var random = new Random(12071);
        uint Finite()
        {
            uint bits;
            do bits = (uint)random.NextInt64(1L << 32);
            while ((bits & 0x7f800000) == 0x7f800000);
            return bits;
        }
        // Arbitrary finite bit patterns, including large modular differences
        // and alternating stationary runs at every possible word alignment.
        rows = Enumerable.Range(0, 1024).Select(i => Unit((ulong)i * 7, int.MinValue + i)).ToArray();
        for (int tick = 6; tick < 64; tick++)
        {
            for (int i = 0; i < rows.Length; ++i)
            {
                if (random.Next(5) == 0) rows[i].X = Finite();
                if (random.Next(5) == 0) rows[i].Y = Finite();
            }
            Publish(Frame(tick, rows));
        }
        for (int tick = 64; tick < 192; ++tick) Publish(Frame(tick, rows));
        rows[^1].X ^= 1;
        Publish(Frame(192, rows));
    }

    // Five different displacements repeat. Insertions shift the indices of
    // the moving rows and type changes reuse IDs while the predictor is live.
    static Snapshot Periodic(int step)
    {
        uint[] phase = { 0, 2200, 1300, 5300, 2700 };
        uint[] edge = { 0x80000000, 0, 1, 0x7f7fffff, 0xff7fffff, 0x007fffff, 0x00800000 };
        var rows = new List<Row>();
        if (step >= 7 && step < 10) rows.Add(Unit(0, int.MinValue, 0x80000001));
        for (int i = 1; i <= 1024; ++i)
        {
            if (i == 127 && step >= 8 && step < 12) continue;
            uint d = phase[(i + step) % 5] * (uint)(1 + i % 7);
            int type = i == 512 && step >= 9 && step < 14 ? -1 : i % 3;
            rows.Add(Unit((ulong)i, type, 0x42800000u + d, 0x42000000u - d));
        }
        rows.Add(Unit(ulong.MaxValue, 3, edge[step % edge.Length], edge[(step + 1) % edge.Length]));
        return Frame(826 + step, rows.ToArray());
    }

    static void MotionHistoryGuard()
    {
        // With zero displacements the same payload and hash are correct
        // under both magics. Only the history check can reject a premature
        // TMV3 or TMV4. TMV5 uses just the count sentinel for an idle roster.
        // A later key must invalidate even a fully primed reader.
        var reader = new ViewDelta.Reader();
        foreach (int start in new[] { 42, 99 })
        {
            var previous = Frame(start, Unit(1));
            var key = Motion(null, previous);
            reader.ApplyMotion(key, 0, key.Length);
            for (int known = 0; known <= 5; known++)
            {
                var next = Frame(previous.Tick + 1, Unit(1));
                var packet = Motion(previous, next);
                packet[3] = (byte)'4';
                if (known < 5)
                {
                    Reject(() => reader.ApplyMotion(packet, 0, packet.Length));
                    Match(reader, previous);
                    packet[3] = (byte)'3';
                    Reject(() => reader.ApplyMotion(packet, 0, packet.Length));
                    Match(reader, previous);
                    var active = MotionBits(previous, next, (1, 19));
                    active[3] = (byte)'5';
                    Reject(() => reader.ApplyMotion(active, 0, active.Length));
                    Match(reader, previous);
                    packet[3] = (byte)'2';
                }
                reader.ApplyMotion(packet, 0, packet.Length);
                Match(reader, next);
                previous = next;
            }
        }
    }

    static void MotionPhases()
    {
        // Fixed independent vectors include both signs of two non-integral
        // divisions, every small pair, all escape widths and a long copy.
        int[] displacements = { 17, 120, 301, 73, 480 };
        int[] expected = { 433, 209, 960, 177, 358 };
        for (int phase = 0; phase < 5; phase++)
        {
            long tick = 4294967300L + phase; // keep all 64 bits when taking the phase
            int travel = 0;
            const int copies = 64, count = 24 + 13 + copies;
            Row At(int index, int dx = 0, int dy = 0) =>
                Unit((ulong)index, 3, unchecked(0x42800000u + (uint)(travel + dx)),
                                     unchecked(0xc2000000u + (uint)(dy - travel)));
            var history = new ViewDelta.MotionHistory();
            var reader = new ViewDelta.Reader();
            Snapshot last = null;
            for (int i = 0; i <= 5; i++)
            {
                if (i > 0) travel += displacements[i - 1];
                var snapshot = Frame(tick - 6 + i, Enumerable.Range(0, count).Select(j => At(j)).ToArray());
                var bytes = Motion(last, snapshot, history);
                reader.ApplyMotion(bytes, 0, bytes.Length);
                last = snapshot;
            }
            travel += expected[phase];
            var rows = new List<Row>();
            var fields = new List<(uint Value, int Width)>();
            bool compact = phase == 0 || phase == 2 || phase == 4;
            void Add(uint x, uint y, int tag, int extra = -1)
            {
                static int Signed(uint n) => (n & 1) == 0 ? (int)(n >> 1) : ~(int)(n >> 1);
                rows.Add(At(rows.Count, Signed(x), Signed(y)));
                if (compact && tag != 13)
                {
                    fields.Add(((uint)(1 | tag << 1), 5));
                    if (extra >= 0) fields.Add(((uint)extra, 2));
                    return;
                }
                int bits = 0;
                for (uint n = x | y; n != 0; n >>= 1) bits++;
                int code = bits <= 13 ? bits : bits <= 16 ? 14 : 15;
                int width = code < 14 ? code : code == 14 ? 16 : 32;
                if (compact) fields.Add((27, 5));
                else fields.Add((1, 1));
                fields.Add(((uint)code, 4));
                fields.Add((x, width));
                fields.Add((y, width));
            }
            for (int i = 1; i <= 8; i++) Add((uint)(i % 3), (uint)(i / 3), i);
            int k = 0;
            for (uint x = 3; x <= 4; x++)
                for (uint y = 0; y <= 4; y++) Add(x, y, 9 + k / 4, k++ % 4);
            for (uint y = 3; y <= 4; y++)
                for (uint x = 0; x <= 2; x++) Add(x, y, 9 + k / 4, k++ % 4);
            for (int width = 3; width <= 13; width++) Add((1u << width) - 1, 1, 13);
            Add(0xffff, 1, 13);
            Add(0xffffffff, 1, 13);
            while (rows.Count < count) rows.Add(At(rows.Count));
            fields.Add((1, 7));
            fields.Add((copies - 1, 18));
            var current = Frame(tick, rows.ToArray());
            var reference = MotionBits(last, current, fields.ToArray());
            reference[3] = (byte)'4';
            var packet = Motion(last, current, history);
            Check(packet.SequenceEqual(reference), "TMV4 phase " + phase);
            if (compact)
            {
                foreach (var prefix in new (uint, int)[][]
                {
                    new (uint, int)[] { (29, 5) }, // reserved
                    new (uint, int)[] { (31, 5) },
                    new (uint, int)[] { (27, 5), (1, 4), (1, 1), (0, 1) }, // noncanonical width
                })
                {
                    var invalid = MotionBits(last, current, prefix.Concat(fields.Skip(1)).ToArray());
                    invalid[3] = (byte)'4';
                    Reject(() => reader.ApplyMotion(invalid, 0, invalid.Length));
                }
                // An explicitly wide pair at the edge of the 5x5 square
                // must be rejected even if the resulting row hash matches.
                int at = 8 + 9 * 2; // (4,4) is the tenth pair in the outer ring.
                var wide = new (uint, int)[] { (27, 5), (3, 4), (4, 3), (4, 3) };
                var bad = MotionBits(last, current, fields.Take(at).Concat(wide).Concat(fields.Skip(at + 2)).ToArray());
                bad[3] = (byte)'4';
                Reject(() => reader.ApplyMotion(bad, 0, bad.Length));
                Match(reader, last);
            }
            var damaged = (byte[])packet.Clone();
            damaged[28] ^= 1;
            Reject(() => reader.ApplyMotion(damaged, 0, damaged.Length));
            Reject(() => reader.ApplyMotion(packet, 0, packet.Length - 4));
            Match(reader, last);
            reader.ApplyMotion(packet, 0, packet.Length);
            Match(reader, current);
        }
    }

    // A stable mixed roster including two formerly stationary actors.
    // Build each valid TMV5 stream independently, one field at a time.
    static void ActiveMotion()
    {
        const int count = 2048;
        uint[] estimates = { 120, 60, 240, 180, 0 };
        for (int phase = 0; phase < 5; ++phase)
        {
            long tick = 4294967300L + phase;
            var history = new ViewDelta.MotionHistory();
            var reader = new ViewDelta.Reader();
            Snapshot previous = null;
            var rows = Enumerable.Range(0, count).Select(i => Unit((ulong)i, 1, 0x42800000, 0x42000000)).ToArray();
            for (int j = 0; j <= 5; ++j)
            {
                if (j > 0)
                    for (int i = 4; i < count; i += 8) { rows[i].X += 120; rows[i].Y -= 120; }
                var frame = Frame(tick - 6 + j, rows);
                byte[] packet = Motion(previous, frame, history);
                reader.ApplyMotion(packet, 0, packet.Length);
                previous = frame;
            }
            bool even = (phase & 1) == 0;
            int side = phase == 2 || phase == 4 ? 5 : 3;
            int prefix = phase == 0 ? 3 : 4;
            var fields = new List<(uint, int)> { (0, 19), (count - 1, 19) };
            void Add(int i, uint x, uint y)
            {
                static int Signed(uint n) => (n & 1) == 0 ? (int)(n >> 1) : ~(int)(n >> 1);
                rows[i].X = unchecked(rows[i].X + (uint)Signed(x));
                rows[i].Y = unchecked(rows[i].Y + (uint)Signed(y));
                if (x < side && y < side)
                {
                    uint pair = x + y * (uint)side;
                    if (!even || pair < 6) fields.Add((pair, prefix));
                    else
                    {
                        uint group = (1u << prefix) - 6;
                        fields.Add((6 + (pair - 6) % group, prefix));
                        fields.Add(((pair - 6) / group, 1));
                    }
                    return;
                }
                int n = 0;
                for (uint bits = x | y; bits > 0; bits >>= 1) n++;
                int code = n <= 13 ? n : n <= 16 ? 14 : 15;
                int width = code <= 13 ? code : code == 14 ? 16 : 32;
                if (even)
                {
                    fields.Add(((2u << prefix) - 1, prefix + 1));
                    fields.Add(((uint)code, 4));
                }
                else
                {
                    fields.Add(((uint)Math.Min(15, code + 7), 4));
                    if (code >= 8) fields.Add(((uint)code - 8, 3));
                }
                fields.Add((x, width));
                fields.Add((y, width));
            }
            Add(0, 2, 0);
            for (int i = 4; i < count; i += 8)
            {
                rows[i].X += estimates[phase];
                rows[i].Y -= estimates[phase];
                int k = (i / 8) % 42;
                if (k < 25) Add(i, (uint)(k % 5), (uint)(k / 5));
                else Add(i, (1u << (k - 24)) - 1, 1);
            }
            fields.Add((count, 19));
            Add(count - 1, uint.MaxValue, 0);
            var current = Frame(tick, rows);
            byte[] Fields(IEnumerable<(uint, int)> values)
            {
                var result = MotionBits(previous, current, values.ToArray());
                result[3] = (byte)'5';
                return result;
            }
            byte[] valid = Motion(previous, current, history);
            Check(valid.SequenceEqual(Fields(fields)), "active phase " + phase);
            void Bad(byte[] packet)
            {
                Reject(() => reader.ApplyMotion(packet, 0, packet.Length));
                Match(reader, previous);
            }
            Bad(valid[..^4]);
            Bad(Fields(new (uint, int)[] { (count + 1, 19) }));
            Bad(Fields(new (uint, int)[] { (4, 19) })); // already moving
            Bad(Fields(new (uint, int)[] { (0, 19), (0, 19) }));
            Bad(Fields(new (uint, int)[] { (0, 19), (count, 19), (0, prefix) }));
            // This encodes the same +1,0 first displacement using a wide
            // pair instead of the mandatory short tag, preserving the hash.
            var wide = even ? new (uint, int)[] { ((2u << prefix) - 1, prefix + 1), (2, 4) }
                            : new (uint, int)[] { (9, 4) };
            Bad(Fields(fields.Take(2).Concat(wide).Append((2u, 2)).Append((0u, 2)).Concat(fields.Skip(3))));
            var damaged = (byte[])valid.Clone();
            damaged[28] ^= 1;
            Bad(damaged);
            reader.ApplyMotion(valid, 0, valid.Length);
            Check(reader.SameRoster, "stable active motion not recognized");
            Match(reader, current);

            // A replacement changes no row count but must keep the edit.
            rows[^1].Type++;
            var edited = Frame(tick + 1, rows);
            var delta = Motion(current, edited, history);
            Check(BitConverter.ToUInt32(delta) != ActiveMagic, "active motion swallowed a type change");
            reader.ApplyMotion(delta, 0, delta.Length);
            Match(reader, edited);
        }
    }

    // Compare the exact bytes on both sides of the 32-bit format threshold.
    // Removing five moving actors remaps idle rows onto nonempty scratch slots.
    static void IdleTrails()
    {
        foreach (int firstGap in new[] { 24, 25, 26 })
        {
            var history = new ViewDelta.MotionHistory();
            var reader = new ViewDelta.Reader();
            Snapshot previous = null;
            var rows = Enumerable.Range(0, firstGap + 101).Select(i => Unit((ulong)i + 5)).ToArray();
            for (int tick = 1; tick <= 7; tick++)
            {
                var prefix = Enumerable.Range(0, tick == 7 ? 0 : 5)
                    .Select(i => Unit((ulong)i, 1, (uint)tick));
                var frame = Frame(tick, prefix.Concat(rows).ToArray());
                var bytes = Motion(previous, frame, history);
                reader.ApplyMotion(bytes, 0, bytes.Length);
                previous = frame;
            }

            // Five +1 displacements on phase 3. Standard coding costs
            // 5 * 9 + 4 * 24 + min(firstGap,25) bits, active costs
            // 6 * 19 + 5 * 4. A 31-bit saving must keep the old format.
            var fields = new List<(uint, int)> { ((uint)firstGap, 19) };
            for (int i = firstGap; i < rows.Length; i += 25)
            {
                rows[i].X++;
                fields.Add(((uint)Math.Min(i + 25, rows.Length), 19));
                fields.Add((2, 4));
            }
            var next = Frame(8, rows);
            var expected = Motion(previous, next);
            if (firstGap >= 25)
            {
                expected = MotionBits(previous, next, fields.ToArray());
                expected[3] = (byte)'5';
            }
            var actual = Motion(previous, next, history);
            Check(actual.SequenceEqual(expected), "idle trail costs or remap, gap " + firstGap);
            reader.ApplyMotion(actual, 0, actual.Length);
            Match(reader, next);
        }
    }

    static void MotionPrediction()
    {
        var history = new ViewDelta.MotionHistory();
        var live = new ViewDelta.Reader();
        var returning = new ViewDelta.Reader();
        var fresh = new ViewDelta.Reader();
        Snapshot previous = null;
        const int checkpoint = 13;
        for (int step = 0; step < 36; step++)
        {
            var next = step == 26 ? Frame(previous.Tick + 1, previous.Buf[..previous.Count]) : Periodic(step);
            var old = Motion(previous, next);
            var packet = Motion(previous, next, history);
            if (step <= 5 || (step > checkpoint && step <= checkpoint + 5) || step == 26)
                Check(packet.SequenceEqual(old), "incompatible warm-up or stationary frame at " + step);
            if (step == 6 || step == 9 || step == checkpoint + 6 || step == 35)
                Check(BitConverter.ToUInt32(packet, 0) == PredictedMagic && packet.Length < old.Length,
                      "five-step displacement not used at " + step);

            if (step == 6)
            {
                // A valid packet with the right baseline but no history.
                var cold = new ViewDelta.Reader();
                var key = Motion(null, previous);
                cold.ApplyMotion(key, 0, key.Length);
                Reject(() => cold.ApplyMotion(packet, 0, packet.Length));
                Match(cold, previous);
                cold.ApplyMotion(old, 0, old.Length);
                Match(cold, next);
            }

            if (step == 9)
            {
                // A late hash failure must not consume a history slot. Retry
                // the intact packet and verify the next full cycle as well.
                var rows = live.Rows;
                Reject(() => live.Apply(packet));
                Reject(() => live.ApplyMotion(packet, 0, packet.Length - 4));
                var bad = (byte[])packet.Clone();
                bad[40] ^= 1;
                Reject(() => live.ApplyMotion(bad, 0, bad.Length));
                bad[40] ^= 1;
                bad[28] ^= 1;
                Reject(() => live.ApplyMotion(bad, 0, bad.Length));
                Check(ReferenceEquals(rows, live.Rows) && !live.IsKeyframe, "failed prediction published rows");
                Match(live, previous);
            }

            live.ApplyMotion(packet, 0, packet.Length);
            Match(live, next);
            if (step < 9 || step > checkpoint)
            {
                returning.ApplyMotion(packet, 0, packet.Length);
                Match(returning, next);
            }
            if (step == checkpoint)
            {
                // Only the arriving seats receive this key. The uninterrupted
                // seat must decode the same subsequent stream as both of them.
                var key = Motion(null, next, history);
                foreach (var reader in new[] { returning, fresh })
                {
                    reader.ApplyMotion(key, 0, key.Length);
                    Check(reader.IsKeyframe, "return checkpoint not reported");
                    Match(reader, next);
                }
            }
            if (step > checkpoint)
            {
                fresh.ApplyMotion(packet, 0, packet.Length);
                Match(fresh, next);
            }
            if (previous != null) Array.Clear(previous.Buf); // recycled by the producer
            previous = next;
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
        var motion = new ViewDelta.Reader();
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
            var packed = Motion(tick % 120 == 0 ? null : previous, next);
            reader.Apply(packet);
            motion.ApplyMotion(packed, 0, packed.Length);
            Match(reader, next);
            Match(motion, next);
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
        MotionWidths();
        MotionRecovery();
        MotionRuns();
        MotionTraffic();
        MotionHistoryGuard();
        MotionPhases();
        ActiveMotion();
        IdleTrails();
        MotionPrediction();
        Poses();
        Sequence();
        SparseMovement();
        Loopback();
    }
}
