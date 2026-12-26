using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using TABMP.Net;

namespace TABMP.MP;

// Private, loopback-only test protocol. One process owns the clock. A client
// supplies neither a player id nor a target tick, global sequence or world.
internal static class AuthorityWire
{
    internal const int MaxPlayers = 6;
    internal const int Window = 180;
    internal const int PendingLimit = 16;
    internal const int LobbyMs = 180000;
    const int Magic = 0x02424154; // TAB, experiment 2
    const byte Input = 1, Verified = 2;

    internal static void Configure(TcpClient socket)
    {
        socket.NoDelay = true;
        socket.ReceiveTimeout = socket.SendTimeout = 10000;
    }

    internal static void Join(TcpClient socket, Guid ticket, ulong seed, byte[] start, long ticks)
    {
        if (start.Length != 32) throw new InvalidDataException("Invalid starting world digest");
        var w = new BinaryWriter(socket.GetStream());
        w.Write(Magic);
        w.Write(ticket.ToByteArray());
        w.Write(seed);
        w.Write(start);
        w.Write(ticks);
    }

    internal static int Identify(TcpClient socket, Guid[] tickets, ulong seed, byte[] start, long ticks)
    {
        var r = new BinaryReader(socket.GetStream());
        if (r.ReadInt32() != Magic) throw new InvalidDataException("Unknown protocol");
        int seat = Array.IndexOf(tickets, new Guid(Exact(r, 16)));
        if (seat < 0 || r.ReadUInt64() != seed || !Exact(r, 32).SequenceEqual(start) || r.ReadInt64() != ticks)
            throw new InvalidDataException("Seat or starting world differs");
        return seat;
    }

    static byte[] Exact(BinaryReader r, int count)
    {
        var bytes = r.ReadBytes(count);
        if (bytes.Length != count) throw new EndOfStreamException();
        return bytes;
    }

    // The desktop client checks the same limits before it assigns a request ID.
    static bool HudSize(CmdKind kind, int size) =>
        (kind == CmdKind.HudExecute || kind == CmdKind.HudRightClick)
        && size >= 69 && size <= 69 + 128 * 8;

    static byte[] ReadHud(BinaryReader r, ushort kind)
    {
        int size = r.ReadInt32();
        if (!HudSize((CmdKind)kind, size)) throw new InvalidDataException("Unsupported HUD request");
        byte[] data = Exact(r, size);
        if (!ValidHud((CmdKind)kind, data)) throw new InvalidDataException("Invalid HUD request");
        return data;
    }

    internal static bool ValidHud(CmdKind kind, byte[] data)
    {
        if (data == null || !HudSize(kind, data.Length)) return false;
        using var b = new BinaryReader(new MemoryStream(data));
        int selected = b.ReadInt32();
        if (selected < 0 || selected > 128 || data.Length != 69 + selected * 8) return false;
        b.BaseStream.Position += selected * 8 + 8;
        for (int i = 0; i < 8; i++)
        {
            if (i == 2) b.BaseStream.Position += 20; // cell, command and target id
            float v = b.ReadSingle();
            if (float.IsNaN(v) || Math.Abs(v) > 1000000) return false;
        }
        return b.ReadByte() <= 1 && (b.ReadInt32() & ~0x107) == 0;
    }

    internal static void Submit(BinaryWriter w, uint request, CmdKind kind, byte[] data)
    {
        w.Write(Input);
        w.Write(request);
        w.Write((ushort)kind);
        w.Write(data.Length);
        w.Write(data);
    }

    internal static void Ack(BinaryWriter w, long tick, ulong hash)
    {
        w.Write(Verified);
        w.Write(tick);
        w.Write(hash);
    }

    internal static byte[] Complete(long tick, ulong hash, List<NetCommand> orders)
    {
        using var b = new MemoryStream();
        using var w = new BinaryWriter(b);
        w.Write(tick);
        w.Write(hash);
        NetCommand.WriteList(w, orders);
        return b.ToArray();
    }

