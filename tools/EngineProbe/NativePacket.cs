using System;
using System.Collections.Generic;
using System.IO;
using TABMP.Net;

namespace TABMP.MP;

// Optional suffix on a complete authority frame only. Echoes, heartbeats and
// the end marker remain standalone messages. One immutable packet is shared
// by every seat. The transport can split it at any byte, including mid-tag.
internal static class NativePacket
{
    internal const int MaxPacketBytes = 1024 * 1024;
    internal const int MaxCheckpointBytes = 8 * MaxPacketBytes;
    internal const int MaxStartBytes = MaxCheckpointBytes + MaxStandard + Suffix;
    internal const int HistoryBytes = 16 * MaxPacketBytes;
    // Leave space for controls in the resume ring, including a final marker.
    internal const int WindowBytes = HistoryBytes - MaxPacketBytes;
    const int EmptyFrame = 18; // tick, hash, ushort order count
    // Reuse the budget for six maximum-sized orders. Each order includes
    // 19 bytes of header in the prefix and one receipt in the world suffix.
    internal const int OrderLimit = 16;
    internal const int SelectionLimit = 4096;
    internal const uint BonusSlot = 0x31534E42, GarrisonSlot = 0x31524147, MercenarySlot = 0x3143524D; // BNS1, GAR1, MRC1
    internal const int SlotBytes = 12;
    internal const int HudBytes = 69;
    internal const int OrderOverhead = 20;
    internal const int OrderBytes = 6 * (OrderOverhead + HudBytes + 8 * SelectionLimit + SlotBytes);
    internal const int MaxStandard = EmptyFrame + 12 + 368 + OrderBytes - 6;
    const int Suffix = 8; // version + 20-bit length, CRC-32
    const uint Tag = 0x4E400000, LengthMask = MaxPacketBytes - 1;
    const uint StartTag = 0x4F000000, StartMask = 0x00FFFFFF;
    static readonly uint[] Table = MakeTable();

    static bool ValidSlot(uint tag, ulong id, int selected) =>
        id != 0 && (tag == BonusSlot || (tag == GarrisonSlot || tag == MercenarySlot) && selected == 1);

    // Existing snapshots end with Flag and Extra. Only native HUD execution
    // can add a slot identity between them. Never move the feedback bit
    // away from the final word read by SeatConnection.
    internal static bool ValidHudPayload(byte[] data, int limit, bool allowSlot, out int selected)
    {
        selected = 0;
        if (data == null || data.Length < HudBytes) return false;
        using var b = new BinaryReader(new MemoryStream(data));
        selected = b.ReadInt32();
        if (selected < 0 || selected > limit) return false;
        int extra = data.Length - (HudBytes + selected * 8);
        if (extra != 0 && (!allowSlot || extra != SlotBytes)) return false;
        b.BaseStream.Position += selected * 8 + 8;
        for (int i = 0; i < 8; i++)
        {
            if (i == 2) b.BaseStream.Position += 20; // cell, command and target id
            float v = b.ReadSingle();
            if (float.IsNaN(v) || Math.Abs(v) > 1000000) return false;
        }
        if (b.ReadByte() > 1 || extra != 0 && !ValidSlot(b.ReadUInt32(), b.ReadUInt64(), selected)) return false;
        return (b.ReadInt32() & ~0x107) == 0;
    }

    internal static byte[] WithSlot(byte[] data, uint tag, ulong id)
    {
        if (!ValidHudPayload(data, SelectionLimit, false, out int selected) || !ValidSlot(tag, id, selected))
            throw new InvalidDataException("Invalid native HUD slot");
        var bound = new byte[data.Length + SlotBytes];
        using var writer = new BinaryWriter(new MemoryStream(bound));
        int end = data.Length - sizeof(int);
        writer.Write(data, 0, end);
        writer.Write(tag);
        writer.Write(id);
        writer.Write(data, end, sizeof(int));
        return bound;
    }

    static uint[] MakeTable()
    {
        var table = new uint[256];
        for (uint i = 0; i < table.Length; i++)
        {
            uint crc = i;
            for (int bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 0 ? 0 : 0xEDB88320u);
            table[i] = crc;
        }
        return table;
    }

    static uint Feed(uint crc, byte[] data, int start = 0)
    {
        var table = Table;
        for (int i = start; i < data.Length; i++)
            crc = table[(crc ^ data[i]) & 255] ^ (crc >> 8);
        return crc;
    }

    static uint Feed(uint crc, ulong value, int bytes)
    {
        for (int i = 0; i < bytes; i++, value >>= 8)
            crc = Table[(crc ^ (uint)value) & 255] ^ (crc >> 8);
        return crc;
    }

