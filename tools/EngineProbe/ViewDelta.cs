using System;
using System.IO;
using Row = TABMP.Sim.Checksum.Row;
using Snapshot = TABMP.Sim.Checksum.Snapshot;

namespace TABMP.MP;

// Display data for live and offline use. The entity hash excludes globals,
// physics and ownership. It must never substitute for a seat's simulation ACK.
internal static class ViewDelta
{
    const uint Magic = 0x31564d54; // TMV1, little endian
    const uint MotionMagic = 0x32564d54; // TMV2, native deltas only
    const uint CycleMagic = 0x33564d54; // TMV3, residual against motion five updates ago
    const int Header = 40;
    internal const int MaxRows = 262144;
    internal const int MaxBytes = 8 * 1024 * 1024;
    const byte Copy = 0, Remove = 1, Insert = 2, Move = 3, ShortCopy = 32;

    static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("Invalid entity view or missing baseline");
    }

    // Same field order and raw float bits as Checksum.Take. Only Count rows
    // are live. Snapshot.Buf is pooled and must not escape the tick boundary.
    internal static ulong Hash(Row[] rows, int count)
    {
        Check(count >= 0 && count <= MaxRows && rows != null && count <= rows.Length);
        ulong value = 1469598103934665603UL;
        unchecked
        {
            for (int i = 0; i < count; i++)
            {
                ref Row row = ref rows[i];
                Check((i == 0 || rows[i - 1].Id < row.Id) && row.Extra == 0 &&
                      (row.X & 0x7f800000U) != 0x7f800000U && (row.Y & 0x7f800000U) != 0x7f800000U);
                value = (value ^ row.Id) * 1099511628211UL;
                value = (value ^ (uint)row.Type) * 1099511628211UL;
                value = (value ^ row.X) * 1099511628211UL;
                value = (value ^ row.Y) * 1099511628211UL;
            }
        }
        return value;
    }

    static void WriteRow(BinaryWriter w, in Row row)
    {
        w.Write(row.Id);
        w.Write(row.Type);
        w.Write(row.X);
        w.Write(row.Y);
    }

    // Nearby floats usually differ only in their low mantissa bits. Subtract
    // their bit patterns modulo 2^32, never the floats. This preserves even
    // subnormals, signed zero and movement across an exponent boundary.
    static int Width(int n) => n == 0 ? 0 :
        n >= -128 && n <= 127 ? 1 :
        n >= -32768 && n <= 32767 ? 2 :
        n >= -8388608 && n <= 8388607 ? 3 : 4;

    static void WriteDiff(BinaryWriter w, int width, int n)
    {
        unchecked
        {
            switch (width)
            {
                case 1: w.Write((byte)n); break;
                case 2: w.Write((short)n); break;
                case 3: w.Write((short)n); w.Write((byte)(n >> 16)); break;
                case 4: w.Write(n); break;
            }
        }
    }

    static uint ReadDiff(BinaryReader r, int width, uint previous)
    {
        int n = width switch
        {
            0 => 0,
            1 => r.ReadSByte(),
            2 => r.ReadInt16(),
            3 => r.ReadUInt16() | (r.ReadSByte() << 16),
            4 => r.ReadInt32(),
            _ => throw new InvalidDataException("Invalid coordinate width")
        };
        return unchecked(previous + (uint)n);
    }

    internal static byte[] Encode(Snapshot previous, Snapshot current)
    {
        Validate(previous, current);
        using var data = new MemoryStream(previous == null ? Header + current.Count * 20 : 1024);
        using var w = new BinaryWriter(data);
        Write(w, previous, current);
        return data.ToArray();
    }

    // Native frames already have an expandable stream. Write the length and
    // rows in place to avoid building a second packet and copying it twice.
    internal static void WriteFramed(BinaryWriter w, Snapshot previous, Snapshot current) =>
        WriteFramed(w, previous, current, false);

    internal static void WriteMotionFramed(BinaryWriter w, Snapshot previous, Snapshot current) =>
        WriteFramed(w, previous, current, previous != null);

    static void WriteFramed(BinaryWriter w, Snapshot previous, Snapshot current, bool motion,
                            MotionHistory history = null)
    {
        Validate(previous, current);
        bool cycle = history != null && previous != null && history.Prepare(previous, current);
        var stream = w.BaseStream;
        long prefix = stream.Position;
        w.Write(0);
        Write(w, previous, current, motion, cycle ? history : null);
        long end = stream.Position;
        stream.Position = prefix;
        w.Write(checked((int)(end - prefix - sizeof(int))));
        stream.Position = end;
        history?.Commit(current.Tick, current.EntityHash, previous == null);
    }

    static void Validate(Snapshot previous, Snapshot current)
    {
        Check(current != null && current.Tick >= 0 && Hash(current.Buf, current.Count) == current.EntityHash);
        if (previous != null)
            Check(previous.Tick >= 0 && previous.Tick == current.Tick - 1 &&
                  Hash(previous.Buf, previous.Count) == previous.EntityHash);
    }

    static void Write(BinaryWriter w, Snapshot previous, Snapshot current, bool motion = false,
                      MotionHistory cycle = null)
    {
        long start = w.BaseStream.Position;
        w.Write(cycle != null ? CycleMagic : motion ? MotionMagic : Magic);
        w.Write(current.Tick);
        w.Write(previous?.Tick ?? -1L);
        w.Write(previous?.EntityHash ?? 0UL);
        w.Write(current.EntityHash);
        w.Write(current.Count);
        if (previous == null)
        {
            for (int i = 0; i < current.Count; i++) WriteRow(w, current.Buf[i]);
        }
        else if (motion)
            WriteMotion(w, previous, current, cycle);
        else
        {
            int source = 0, target = 0;
            int copies = 0;
            void FlushCopies()
            {
                if (copies == 0) return;
                if (copies <= 256 - ShortCopy)
                    w.Write((byte)(ShortCopy + copies - 1));
                else
                {
                    w.Write(Copy);
                    w.Write(copies);
                }
                copies = 0;
            }

            // Both cursors move forward. A type change replaces the row.
            while (source < previous.Count || target < current.Count)
            {
                if (source < previous.Count &&
                    (target == current.Count || previous.Buf[source].Id < current.Buf[target].Id))
                {
                    FlushCopies();
                    w.Write(Remove);
                    source++;
                }
                else if (source == previous.Count || current.Buf[target].Id < previous.Buf[source].Id)
                {
                    FlushCopies();
                    w.Write(Insert);
                    WriteRow(w, current.Buf[target++]);
                }
                else
                {
                    ref Row before = ref previous.Buf[source++];
                    ref Row after = ref current.Buf[target++];
                    if (before.Type == after.Type && before.X == after.X && before.Y == after.Y)
                    {
                        copies++;
                        continue;
                    }
                    FlushCopies();
                    if (before.Type != after.Type)
                    {
                        w.Write(Remove);
                        w.Write(Insert);
                        WriteRow(w, after);
                        continue;
                    }
                    int dx = unchecked((int)(after.X - before.X));
                    int dy = unchecked((int)(after.Y - before.Y));
                    int x = Width(dx), y = Width(dy);
                    w.Write((byte)(Move + x * 5 + y));
                    WriteDiff(w, x, dx);
                    WriteDiff(w, y, dy);
                }
            }
            FlushCopies();
        }
        Check(w.BaseStream.Position - start <= MaxBytes);
    }

    // A native room already has an authenticated packet and a verified
    // previous frame. Use one bit for a stationary row and a common width
    // for the pair of signed coordinate deltas. No velocity history is
    // needed. An ordinary keyframe is a complete baseline for a return.
    static readonly byte[] BitCounts = MakeBitCounts();

    static byte[] MakeBitCounts()
    {
        var result = new byte[256];
        for (int i = 1; i < result.Length; i++) result[i] = (byte)(1 + result[i >> 1]);
        return result;
    }

    static int Code(uint bits) => bits < 256 ? BitCounts[bits] :
        bits < 65536 ? Math.Min(14, 8 + BitCounts[bits >> 8]) : 15;
    static uint Zig(int delta) => unchecked((uint)((delta << 1) ^ (delta >> 31)));
    static uint Unzig(uint code) => unchecked((code >> 1) ^ (0u - (code & 1)));

    // Consume/produce little-endian words, low bits first. Each operation
    // takes at most 32 bits and leaves fewer than 32 in the accumulator.
    struct Bits
    {
        ulong pending;
        int used;

        internal void Put(BinaryWriter w, uint value, int width)
        {
            pending |= (ulong)value << used;
            used += width;
            if (used < 32) return;
            w.Write(unchecked((uint)pending));
            pending >>= 32;
            used -= 32;
        }

        internal void Copies(BinaryWriter w, int n)
        {
            if (n == 0) return;
            // 1 + escape(4) + copy(2) + count minus one(18).
            if (n > 25) Put(w, 1u | ((uint)(n - 1) << 7), 25);
            else Put(w, 0, n);
        }

        internal void Finish(BinaryWriter w)
        {
            if (used != 0) w.Write((uint)pending);
        }

        internal uint Get(BinaryReader r, int width)
        {
            if (used < width)
            {
                pending |= (ulong)r.ReadUInt32() << used;
                used += 32;
            }
            uint value = (uint)(pending & ((1UL << width) - 1));
            pending >>= width;
            used -= width;
            return value;
        }

        internal bool ZeroPadding => pending == 0;
    }

    // A physical update spans 2.5 world ticks. For many actors the exact
    // change in the position bits repeats every five ticks. TMV3 uses that
    // change as a coding baseline only. No position is displayed or published
    // until its complete residual has been applied and the row hash verified.
    internal sealed class MotionHistory
    {
        const int Period = 5;
        struct Shift { internal uint X, Y; }
        struct Trail { internal Shift A, B, C, D, E; }
        Trail[] prior = Array.Empty<Trail>(), next = Array.Empty<Trail>();
        int depth;
        long tick = -1;
        ulong hash;

        // Insert/remove costs are identical. They still break a copy run.
        struct Cost
        {
            int bits, copies;
            internal int Size => bits + Math.Min(copies, 25);
            internal void Break() { bits = Size; copies = 0; }
            internal void Add(uint x, uint y)
            {
                if ((x | y) == 0) { copies++; return; }
                Break();
                int code = Code(Zig(unchecked((int)x)) | Zig(unchecked((int)y)));
                bits += 5 + 2 * (code < 14 ? code : code == 14 ? 16 : 32);
            }
        }

        internal void WriteFramed(BinaryWriter w, Snapshot previous, Snapshot current) =>
            ViewDelta.WriteFramed(w, previous, current, previous != null, this);

        internal bool Ready => depth == Period;

        internal bool Prepare(Snapshot previous, Snapshot current)
        {
            if (tick != previous.Tick || hash != previous.EntityHash) depth = 0;
            return Capture(previous.Buf, previous.Count, current.Buf, current.Count, Ready);
        }

        // Remap the trails in the same sorted order as the rows. Never keep
        // references to the game's pooled snapshots. A birth or type change
        // has zero history even if another actor formerly occupied this index.
        internal bool Capture(Row[] before, int n, Row[] after, int m, bool compare)
        {
            if (next.Length < m) next = new Trail[Math.Min(MaxRows, Math.Max(m, next.Length * 2))];
            Cost raw = default, residual = default;
            int i = 0;
            for (int j = 0; j < m; j++)
            {
                ref Row row = ref after[j];
                if (i < n && before[i].Id < row.Id)
                {
                    raw.Break();
                    residual.Break();
                    do { i++; } while (i < n && before[i].Id < row.Id);
                }
                if (i == n || before[i].Id != row.Id || before[i].Type != row.Type)
                {
                    raw.Break();
                    residual.Break();
                    next[j] = default;
                    continue;
                }
                ref Row old = ref before[i];
                uint x = unchecked(row.X - old.X), y = unchecked(row.Y - old.Y);
                ref Trail dest = ref next[j];
                if (depth == 0) dest = default;
                else
                {
                    ref Trail p = ref prior[i];
                    dest.A = p.B;
                    dest.B = p.C;
                    dest.C = p.D;
                    dest.D = p.E;
                    if (compare)
                    {
                        raw.Add(x, y);
                        residual.Add(unchecked(x - p.A.X), unchecked(y - p.A.Y));
                    }
                }
                dest.E.X = x;
                dest.E.Y = y;
                i++;
            }
            // Save at least one complete word regardless of final padding.
            return compare && raw.Size - residual.Size >= 32;
        }

        internal void Commit(long t, ulong h, bool key)
        {
            tick = t;
            hash = h;
            // A return checkpoint is sent only to the returning seats.
            // Five ordinary deltas rebuild the same history for everyone.
            if (key) { depth = 0; return; }
            var temp = prior;
            prior = next;
            next = temp;
            if (depth < Period) depth++;
        }

        internal Row Predict(Row row, int i)
        {
            row.X = unchecked(row.X + prior[i].A.X);
            row.Y = unchecked(row.Y + prior[i].A.Y);
            return row;
        }
    }

    static void WriteMotion(BinaryWriter w, Snapshot previous, Snapshot current, MotionHistory cycle)
    {
        Bits bits = default;
        int source = 0, target = 0, copies = 0;
        while (source < previous.Count || target < current.Count)
        {
            if (source < previous.Count && (target == current.Count ||
                previous.Buf[source].Id < current.Buf[target].Id ||
                (previous.Buf[source].Id == current.Buf[target].Id &&
                 previous.Buf[source].Type != current.Buf[target].Type)))
            {
                bits.Copies(w, copies);
                copies = 0;
                bits.Put(w, 1 | (1 << 5), 7);
                source++;
                continue;
            }
            ref Row row = ref current.Buf[target++];
            if (source == previous.Count || row.Id < previous.Buf[source].Id)
            {
                bits.Copies(w, copies);
                copies = 0;
                bits.Put(w, 1 | (2 << 5), 7);
                bits.Put(w, unchecked((uint)row.Id), 32);
                bits.Put(w, (uint)(row.Id >> 32), 32);
                bits.Put(w, unchecked((uint)row.Type), 32);
                bits.Put(w, row.X, 32);
                bits.Put(w, row.Y, 32);
                continue;
            }
            Row old = previous.Buf[source];
            if (cycle != null) old = cycle.Predict(old, source);
            source++;
            uint x = Zig(unchecked((int)(row.X - old.X)));
            uint y = Zig(unchecked((int)(row.Y - old.Y)));
            if ((x | y) == 0) { copies++; continue; }
            bits.Copies(w, copies);
            copies = 0;
            int code = Code(x | y);
            uint tag = 1u | ((uint)code << 1);
            if (code <= 13)
                bits.Put(w, tag | (x << 5) | (y << (5 + code)), 5 + 2 * code);
            else
            {
                int width = code == 14 ? 16 : 32;
                bits.Put(w, tag, 5);
                bits.Put(w, x, width);
                bits.Put(w, y, width);
            }
        }
        bits.Copies(w, copies);
        bits.Finish(w);
    }

    internal sealed class Reader
    {
        readonly MotionHistory history = new MotionHistory();
        internal long Tick { get; private set; } = -1;
        internal bool IsKeyframe { get; private set; }
        internal ulong EntityHash { get; private set; }
        internal int Count { get; private set; }
        // Consumers may borrow the current prefix only until the next Apply.
        internal Row[] Rows { get; private set; } = Array.Empty<Row>();
        Row[] scratch = Array.Empty<Row>();

        static Row ReadRow(BinaryReader r) => new Row
        {
            Id = r.ReadUInt64(), Type = r.ReadInt32(), X = r.ReadUInt32(), Y = r.ReadUInt32()
        };

        internal void Apply(byte[] packet) => Apply(packet, 0, packet?.Length ?? 0);

        // Bound the reader to just the borrowed segment. A truncated row
        // must not consume the colony or visual data following that segment.
        internal void Apply(byte[] packet, int offset, int length) => Apply(packet, offset, length, false);

        internal void ApplyMotion(byte[] packet, int offset, int length) => Apply(packet, offset, length, true);

        void Apply(byte[] packet, int offset, int length, bool motion)
        {
            Check(packet != null && length >= Header && length <= MaxBytes &&
                  offset >= 0 && offset <= packet.Length - length);
            try
            {
                using var r = new BinaryReader(new MemoryStream(packet, offset, length, false));
                uint magic = r.ReadUInt32();
                long tick = r.ReadInt64(), previous = r.ReadInt64();
                ulong basis = r.ReadUInt64(), expected = r.ReadUInt64();
                int count = r.ReadInt32();
                bool key = previous == -1;
                Check(tick > Tick && count >= 0 && count <= MaxRows);
                if (key) Check(magic == Magic && basis == 0 && length == Header + 20 * count);
                else
                {
                    Check(Tick >= 0 && previous == Tick && previous == tick - 1 && basis == EntityHash);
                    if (motion)
                        Check((magic == MotionMagic || (magic == CycleMagic && history.Ready)) && (length & 3) == 0 &&
                              count <= Count + (length - Header) * 8 / 167);
                    else
                        Check(magic == Magic && count <= Count + (length - Header) / 21);
                }

                if (scratch.Length < count)
                    scratch = new Row[Math.Min(MaxRows, Math.Max(count, scratch.Length * 2))];
                if (key)
                    for (int i = 0; i < count; i++) scratch[i] = ReadRow(r);
                else if (motion)
                    ReadMotion(r, count, magic == CycleMagic);
                else
                    ReadChanges(r, count);
                Check(r.BaseStream.Position == length && Hash(scratch, count) == expected);

                // Publish only a complete, verified buffer. A corrupt delta
                // leaves both the current frame and its recovery point intact.
                if (motion && !key) history.Capture(Rows, Count, scratch, count, false);
                history.Commit(tick, expected, key || !motion);
                var old = Rows;
                Rows = scratch;
                scratch = old;
                Tick = tick;
                IsKeyframe = key;
                EntityHash = expected;
                Count = count;
            }
            catch (EndOfStreamException e)
            {
                throw new InvalidDataException("Truncated entity view", e);
            }
        }

        Row Basis(int index, bool cycle) => cycle ? history.Predict(Rows[index], index) : Rows[index];

        void ReadMotion(BinaryReader r, int count, bool cycle)
        {
            Bits bits = default;
            int source = 0, target = 0;
            while (source < Count || target < count)
            {
                if (bits.Get(r, 1) == 0)
                {
                    Check(source < Count && target < count);
                    scratch[target++] = Basis(source++, cycle);
                    continue;
                }
                int code = (int)bits.Get(r, 4);
                if (code != 0)
                {
                    Check(source < Count && target < count);
                    int width = code < 14 ? code : code == 14 ? 16 : 32;
                    uint x = bits.Get(r, width), y = bits.Get(r, width);
                    Check(Code(x | y) == code);
                    var row = Basis(source++, cycle);
                    row.X = unchecked(row.X + Unzig(x));
                    row.Y = unchecked(row.Y + Unzig(y));
                    scratch[target++] = row;
                    continue;
                }
                switch (bits.Get(r, 2))
                {
                    case 0:
                        int n = (int)bits.Get(r, 18) + 1;
                        Check(n > 25 && n <= Count - source && n <= count - target);
                        if (cycle)
                            for (int k = 0; k < n; k++) scratch[target + k] = Basis(source + k, true);
                        else Array.Copy(Rows, source, scratch, target, n);
                        source += n;
                        target += n;
                        break;
                    case 1:
                        Check(source < Count);
                        source++;
                        break;
                    case 2:
                        Check(target < count);
                        scratch[target++] = new Row
                        {
                            Id = bits.Get(r, 32) | ((ulong)bits.Get(r, 32) << 32),
                            Type = unchecked((int)bits.Get(r, 32)),
                            X = bits.Get(r, 32), Y = bits.Get(r, 32)
                        };
                        break;
                    default: throw new InvalidDataException("Unknown motion edit");
                }
            }
            Check(bits.ZeroPadding);
        }

        void ReadChanges(BinaryReader r, int count)
        {
            int source = 0, target = 0;
            while (source < Count || target < count)
            {
                byte op = r.ReadByte();
                switch (op >= ShortCopy ? Copy : op)
                {
                    case Copy:
                        int n = op == Copy ? r.ReadInt32() : op - ShortCopy + 1;
                        Check(n > 0 && n <= Count - source && n <= count - target);
                        Array.Copy(Rows, source, scratch, target, n);
                        source += n;
                        target += n;
                        break;
                    case Remove:
                        Check(source < Count);
                        source++;
                        break;
                    case Insert:
                        Check(target < count);
                        scratch[target++] = ReadRow(r);
                        break;
                    default:
                        int widths = op - Move;
                        Check(widths >= 1 && widths < 25);
                        Check(source < Count && target < count);
                        var row = Rows[source++];
                        row.X = ReadDiff(r, widths / 5, row.X);
                        row.Y = ReadDiff(r, widths % 5, row.Y);
                        scratch[target++] = row;
                        break;
                }
            }
        }
    }
}