    internal static List<NetCommand> Receive(BinaryReader r, long tick, int players,
                                            ref uint sequence, out ulong hash)
    {
        if (r.ReadInt64() != tick) throw new InvalidDataException("Out of order frame");
        hash = r.ReadUInt64();
        int count = r.ReadUInt16();
        if (count > players) throw new InvalidDataException("Too many orders");
        var list = new List<NetCommand>(count);
        int last = 0;
        for (int i = 0; i < count; i++)
        {
            var cmd = new NetCommand { Player = r.ReadByte(), Kind = r.ReadUInt16(),
                                       IssueTime = r.ReadInt64(), Seq = r.ReadUInt32() };
            if (cmd.Player <= last || cmd.Player > players || cmd.Seq != ++sequence || cmd.IssueTime != sequence)
                throw new InvalidDataException("Invalid authoritative sequence");
            last = cmd.Player;
            cmd.Data = ReadHud(r, cmd.Kind);
            list.Add(cmd);
        }
        return list;
    }

    // No socket I/O or blocking writes in Publish or Take. Limit both the
    // pending queue and the number of unverified frames (including TCP buffers).
    internal sealed class Peer : IDisposable
    {
        readonly BlockingCollection<byte[]> frames = new BlockingCollection<byte[]>(Window);
        readonly BlockingCollection<NetCommand> pending = new BlockingCollection<NetCommand>(PendingLimit);
        readonly ulong[] hashes = new ulong[Window];
        readonly TcpClient socket;
        readonly NetworkStream stream;
        readonly byte slot;
        readonly long limit;
        long ack = -1, published = -1;
        int duplicates;
        string failure;

        internal long VerifiedTick => Interlocked.Read(ref ack);
        internal string Failure => Volatile.Read(ref failure);
        internal int Duplicates => Volatile.Read(ref duplicates);

        internal Peer(TcpClient client, byte player, long ticks)
        {
            socket = client;
            stream = socket.GetStream();
            slot = player;
            limit = ticks;
        }

        internal void Start()
        {
            new Thread(() => Run(Read)) { IsBackground = true }.Start();
            new Thread(() => Run(Write)) { IsBackground = true }.Start();
        }

        void Run(Action action)
        {
            try { action(); }
            catch (Exception e) { Fail(e.Message); }
        }

        void Read()
        {
            var r = new BinaryReader(stream);
            uint last = 0;
            while (VerifiedTick < limit - 1)
            {
                byte message = r.ReadByte();
                if (message == Verified)
                {
                    long tick = r.ReadInt64();
                    ulong hash = r.ReadUInt64();
                    if (tick != VerifiedTick + 1 || tick > Interlocked.Read(ref published)
                        || hash != hashes[tick % Window])
                        throw new InvalidDataException("Invalid acknowledgement");
                    Interlocked.Exchange(ref ack, tick);
                    continue;
                }
                if (message != Input) throw new InvalidDataException("Unknown client message");
                if (VerifiedTick < 0) throw new InvalidDataException("Input before start verification");
                uint id = r.ReadUInt32();
                ushort kind = r.ReadUInt16();
                var data = ReadHud(r, kind);
                if (id == 0 || id > last + 1) throw new InvalidDataException("Request gap");
                if (id <= last)
                {
                    Interlocked.Increment(ref duplicates);
                    continue;
                }
                last = id;
                if (!pending.TryAdd(new NetCommand { Player = slot, Kind = kind, Seq = id, Data = data }))
                    throw new InvalidDataException("Input queue full");
            }
        }

        void Write()
        {
            foreach (var frame in frames.GetConsumingEnumerable())
            {
                if (Failure != null) return;
                stream.Write(frame, 0, frame.Length);
            }
        }

        internal NetCommand Take()
        {
            return Failure == null && pending.TryTake(out var cmd) ? cmd : null;
        }

        internal void Publish(long tick, ulong hash, byte[] frame)
        {
            if (Failure != null) return;
            if (tick - VerifiedTick > Window) { Fail("Verification window full"); return; }
            hashes[tick % Window] = hash;
            Interlocked.Exchange(ref published, tick);
            if (!frames.TryAdd(frame)) Fail("Frame queue full");
        }

        void Fail(string reason)
        {
            // Only the owner closes the queue, so a concurrent TryAdd never
            // throws on the game thread. A failed seat cannot issue new orders.
            Interlocked.CompareExchange(ref failure, reason, null);
        }

        public void Dispose()
        {
            frames.CompleteAdding();
            socket.Close();
        }
    }
}