    // CRC protects against corruption and a suffix paired with the wrong
    // tick, hash, order or offer. Authentication stays with the room transport.
    static uint Checksum(uint prefix, uint tag, byte[] payload, int start = 0) =>
        ~Feed(Feed(prefix, tag, 4), payload, start);

    internal static byte[] Append(byte[] standard, long tick, ulong authorityHash, byte[] payload,
                                  bool checkpoint = false) =>
        Append(standard, tick, authorityHash, payload, payload?.Length ?? 0, null, checkpoint);

    // Only this final, exact-sized array may enter a send or resume queue.
    // The publisher can reset its scratch stream as soon as Append returns.
    internal static byte[] Append(byte[] standard, long tick, ulong authorityHash, byte[] payload,
                                  int used, byte[] receipts, bool checkpoint = false)
    {
        int tail = receipts?.Length ?? 0;
        if (standard == null || standard.Length < EmptyFrame || standard.Length > MaxStandard ||
            payload == null || used < 0 || used > payload.Length || used > (tick == 0 || checkpoint
                ? MaxCheckpointBytes : MaxPacketBytes - standard.Length - Suffix) - tail)
            throw new InvalidDataException("原生状态帧大小超出限制。");
        // Complete() optionally prefixes the frame with a single mayor offer.
        int start = BitConverter.ToInt64(standard, 0) < 0 ? 12 + BitConverter.ToInt32(standard, 8) : 0;
        if (tick < 0 || start < 0 || start > standard.Length - EmptyFrame ||
            BitConverter.ToInt64(standard, start) != tick || BitConverter.ToUInt64(standard, start + 8) != authorityHash)
            throw new InvalidDataException("原生状态帧与主机帧号或校验值不一致。");
        // Retain the existing small-frame layout, even on the first tick.
        int offset = standard.Length + Suffix;
        int size = used + tail;
        bool large = offset + size > MaxPacketBytes;
        uint tag = (large ? StartTag : Tag) | (uint)size;
        var packet = new byte[offset + size];
        Buffer.BlockCopy(standard, 0, packet, 0, standard.Length);
        Buffer.BlockCopy(payload, 0, packet, offset, used);
        if (tail > 0) Buffer.BlockCopy(receipts, 0, packet, offset + used, tail);
        uint checksum = Checksum(Feed(uint.MaxValue, standard), tag, packet, offset);
        for (int i = 0; i < 4; i++)
        {
            packet[standard.Length + i] = (byte)(tag >> (8 * i));
            packet[standard.Length + 4 + i] = (byte)(checksum >> (8 * i));
        }
        return packet;
    }

    internal static byte[] Read(BinaryReader reader, long tick, ulong hash, List<NetCommand> orders, byte[] offer,
                                bool checkpoint = false) =>
        Read(reader, tick, hash, orders, offer, out _, checkpoint);

    internal static byte[] Read(BinaryReader reader, long tick, ulong hash, List<NetCommand> orders, byte[] offer,
                                out int wireBytes, bool checkpoint = false)
    {
        uint tag = reader.ReadUInt32();
        bool large = (tag & ~StartMask) == StartTag;
        int count = (int)(tag & (large ? StartMask : LengthMask));
        if (large ? tick != 0 && !checkpoint : (tag & ~LengthMask) != Tag)
            throw new InvalidDataException("原生状态帧格式不匹配，请确认双方使用同一房间模式。");
        uint expected = reader.ReadUInt32();
        // The common order-free frame needs no scratch buffer. For orders,
        // use the same canonical serialization as the authority.
        int size = EmptyFrame;
        uint crc;
        if (orders.Count == 0 && offer == null)
            crc = Feed(Feed(Feed(uint.MaxValue, (ulong)tick, 8), hash, 8), 0, 2);
        else
        {
            byte[] standard = AuthorityWire.Complete(tick, hash, orders, offer);
            size = standard.Length;
            crc = Feed(uint.MaxValue, standard);
        }
        if (size > MaxStandard || (large ? count > MaxCheckpointBytes || count <= MaxPacketBytes - Suffix - size
                                        : count > MaxPacketBytes - Suffix - size))
            throw new InvalidDataException("原生状态帧大小超出限制。");
        byte[] payload = reader.ReadBytes(count);
        if (payload.Length != count) throw new EndOfStreamException("原生状态帧未接收完整。");
        if (Checksum(crc, tag, payload) != expected)
            throw new InvalidDataException("原生状态帧校验失败。");
        wireBytes = size + Suffix + count;
        return payload;
    }
}
