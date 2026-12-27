using System;
using System.Globalization;
using System.IO;
using System.Reflection;
using System.Security.Cryptography;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Class52 builds the energy coverage from the local terrain during scene
// initialization, before GridSync restores the room's resource map. Preserve
// the actual overlap counts and change counter sampled with StateSync's
// building and transferer fields. Re-running the sweep would call game code.
internal sealed class NativePower
{
    internal const string Key = "nativepower", Version = "NPG1";
    const uint Magic = 0x3147504e;
    const int MaxCells = 1024 * 1024, MaxStart = 128 * 1024 * 1024;
    const int Header = 32, ChecksumSize = 32;

    // Cloud generation, the final load of a converted save, and offline
    // reference recordings share Session.BeginRecording. The conversion pass
    // only renames the save pair and has no room baseline of its own.
    internal static bool Capturing =>
        Environment.GetEnvironmentVariable("TABMP_ENGINE_PROBE") == "headless-record" &&
        Environment.GetEnvironmentVariable("TABMP_CLOUD_IMPORT") != "convert";

    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException("Native power: " + message);
    }

    // Resolve game members only for a marked start. Older recordings and
    // ordinary LAN rooms need no support for this layout.
    static class Fields
    {
        internal static readonly FieldInfo System = G.F("Class52::class52_0"),
            Power = G.F("Class52::uint_0"), Revision = G.F("Class52::uint_1");

        static Fields()
        {
            var type = G.T("Class52");
            Check(BitConverter.IsLittleEndian && System?.DeclaringType == type && System.IsStatic &&
                  System.FieldType == type && Power?.DeclaringType == type && !Power.IsStatic &&
                  Power.FieldType == typeof(uint[,]) && Revision?.DeclaringType == type &&
                  !Revision.IsStatic && !Revision.IsInitOnly && Revision.FieldType == typeof(uint),
                  "unsupported game layout");
        }
    }

    readonly object system;
    readonly uint[,] cells;
    readonly byte[] image;

    NativePower()
    {
        system = Fields.System.GetValue(null);
        Check(system != null, "missing energy system");
        cells = (uint[,])Fields.Power.GetValue(system);
        Check(cells != null && cells.GetLowerBound(0) == 0 && cells.GetLowerBound(1) == 0 &&
            cells.LongLength > 0 && cells.LongLength <= MaxCells, "invalid energy grid");
        image = new byte[Header + cells.Length * sizeof(uint)];
    }

    void ValidateCounts()
    {
        for (int i = Header; i < image.Length; i += sizeof(uint))
            Check(BitConverter.ToUInt32(image, i) <= MaxCells, "invalid coverage count");
    }

    // The suffix is fixed size for a given map. The outer seat ZIP already
    // compresses sparse cells. No lengths or managed types come from the data.
    internal static void Write(BinaryWriter writer, ulong seed)
    {
        var snapshot = new NativePower();
        var bytes = snapshot.image;
        Check(writer.BaseStream.Position <= MaxStart - bytes.Length - ChecksumSize, "start too large");
        using (var header = new BinaryWriter(new MemoryStream(bytes, true)))
        {
            header.Write(Magic);
            header.Write(snapshot.cells.GetLength(0));
            header.Write(snapshot.cells.GetLength(1));
            header.Write((uint)Fields.Revision.GetValue(snapshot.system));
            header.Write(seed);
            header.Write(GridSync.ResourceHash());
        }
        Buffer.BlockCopy(snapshot.cells, 0, bytes, Header, bytes.Length - Header);
        snapshot.ValidateCounts();
        using var sha = SHA256.Create();
        byte[] digest = sha.ComputeHash(bytes);
        writer.Write(bytes);
        writer.Write(digest);
    }

    // A missing suffix is legal only for a legacy, unmarked start. Staging
    // is private to this load. Never publish partially read or unverified cells.
    internal static NativePower Read(BinaryReader reader, string version, string seed)
    {
        var stream = reader.BaseStream;
        long remaining = stream.Length - stream.Position;
        if (version == null && remaining == 0) return null;
        Check(version == Version && stream.Length <= MaxStart, "missing or unsupported version");
        var snapshot = new NativePower();
        var bytes = snapshot.image;
        Check(remaining == bytes.Length + ChecksumSize, "incorrect snapshot length");
        for (int offset = 0; offset < bytes.Length;)
        {
            int read = reader.Read(bytes, offset, bytes.Length - offset);
            Check(read > 0, "truncated grid");
            offset += read;
        }
        using var sha = SHA256.Create();
        byte[] expected = sha.ComputeHash(bytes);
        byte[] stored = reader.ReadBytes(ChecksumSize);
        Check(stored.Length == expected.Length && stream.Position == stream.Length, "truncated checksum");
        for (int i = 0; i < expected.Length; i++)
            Check(expected[i] == stored[i], "snapshot checksum mismatch");
        Check(BitConverter.ToUInt32(bytes, 0) == Magic &&
              BitConverter.ToInt32(bytes, 4) == snapshot.cells.GetLength(0) &&
              BitConverter.ToInt32(bytes, 8) == snapshot.cells.GetLength(1), "incompatible dimensions or magic");
        Check(ulong.TryParse(seed, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out ulong id) &&
              BitConverter.ToUInt64(bytes, 16) == id, "wrong session seed");
        snapshot.ValidateCounts();
        return snapshot;
    }

    // GridSync has now applied grid.bin. Keep Class52's original array so
    // the existing pathfinder still sees it. No callback or preview update.
    internal void Restore()
    {
        Check(GridSync.ResourcesFrozen && GridSync.ResourceHash() == BitConverter.ToUInt64(image, 24),
            "wrong resource map");
        Check(ReferenceEquals(system, Fields.System.GetValue(null)) &&
              ReferenceEquals(cells, Fields.Power.GetValue(system)), "energy grid replaced during load");
        uint revision = BitConverter.ToUInt32(image, 12);
        Fields.Revision.SetValue(system, revision);
        Buffer.BlockCopy(image, Header, cells, 0, image.Length - Header);
        Log.Info($"NATIVE POWER restored size={cells.GetLength(0)}x{cells.GetLength(1)} revision={revision}");
    }
}
