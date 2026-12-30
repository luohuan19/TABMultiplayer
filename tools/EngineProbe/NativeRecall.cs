using System;
using System.Globalization;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace TABMP.MP;

// Shared by the launcher and its private game process. The only durable
// credential is the seat-specific return key, sealed to this Windows user.
// The public room's pinned endpoint and gateway pass are sealed with it.
internal sealed class NativeRecall
{
    const int MiB = 1024 * 1024;
    const int MaxRecord = 4096;
    const string Stage = "entry.bin", Last = "last.bin";
    static readonly byte[] Context = Encoding.ASCII.GetBytes("TABMP/native-return/v1");
    static readonly string[] Files = { "header.txt", "session.zxsav", "session.zxcheck", "start.bin", "grid.bin" };
    static NativeRecall current;
    internal static bool IsReturn => current != null && current.parent != Guid.Empty;
    internal static bool Embedded { get; set; }
    internal static bool Enabled => Embedded || Environment.GetEnvironmentVariable("TABMP_NATIVE_ROOM") != "0";

    Guid module, generation, parent, host;
    byte[] digests;
    internal byte[] Ticket { get; private set; }
    internal byte[] Gateway { get; private set; }
    internal IPAddress Address { get; private set; }
    internal int Port { get; private set; }
    internal string Tunnel { get; private set; }

    static void Check(bool valid)
    {
        if (!valid) throw new InvalidDataException("上局回席资料不完整或已失效。");
    }

    static string DirectoryPath(string path, bool create = false)
    {
        if (create && !Directory.Exists(path)) Directory.CreateDirectory(path);
        Check((File.GetAttributes(path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) ==
              FileAttributes.Directory);
        return path;
    }

    static string Root()
    {
        string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        Check(!string.IsNullOrEmpty(local) && Path.IsPathRooted(local));
        return DirectoryPath(Path.Combine(DirectoryPath(local), "TABMP"));
    }

    static string Vault(bool create = false) => DirectoryPath(Path.Combine(Root(), "return-v4"), create);

    static string Start(Guid id)
    {
        Check(id != Guid.Empty);
        string probes = DirectoryPath(Path.Combine(Root(), "probe"));
        string run = DirectoryPath(Path.Combine(probes, id.ToString("N")));
        return DirectoryPath(Path.Combine(run, "start"));
    }

    static Guid DirectoryId(string directory)
    {
        var start = new DirectoryInfo(directory);
        Check(Guid.TryParseExact(start.Parent?.Name, "N", out Guid id) &&
              string.Equals(start.FullName.TrimEnd(Path.DirectorySeparatorChar), Start(id),
                            StringComparison.OrdinalIgnoreCase));
        return id;
    }

    static FileStream Open(string file, int max)
    {
        Check((File.GetAttributes(file) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) == 0);
        var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read);
        if (stream.Length > 0 && stream.Length <= max) return stream;
        stream.Dispose();
        throw new InvalidDataException("上局回席文件大小异常。");
    }

    // Copy from the same fixed names and handles that were checked. Do not
    // accept paths from a cache record or follow a junction to another run.
    static byte[] Snapshot(string source, string destination = null)
    {
        using var sha = SHA256.Create();
        var result = new byte[Files.Length * 32];
        long size = 0;
        for (int i = 0; i < Files.Length; i++)
        {
            string name = Files[i];
            using var input = Open(Path.Combine(source, name), i == 0 ? MiB : 128 * MiB);
            Check((size += input.Length) <= 256L * MiB);
            if (destination != null)
            {
                using var output = new FileStream(Path.Combine(destination, name), FileMode.CreateNew, FileAccess.Write);
                using var copy = new CryptoStream(output, sha, CryptoStreamMode.Write);
                input.CopyTo(copy);
                copy.FlushFinalBlock();
                Buffer.BlockCopy(sha.Hash, 0, result, i * 32, 32);
                sha.Initialize();
            }
            else Buffer.BlockCopy(sha.ComputeHash(input), 0, result, i * 32, 32);
        }
        return result;
    }

    static byte[] Bytes(BinaryReader input, int count)
    {
        byte[] bytes = input.ReadBytes(count);
        Check(bytes.Length == count);
        return bytes;
    }

    // V1 endpoints occupied at most 160 bytes. A reserved length marker
    // allows a second pinned route without changing single-route records.
    const byte ExtendedGateway = 255;

