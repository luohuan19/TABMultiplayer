using System;
using System.IO;
using Row = TABMP.Sim.Checksum.Row;
using Snapshot = TABMP.Sim.Checksum.Snapshot;

namespace TABMP.MP;

// Offline display data only. The entity hash deliberately excludes globals,
// physics and ownership. It must never substitute for a seat's simulation ACK.
internal static class ViewDelta
{
    const uint Magic = 0x31564d54; // TMV1, little endian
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
        Check(current != null && current.Tick >= 0 && Hash(current.Buf, current.Count) == current.EntityHash);
        if (previous != null)
            Check(previous.Tick >= 0 && previous.Tick == current.Tick - 1 &&
                  Hash(previous.Buf, previous.Count) == previous.EntityHash);

        using var data = new MemoryStream(previous == null ? Header + current.Count * 20 : 1024);
        using var w = new BinaryWriter(data);
        w.Write(Magic);
        w.Write(current.Tick);
        w.Write(previous?.Tick ?? -1L);
        w.Write(previous?.EntityHash ?? 0UL);
        w.Write(current.EntityHash);
        w.Write(current.Count);
        if (previous == null)
        {
            for (int i = 0; i < current.Count; i++) WriteRow(w, current.Buf[i]);
        }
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
        Check(data.Length <= MaxBytes);
        return data.ToArray();
    }

    internal sealed class Reader
    {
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

        internal void Apply(byte[] packet)
        {
            Check(packet != null && packet.Length >= Header && packet.Length <= MaxBytes);
            try
            {
                using var r = new BinaryReader(new MemoryStream(packet, false));
                Check(r.ReadUInt32() == Magic);
                long tick = r.ReadInt64(), previous = r.ReadInt64();
                ulong basis = r.ReadUInt64(), expected = r.ReadUInt64();
                int count = r.ReadInt32();
                bool key = previous == -1;
                Check(tick > Tick && count >= 0 && count <= MaxRows);
                if (key) Check(basis == 0 && packet.Length == Header + 20 * count);
                else Check(Tick >= 0 && previous == Tick && previous == tick - 1 && basis == EntityHash &&
                           count <= Count + (packet.Length - Header) / 21);

                if (scratch.Length < count)
                    scratch = new Row[Math.Min(MaxRows, Math.Max(count, scratch.Length * 2))];
                if (key)
                    for (int i = 0; i < count; i++) scratch[i] = ReadRow(r);
                else
                    ReadChanges(r, count);
                Check(r.BaseStream.Position == packet.Length && Hash(scratch, count) == expected);

                // Publish only a complete, verified buffer. A corrupt delta
                // leaves both the current frame and its recovery point intact.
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
