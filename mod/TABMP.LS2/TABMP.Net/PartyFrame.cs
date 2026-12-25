using System;
using System.Collections.Generic;
using System.IO;

namespace TABMP.Net;

/// <summary>Protocol 10 frames sent every tick. Construct once, then share read-only across recipients.</summary>
internal static class PartyFrame
{
	// BinaryWriter is little-endian. The two fixed-size frames fit in a one-byte length.
	private static void Put64(byte[] frame, int offset, ulong value)
	{
		for (int i = 0; i < 8; i++)
		{
			frame[offset + i] = unchecked((byte)value);
			value >>= 8;
		}
	}

	internal static byte[] Checksum(long tick, ulong hash)
	{
		var frame = new byte[21];
		frame[0] = 17;
		frame[4] = (byte)MsgType.Checksum;
		Put64(frame, 5, unchecked((ulong)tick));
		Put64(frame, 13, hash);
		return frame;
	}

	internal static byte[] Input(int slot, long tick, List<NetCommand> commands)
	{
		if (commands.Count == 0)
		{
			var frame = new byte[16];
			frame[0] = 12;
			frame[4] = (byte)MsgType.InputN;
			frame[5] = (byte)slot;
			Put64(frame, 6, unchecked((ulong)tick));
			// The last two bytes already hold the zero command count.
			return frame;
		}
		using var stream = new MemoryStream();
		using var writer = new BinaryWriter(stream);
		writer.Write(0);
		writer.Write((byte)MsgType.InputN);
		writer.Write((byte)slot);
		writer.Write(tick);
		NetCommand.WriteList(writer, commands);
		int length = checked((int)stream.Length - 4);
		stream.Position = 0;
		writer.Write(length);
		writer.Flush();
		return stream.ToArray();
	}

	// Peer has already removed the length and type. Only the exact empty input
	// skips the reader. Every real command still goes through NetCommand.Read.
	internal static List<NetCommand> ReadInput(byte[] payload, out int slot, out long tick)
	{
		if (BitConverter.IsLittleEndian && payload.Length == 11 && payload[9] == 0 && payload[10] == 0)
		{
			slot = payload[0];
			tick = BitConverter.ToInt64(payload, 1);
			return new List<NetCommand>();
		}
		using var reader = new BinaryReader(new MemoryStream(payload));
		slot = reader.ReadByte();
		tick = reader.ReadInt64();
		return NetCommand.ReadList(reader);
	}
}
