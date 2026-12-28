using System;
using System.IO;
using System.Runtime.CompilerServices;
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
    const uint PhaseMagic = 0x34564d54; // TMV4, residual against a phase-specific estimate
    const uint ActiveMagic = 0x35564d54; // TMV5, phase residuals on active rows only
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
        uint format = !motion ? Magic : history?.Prepare(previous, current) ?? MotionMagic;
        var stream = w.BaseStream;
        long prefix = stream.Position;
        w.Write(0);
        Write(w, previous, current, format, history);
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

    static void Write(BinaryWriter w, Snapshot previous, Snapshot current, uint format = Magic,
                      MotionHistory history = null)
    {
        long start = w.BaseStream.Position;
        w.Write(format);
        w.Write(current.Tick);
        w.Write(previous?.Tick ?? -1L);
        w.Write(previous?.EntityHash ?? 0UL);
        w.Write(current.EntityHash);
        w.Write(current.Count);
        if (previous == null)
        {
            for (int i = 0; i < current.Count; i++) WriteRow(w, current.Buf[i]);
        }
        else if (format == ActiveMagic)
            history.WriteActive(w, previous, current);
        else if (format != Magic)
            WriteMotion(w, previous, current, history, format);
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

    // Sizing and emitting each moving row visit these primitives repeatedly.
    // Keep the caller's phase and bit widths visible to the JIT.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int Code(uint bits) => bits < 256 ? BitCounts[bits] :
        bits < 65536 ? Math.Min(14, 8 + BitCounts[bits >> 8]) : 15;
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static int MotionWidth(int code) => code < 14 ? code : code == 14 ? 16 : 32;
    static uint Zig(int delta) => unchecked((uint)((delta << 1) ^ (delta >> 31)));
    static uint Unzig(uint code) => unchecked((code >> 1) ^ (0u - (code & 1)));

    // Consume/produce little-endian words, low bits first. Each operation
    // takes at most 32 bits and leaves fewer than 32 in the accumulator.
    struct Bits
    {
        ulong pending;
        int used;

        [MethodImpl(MethodImplOptions.AggressiveInlining)]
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

    // A physics step spans 2.5 world ticks. For many actors the exact
    // change in the position bits repeats every five ticks. TMV3 uses that
    // change as a coding baseline only. No position is displayed or published
    // until its complete residual has been applied and the row hash verified.
    const int Period = 5;
    static bool ShortCodes(int phase) => phase == 0 || phase == 2 || phase == 4;

    internal sealed class MotionHistory
    {
        struct Shift { internal uint X, Y; }
        struct Trail
        {
            internal Shift A, B, C, D, E;
            internal bool Idle => (A.X | A.Y | B.X | B.Y | C.X | C.Y | D.X | D.Y | E.X | E.Y) == 0;
        }

        // Sorted indices of rows moving after five still updates. The writer
        // reuses the list across frames. MaxRows itself is the largest legal
        // terminator, so an index needs 19 bits even at the upper bound.
        const int IndexBits = 19;
        int[] waking = Array.Empty<int>();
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
            internal void Copy() => copies++;
            [MethodImpl(MethodImplOptions.AggressiveInlining)]
            internal void Add(uint x, uint y, bool compact = false)
            {
                if ((x | y) == 0) { Copy(); return; }
                Break();
                x = Zig(unchecked((int)x));
                y = Zig(unchecked((int)y));
                if (compact)
                {
                    if (x <= 4 && y <= 4)
                    {
                        bits += x <= 2 && y <= 2 ? 5 : 7;
                        return;
                    }
                    bits += 4; // escape before the normal width
                }
                int code = Code(x | y);
                bits += 5 + 2 * MotionWidth(code);
            }
        }

        // Two physics steps span five world updates. The interpolated
        // coordinates have a different slope at each of those five points.
        // Combine recent displacements A..E (oldest first) in bit space.
        // These are only coding estimates. Both endpoints wrap at 32 bits
        // and truncate signed division toward zero, including at a sign or
        // exponent change. The receiver always applies the exact residual.
        [MethodImpl(MethodImplOptions.AggressiveInlining)]
        static Shift Estimate(ref Trail t, int phase)
        {
            unchecked
            {
                switch (phase)
                {
                    case 0:
                        return new Shift { X = t.E.X + t.D.X - t.B.X, Y = t.E.Y + t.D.Y - t.B.Y };
                    case 1:
                        return new Shift
                        {
                            X = (uint)((int)(t.E.X + t.D.X + t.C.X - t.A.X) / 4),
                            Y = (uint)((int)(t.E.Y + t.D.Y + t.C.Y - t.A.Y) / 4)
                        };
                    case 2:
                        return new Shift { X = 2 * t.E.X, Y = 2 * t.E.Y };
                    case 3:
                        return new Shift
                        {
                            X = t.D.X + (uint)((int)(t.E.X + 2 * t.D.X) / 6),
                            Y = t.D.Y + (uint)((int)(t.E.Y + 2 * t.D.Y) / 6)
                        };
                    case 4:
                        return new Shift { X = 2 * (t.E.X - t.C.X), Y = 2 * (t.E.Y - t.C.Y) };
                    default:
                        return t.A; // TMV3
                }
            }
        }

        internal void WriteFramed(BinaryWriter w, Snapshot previous, Snapshot current) =>
            ViewDelta.WriteFramed(w, previous, current, previous != null, this);

        internal bool Ready => depth == Period;

        internal uint Prepare(Snapshot previous, Snapshot current)
        {
            if (tick != previous.Tick || hash != previous.EntityHash) depth = 0;
            return Capture(previous.Buf, previous.Count, current.Buf, current.Count,
                           Ready ? (int)(current.Tick % Period) : -1);
        }

        // Remap the trails in the same sorted order as the rows. Never keep
        // references to the game's pooled snapshots. A birth or type change
        // has zero history even if another actor formerly occupied this index.
        internal uint Capture(Row[] before, int n, Row[] after, int m, int phase = -1)
        {
            if (next.Length < m) next = new Trail[Math.Min(MaxRows, Math.Max(m, next.Length * 2))];
            Cost raw = default, residual = default, phased = default;
            bool compact = ShortCodes(phase);
            // TMV5 cannot express edits. Even a same-ID type replacement
            // invalidates it, regardless of how few other rows changed.
            bool stable = phase >= 0 && n == m;
            if (stable && waking.Length <= n) waking = new int[next.Length + 1];
            int wakes = 0, activeBits = IndexBits;
            int i = 0;
            for (int j = 0; j < m; j++)
            {
                ref Row row = ref after[j];
                if (i < n && before[i].Id < row.Id)
                {
                    raw.Break();
                    residual.Break();
                    phased.Break();
                    stable = false;
                    do { i++; } while (i < n && before[i].Id < row.Id);
                }
                if (i == n || before[i].Id != row.Id || before[i].Type != row.Type)
                {
                    raw.Break();
                    residual.Break();
                    phased.Break();
                    stable = false;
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
                    // An unchanged row with five zero shifts has the same
                    // copy cost in all three predictors and no active tag.
                    // Clear the output slot: a roster edit may have shifted
                    // a stationary row over another actor's old trail.
                    if (phase >= 0 && (x | y) == 0 && p.Idle)
                    {
                        dest = default;
                        raw.Copy();
                        residual.Copy();
                        phased.Copy();
                        i++;
                        continue;
                    }
                    dest.A = p.B;
                    dest.B = p.C;
                    dest.C = p.D;
                    dest.D = p.E;
                    if (phase >= 0)
                    {
                        raw.Add(x, y);
                        residual.Add(unchecked(x - p.A.X), unchecked(y - p.A.Y));
                        var estimate = Estimate(ref p, phase);
                        uint rx = unchecked(x - estimate.X), ry = unchecked(y - estimate.Y);
                        phased.Add(rx, ry, compact);
                        if (stable)
                        {
                            if ((x | y) != 0 && p.Idle)
                            {
                                waking[wakes++] = j;
                                activeBits += IndexBits;
                            }
                            ActiveTag(Zig(unchecked((int)rx)), Zig(unchecked((int)ry)),
                                      phase, out int prefix, out int width);
                            activeBits += prefix + 2 * width;
                        }
                    }
                }
                dest.E.X = x;
                dest.E.Y = y;
                i++;
            }
            // Keep the established format unless we save at least one whole
            // word after padding. The reader only maintains the trail.
            if (phase < 0) return MotionMagic;
            bool cycle = raw.Size - residual.Size >= 32;
            if (stable && Math.Min(raw.Size, Math.Min(residual.Size, phased.Size)) - activeBits >= 32)
            {
                waking[wakes] = n;
                return ActiveMagic;
            }
            if ((cycle ? residual.Size : raw.Size) - phased.Size >= 32) return PhaseMagic;
            return cycle ? CycleMagic : MotionMagic;
        }

        // The first index precedes the row stream. Each waking row carries
        // the following index before its own residual. Count ends the list.
        // All other idle rows are copied bit for bit without a marker.
        internal void WriteActive(BinaryWriter w, Snapshot previous, Snapshot current)
        {
            Bits bits = default;
            int phase = (int)(current.Tick % Period), wake = 0;
            bits.Put(w, (uint)waking[0], IndexBits);
            for (int i = 0; i < current.Count; i++)
            {
                if (i == waking[wake]) bits.Put(w, (uint)waking[++wake], IndexBits);
                else if (prior[i].Idle) continue;
                Row old = Predict(previous.Buf[i], i, phase);
                ref Row row = ref current.Buf[i];
                uint x = Zig(unchecked((int)(row.X - old.X)));
                uint y = Zig(unchecked((int)(row.Y - old.Y)));
                uint tag = ActiveTag(x, y, phase, out int prefix, out int width);
                if (width == 0) bits.Put(w, tag, prefix);
                else if (prefix + 2 * width <= 32)
                    bits.Put(w, tag | (x << prefix) | (y << (prefix + width)), prefix + 2 * width);
                else
                {
                    bits.Put(w, tag, prefix);
                    bits.Put(w, x, width);
                    bits.Put(w, y, width);
                }
            }
            bits.Finish(w);
        }

        internal void ReadActive(BinaryReader r, Row[] rows, Row[] scratch, int count, int phase)
        {
            Bits bits = default;
            int wake = (int)bits.Get(r, IndexBits);
            Check(wake <= count);
            for (int i = 0; i < count; i++)
            {
                bool idle = prior[i].Idle;
                if (i == wake)
                {
                    Check(idle);
                    wake = (int)bits.Get(r, IndexBits);
                    Check(wake > i && wake <= count);
                }
                else if (idle)
                {
                    scratch[i] = rows[i];
                    continue;
                }
                ReadActivePair(ref bits, r, phase, out uint x, out uint y);
                Check(!idle || (x | y) != 0);
                Row row = Predict(rows[i], i, phase);
                row.X = unchecked(row.X + Unzig(x));
                row.Y = unchecked(row.Y + Unzig(y));
                scratch[i] = row;
            }
            Check(bits.ZeroPadding);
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

        internal Row Predict(Row row, int i, int phase)
        {
            var shift = Estimate(ref prior[i], phase);
            row.X = unchecked(row.X + shift.X);
            row.Y = unchecked(row.Y + shift.Y);
            return row;
        }
    }

    // After zigzag, the inner 3x3 square holds -1..1 and the 5x5 square
    // holds -2..2 on each axis. Zero/zero is already a copy. Reserve tag 0
    // for edits, 1..8 for the inner square, 9..12 plus two bits for the
    // outer ring, and 13 plus four bits for a regular width. 14,15 are invalid.
    const int Wide = 13;

    // TMV5 has no edit or copy prefix. Even phases usually stay inside
    // a 3x3 (phase 0) or 5x5 (phases 2 and 4) square of tiny residuals.
    // The first six pairs use one fewer bit. The last tag escapes to a
    // normal four-bit width. Odd phases use 0..8 for the inner square,
    // 9..14 for widths 2..7, and 15 plus three bits for widths 8..15.
    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    static uint ActiveTag(uint x, uint y, int phase, out int prefix, out int width)
    {
        bool small = ShortCodes(phase);
        uint side = phase == 2 || phase == 4 ? 5u : 3u;
        width = 0;
        if (x < side && y < side)
        {
            uint tag = x + side * y;
            if (!small) { prefix = 4; return tag; }
            int n = phase == 0 ? 3 : 4;
            prefix = tag < 6 ? n : n + 1;
            return tag < (1u << n) ? tag : tag + 6;
        }
        int code = Code(x | y);
        width = MotionWidth(code);
        if (!small)
        {
            prefix = code < 8 ? 4 : 7;
            return code < 8 ? (uint)(code + 7) : 15u | ((uint)(code - 8) << 4);
        }
        int escape = phase == 0 ? 4 : 5;
        prefix = escape + 4;
        return ((uint)(code + 1) << escape) - 1;
    }

    static void ReadActivePair(ref Bits bits, BinaryReader r, int phase, out uint x, out uint y)
    {
        bool small = ShortCodes(phase);
        uint side = phase == 2 || phase == 4 ? 5u : 3u;
        int n = phase == 0 ? 3 : 4;
        uint tag = bits.Get(r, n);
        if (small && tag >= 6 && bits.Get(r, 1) != 0) tag += (1u << n) - 6;
        if (tag < side * side)
        {
            x = tag % side;
            y = tag / side;
            return;
        }
        int code = small ? (int)bits.Get(r, 4) : tag == 15 ? 8 + (int)bits.Get(r, 3) : (int)tag - 7;
        int width = MotionWidth(code);
        x = bits.Get(r, width);
        y = bits.Get(r, width);
        Check((x >= side || y >= side) && Code(x | y) == code);
    }

    static void WriteSmall(ref Bits bits, BinaryWriter w, uint x, uint y)
    {
        if (x <= 2 && y <= 2)
        {
            bits.Put(w, 1u | ((x + 3 * y) << 1), 5);
            return;
        }
        uint index = x >= 3 ? (x - 3) * 5 + y : 10 + (y - 3) * 3 + x;
        bits.Put(w, 1u | ((9 + (index >> 2)) << 1) | ((index & 3) << 5), 7);
    }

    static void WriteMotion(BinaryWriter w, Snapshot previous, Snapshot current, MotionHistory history, uint format)
    {
        Bits bits = default;
        int phase = format == PhaseMagic ? (int)(current.Tick % Period) : -1;
        bool compact = ShortCodes(phase);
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
            if (format != MotionMagic) old = history.Predict(old, source, phase);
            source++;
            uint x = Zig(unchecked((int)(row.X - old.X)));
            uint y = Zig(unchecked((int)(row.Y - old.Y)));
            if ((x | y) == 0) { copies++; continue; }
            bits.Copies(w, copies);
            copies = 0;
            if (compact && x <= 4 && y <= 4)
            {
                WriteSmall(ref bits, w, x, y);
                continue;
            }
            int code = Code(x | y);
            int prefix = compact ? 9 : 5;
            uint tag = compact ? 1u | (Wide << 1) | ((uint)code << 5) : 1u | ((uint)code << 1);
            if (prefix + 2 * code <= 32 && code <= 13)
                bits.Put(w, tag | (x << prefix) | (y << (prefix + code)), prefix + 2 * code);
            else
            {
                int width = MotionWidth(code);
                bits.Put(w, tag, prefix);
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
        // Only copy and move opcodes preserve the previous ID and type at
        // every index. Equal row counts alone cannot prove that property.
        internal bool SameRoster { get; private set; }
        internal ulong EntityHash { get; private set; }
        internal int Count { get; private set; }
        // Apply reads the old Rows and writes exclusively to scratch.
        // One subsequent Apply is safe while a display borrows this array.
        // Release the borrow before starting a second subsequent Apply.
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
                    {
                        Check((length & 3) == 0 && count <= Count + (length - Header) * 8 / 167);
                        if (magic == ActiveMagic) Check(history.Ready && count == Count);
                        else Check(magic == MotionMagic || ((magic == CycleMagic || magic == PhaseMagic) && history.Ready));
                    }
                    else
                        Check(magic == Magic && count <= Count + (length - Header) / 21);
                }

                bool sameRoster = false;
                if (scratch.Length < count)
                    scratch = new Row[Math.Min(MaxRows, Math.Max(count, scratch.Length * 2))];
                if (key)
                    for (int i = 0; i < count; i++) scratch[i] = ReadRow(r);
                else if (magic == ActiveMagic)
                {
                    history.ReadActive(r, Rows, scratch, count, (int)(tick % Period));
                    sameRoster = true;
                }
                else if (motion)
                    sameRoster = ReadMotion(r, count, magic, tick);
                else
                    ReadChanges(r, count);
                Check(r.BaseStream.Position == length && Hash(scratch, count) == expected);

                // Publish only a complete, verified buffer. A corrupt delta
                // leaves both the current frame and its recovery point intact.
                if (motion && !key) history.Capture(Rows, Count, scratch, count);
                history.Commit(tick, expected, key || !motion);
                var old = Rows;
                Rows = scratch;
                scratch = old;
                Tick = tick;
                IsKeyframe = key;
                SameRoster = sameRoster;
                EntityHash = expected;
                Count = count;
            }
            catch (EndOfStreamException e)
            {
                throw new InvalidDataException("Truncated entity view", e);
            }
        }

        bool ReadMotion(BinaryReader r, int count, uint format, long tick)
        {
            bool sameRoster = true;
            int phase = format == PhaseMagic ? (int)(tick % Period) : -1;
            bool compact = ShortCodes(phase), predicted = format != MotionMagic;
            Row Basis(int i) => predicted ? history.Predict(Rows[i], i, phase) : Rows[i];
            Bits bits = default;
            int source = 0, target = 0;
            while (source < Count || target < count)
            {
                if (bits.Get(r, 1) == 0)
                {
                    Check(source < Count && target < count);
                    scratch[target++] = Basis(source++);
                    continue;
                }
                int code = (int)bits.Get(r, 4);
                if (code != 0)
                {
                    Check(source < Count && target < count);
                    uint x, y;
                    if (compact && code < Wide)
                    {
                        if (code <= 8)
                        {
                            x = (uint)code % 3;
                            y = (uint)code / 3;
                        }
                        else
                        {
                            uint index = (uint)(code - 9) * 4 + bits.Get(r, 2);
                            x = index < 10 ? 3 + index / 5 : (index - 10) % 3;
                            y = index < 10 ? index % 5 : 3 + (index - 10) / 3;
                        }
                    }
                    else
                    {
                        if (compact)
                        {
                            Check(code == Wide);
                            code = (int)bits.Get(r, 4);
                            Check(code >= 3);
                        }
                        int width = MotionWidth(code);
                        x = bits.Get(r, width);
                        y = bits.Get(r, width);
                        Check(Code(x | y) == code && (!compact || x > 4 || y > 4));
                    }
                    var row = Basis(source++);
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
                        if (predicted)
                            for (int k = 0; k < n; k++) scratch[target + k] = Basis(source + k);
                        else Array.Copy(Rows, source, scratch, target, n);
                        source += n;
                        target += n;
                        break;
                    case 1:
                        Check(source < Count);
                        sameRoster = false;
                        source++;
                        break;
                    case 2:
                        Check(target < count);
                        sameRoster = false;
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
            return sameRoster;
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