    byte[] Seal(bool entry)
    {
        using var data = new MemoryStream();
        using var w = new BinaryWriter(data);
        w.Write(entry);
        w.Write(module.ToByteArray());
        w.Write(generation.ToByteArray());
        w.Write(parent.ToByteArray());
        w.Write(host.ToByteArray());
        w.Write(Address.GetAddressBytes());
        w.Write(Port);
        foreach (byte[] field in new[] { Encoding.ASCII.GetBytes(Tunnel ?? ""), Ticket })
        {
            w.Write(checked((byte)field.Length));
            w.Write(field);
        }
        int length = Gateway?.Length ?? 0;
        Check(length <= PublicRoom.MaxBytes);
        if (length < ExtendedGateway) w.Write((byte)length);
        else
        {
            w.Write(ExtendedGateway);
            w.Write((ushort)length);
        }
        if (length > 0) w.Write(Gateway);
        w.Write(digests);
        byte[] plain = data.ToArray();
        try { return ProtectedData.Protect(plain, Context, DataProtectionScope.CurrentUser); }
        finally { Array.Clear(plain, 0, plain.Length); }
    }

    static NativeRecall Read(string file, bool entry)
    {
        using var stream = new BinaryReader(Open(file, MaxRecord));
        byte[] cipher = Bytes(stream, (int)stream.BaseStream.Length);
        byte[] plain = ProtectedData.Unprotect(cipher, Context, DataProtectionScope.CurrentUser);
        try
        {
            using var r = new BinaryReader(new MemoryStream(plain, false));
            Check(r.ReadBoolean() == entry);
            var record = new NativeRecall {
                module = new Guid(Bytes(r, 16)), generation = new Guid(Bytes(r, 16)),
                parent = new Guid(Bytes(r, 16)), host = new Guid(Bytes(r, 16)),
                Address = new IPAddress(Bytes(r, 4)), Port = r.ReadInt32()
            };
            byte[] alias = Bytes(r, r.ReadByte());
            record.Ticket = Bytes(r, r.ReadByte());
            int length = r.ReadByte();
            if (length == ExtendedGateway)
            {
                length = r.ReadUInt16();
                Check(length >= ExtendedGateway && length <= PublicRoom.MaxBytes);
            }
            byte[] gateway = Bytes(r, length);
            record.digests = Bytes(r, Files.Length * 32);
            Check(r.BaseStream.Position == r.BaseStream.Length && record.generation != Guid.Empty &&
                  record.module != Guid.Empty && record.Ticket.Length > 0 && record.Ticket.Length <= 128 &&
                  record.Port >= 1 && record.Port <= 65535 && alias.Length <= 63);
            if (alias.Length != 0) record.Tunnel = Encoding.ASCII.GetString(alias);
            if (gateway.Length != 0)
            {
                PublicRoom endpoint = PublicRoom.Parse(gateway);
                Check(record.Address.Equals(endpoint.Address) && record.Port == endpoint.Port && alias.Length == 0);
                record.Gateway = gateway;
            }
            else Check(RoomProbe.Allowed(record.Address) && (alias.Length == 0 || record.Address.Equals(IPAddress.Loopback)));
            return record;
        }
        finally { Array.Clear(plain, 0, plain.Length); }
    }

    static void Save(string file, byte[] bytes)
    {
        Check(bytes.Length > 0 && bytes.Length <= MaxRecord);
        using var output = new FileStream(file, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        output.Write(bytes, 0, bytes.Length);
        output.Flush(true);
    }

    internal static bool Available
    {
        get
        {
            if (!Enabled) return false;
            try { return File.Exists(Path.Combine(Vault(), Last)); }
            catch (Exception) { return false; }
        }
    }

    internal static NativeRecall LastGame(Guid module, string hostId = null)
    {
        try
        {
            var record = Read(Path.Combine(Vault(), Last), false);
            Check(record.module == module);
            if (!string.IsNullOrEmpty(hostId))
                Check(record.host != Guid.Empty && hostId == record.host.ToString("N"));
            string start = Start(record.generation);
            // A clean finish can race the update lock or a launcher exit.
            // Never offer a completed run, or one whose start files are gone.
            Check(!File.Exists(Path.Combine(start, "verified.txt")));
            string departure = Path.Combine(start, "left.txt");
            if (File.Exists(departure))
            {
                using var input = new BinaryReader(Open(departure, 8));
                Check(Encoding.ASCII.GetString(input.ReadBytes(8)) == "kept");
            }
            long size = 0;
            for (int i = 0; i < Files.Length; ++i)
            {
                using var input = Open(Path.Combine(start, Files[i]), i == 0 ? MiB : 128 * MiB);
                Check((size += input.Length) <= 256L * MiB);
            }
            return record;
        }
        catch (Exception)
        {
            throw new InvalidDataException("没有与此房间、Windows 用户和 Mod 版本匹配的回席资料。请确认上局仍在运行。");
        }
    }

    // A failed attempt may have left the previous successful room intact.
    // Only suggest a retry of that attempt when it owns the retained entry.
    internal static bool AvailableFor(Guid module, string hostId, string attempt = null)
    {
        if (!Available) return false;
        try
        {
            var record = LastGame(module, hostId);
            return attempt == null || string.Equals(Path.GetFullPath(Path.Combine(attempt, "start")),
                Start(record.generation), StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception) { return false; }
    }

    internal void Restore(string destination)
    {
        Check(DirectoryId(destination) != generation);
        byte[] actual = Snapshot(Start(generation), destination);
        for (int i = 0; i < actual.Length; i++)
            if (actual[i] != digests[i]) throw new InvalidDataException("上局开局文件已改变，无法安全回席。");
    }

    // The launch handoff is separately sealed and deleted as soon as the
    // game reads it. A failed launch cannot replace the last usable seat.
    internal static bool StageGame(string start, Guid module, byte[] ticket, byte[] gateway,
        IPAddress address, int port, string tunnel, string hostId, NativeRecall previous)
    {
        try
        {
            var record = new NativeRecall {
                module = module, generation = DirectoryId(start), parent = previous?.generation ?? Guid.Empty,
                host = previous?.host ?? (Guid.TryParseExact(hostId, "N", out Guid id) ? id : Guid.Empty),
                Ticket = ticket, Gateway = gateway, Address = address, Port = port, Tunnel = tunnel,
                digests = previous?.digests ?? Snapshot(start)
            };
            Save(Path.Combine(start, Stage), record.Seal(true));
            return true;
        }
        catch (Exception) { return false; }
    }

    internal static NativeRecall Acquire(string start)
    {
        if (Environment.GetEnvironmentVariable("TABMP_RECALL_STAGE") != "1") return null;
        Guid id = DirectoryId(start);
        string file = Path.Combine(start, Stage);
        var record = Read(file, true);
        Check(record.module == typeof(NativeRecall).Module.ModuleVersionId && record.generation == id);
        File.Delete(file);
        current = record;
        return record;
    }

    internal static void Discard(string start)
    {
        try { File.Delete(Path.Combine(Start(DirectoryId(start)), Stage)); }
        catch (Exception) { }
    }

    // Serialize the compare-and-replace with completion of any older game.
    // A late exit must never delete the new generation's credential.
    static bool Update(string start, Guid key, bool remove)
    {
        try
        {
            var record = current;
            if (record == null || record.generation != DirectoryId(start)) return false;
            string vault = Vault(true), file = Path.Combine(vault, Last);
            using var guard = new FileStream(Path.Combine(vault, "update.lock"), FileMode.OpenOrCreate,
                                             FileAccess.ReadWrite, FileShare.None);
            if (remove || IsReturn)
            {
                var prior = Read(file, false);
                if (prior.generation != (remove ? record.generation : record.parent)) return false;
            }
            if (remove) { File.Delete(file); current = null; return true; }
            if (!IsReturn)
            {
                Check(key != Guid.Empty);
                string[] fields = Encoding.ASCII.GetString(record.Ticket).Split('\n');
                Check(fields.Length == 7 && fields[0] == "TABMP-SEAT-1");
                fields[5] = key.ToString("D");
                record.Ticket = Encoding.ASCII.GetBytes(string.Join("\n", fields));
            }
            string temp = Path.Combine(vault, record.generation.ToString("N") + ".new");
            try
            {
                Save(temp, record.Seal(false));
                if (File.Exists(file)) File.Replace(temp, file, null);
                else File.Move(temp, file);
            }
            finally { File.Delete(temp); }
            return true;
        }
        catch (Exception) { return false; }
    }

    internal static bool Remember(string start, Guid key) => !IsReturn && Update(start, key, false);
    internal static bool Confirm(string start) => IsReturn && Update(start, Guid.Empty, false);
    internal static bool Complete(string start) => Update(start, Guid.Empty, true);
}
