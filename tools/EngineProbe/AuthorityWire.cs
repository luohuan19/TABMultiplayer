using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Threading;
using TABMP.Net;

namespace TABMP.MP;

// Private test protocol. One process owns the clock. A client
// supplies neither a player id nor a target tick, global sequence or world.
internal static class AuthorityWire
{
    internal const int MaxPlayers = 6;
    internal const int Window = 180;
    internal const int PendingLimit = 16;
    internal const int LobbyMs = 180000;
    internal const int RoomMs = 600000;
    const int Magic = 0x02424154; // TAB, experiment 2
    const byte Input = 1, Verified = 2, VerifiedWithEcho = 3;
    const int EchoInterval = 30;
    internal const int EchoWindow = Window / EchoInterval + 1;
    internal static bool EchoDue(long tick, long limit) =>
        tick % EchoInterval == 1 && tick < limit - 1;

    internal static void Configure(TcpClient socket)
    {
        socket.NoDelay = true;
        socket.ReceiveTimeout = socket.SendTimeout = 10000;
    }

    // The original protocol is reserved for the isolated loopback trials.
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

    internal static void JoinSeat(TcpClient socket, Guid ticket, ulong seed, byte[] start, long ticks,
                                  int slot, int players)
    {
        Configure(socket);
        JoinSeat(socket.GetStream(), ticket, seed, start, ticks, slot, players);
    }

    internal static void JoinSeat(Stream stream, Guid ticket, ulong seed, byte[] start, long ticks,
                                  int slot, int players)
    {
        if (start == null) throw new InvalidDataException("Missing starting world");
        RoomProbe.Authenticate(stream, ticket, slot, players, ticks,
            typeof(AuthorityWire).Module.ModuleVersionId, seed, start, 10000);
        stream.ReadTimeout = stream.WriteTimeout = 10000;
    }

    // A preflight and a game join each use a fresh socket. Neither a partial
    // greeting nor a preflight reserves a seat while a slower player loads.
    internal sealed class Greeting
    {
        internal readonly TcpClient Socket;
        internal readonly long Accepted;
        internal int Index;
        internal bool Joining;
        byte[] hello, nonce, world;
        ulong seed;
        Guid ticket, module;
        int players;
        long ticks;

        internal Greeting(TcpClient socket, long accepted)
        {
            Socket = socket;
            Accepted = accepted;
            Configure(socket);
        }

        internal bool AwaitingHello => hello == null;
        internal bool Ready()
        {
            int available = Socket.Available;
            // A new packet can arrive between Available and Poll.
            if (available == 0 && Socket.Client.Poll(0, SelectMode.SelectRead))
            {
                available = Socket.Available;
                if (available == 0) throw new EndOfStreamException();
            }
            return available >= (AwaitingHello ? RoomProbe.HelloSize : RoomProbe.MacSize);
        }

        internal void Challenge(Guid[] tickets, ulong roomSeed, byte[] initial)
        {
            var stream = Socket.GetStream();
            hello = Exact(new BinaryReader(stream), RoomProbe.HelloSize);
            using var r = new BinaryReader(new MemoryStream(hello));
            int magic = r.ReadInt32();
            Joining = magic == RoomProbe.JoinMagic;
            if (!Joining && magic != RoomProbe.CheckMagic)
                throw new InvalidDataException("Unsupported room protocol");
            int slot = r.ReadInt32();
            if (slot < 1 || slot > tickets.Length) throw new InvalidDataException("Invalid seat");
            Index = slot - 1;
            ticket = tickets[Index];
            players = r.ReadInt32();
            ticks = r.ReadInt64();
            module = new Guid(Exact(r, 16));
            if (Joining) { seed = roomSeed; world = initial; }
            nonce = RoomProbe.Nonce();
            byte[] mac = RoomProbe.Mac(ticket, RoomProbe.Step.Challenge, hello, nonce, seed, world);
            stream.Write(nonce, 0, nonce.Length);
            stream.Write(mac, 0, mac.Length);
        }

        internal bool Confirm(Peer[] peers, long limit, long remainingMs)
        {
            var stream = Socket.GetStream();
            byte[] proof = Exact(new BinaryReader(stream), RoomProbe.MacSize);
            if (!RoomProbe.Matches(proof, RoomProbe.Mac(ticket, RoomProbe.Step.Client, hello, nonce, seed, world)))
                throw new InvalidDataException("Room authentication failed");
            // Check the slot again at the time the proof arrives. Two valid
            // greetings can have been in flight for the same seat.
            RoomProbe.Status status = RoomProbe.Status.Ready;
            if (remainingMs <= 0) status = RoomProbe.Status.Expired;
            else if (module != typeof(AuthorityWire).Module.ModuleVersionId) status = RoomProbe.Status.Version;
            else if (players != peers.Length || ticks != limit) status = RoomProbe.Status.Parameters;
            else if (peers[Index] != null) status = RoomProbe.Status.Occupied;
            else if (!Joining && remainingMs < RoomProbe.MinLoadMs) status = RoomProbe.Status.TooLate;
            var w = new BinaryWriter(stream);
            w.Write((int)status);
            w.Write(RoomProbe.Mac(ticket, RoomProbe.Step.Result, hello, nonce, seed, world, status));
            return Joining && status == RoomProbe.Status.Ready;
        }
    }

    internal static void AdmitRoom(TcpListener listener, Guid[] tickets, Peer[] peers, ulong seed, byte[] initial,
                                   long limit, Action<int> admitted, int timeoutMs = RoomMs)
    {
        const int maxPending = MaxPlayers * 4;
        var pending = new List<Greeting>(maxPending);
        var clock = Stopwatch.StartNew();
        int count = 0;
        try
        {
            while (count < peers.Length)
            {
                if (clock.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException("Room expired");
                while (pending.Count < maxPending && listener.Pending())
                {
                    var socket = listener.AcceptTcpClient();
                    try { pending.Add(new Greeting(socket, clock.ElapsedMilliseconds)); }
                    catch (SocketException) { socket.Close(); }
                }
                for (int i = pending.Count - 1; i >= 0; i--)
                {
                    var entry = pending[i];
                    bool accepted = false;
                    try
                    {
                        if (clock.ElapsedMilliseconds - entry.Accepted < 10000)
                        {
                            if (!entry.Ready()) continue;
                            if (entry.AwaitingHello)
                            {
                                entry.Challenge(tickets, seed, initial);
                                continue;
                            }
                            accepted = entry.Confirm(peers, limit, timeoutMs - clock.ElapsedMilliseconds);
                        }
                    }
                    catch (Exception e) when (e is IOException || e is InvalidDataException || e is SocketException)
                    {
                        // Invalid, obsolete and disconnected clients only lose their own connection.
                    }
                    pending.RemoveAt(i);
                    if (!accepted) { entry.Socket.Close(); continue; }
                    int index = entry.Index;
                    peers[index] = new Peer(entry.Socket, (byte)(index + 1), limit, room: true);
                    admitted(index + 1);
                    if (++count == peers.Length) break;
                }
                if (count < peers.Length) Thread.Sleep(5);
            }
        }
        finally
        {
            foreach (var entry in pending) entry.Socket.Close();
        }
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

    internal static void Ack(BinaryWriter w, long tick, ulong hash, bool echo = false)
    {
        w.Write(echo ? VerifiedWithEcho : Verified);
        w.Write(tick);
        w.Write(hash);
    }

    // A room echo is just a negative 64-bit header. Ordinary frame numbers
    // are non-negative, so no hash, command sequence or frame slot is consumed.
    static byte[] Echo(long tick)
    {
        using var b = new MemoryStream(sizeof(long));
        using var w = new BinaryWriter(b);
        w.Write(~tick);
        return b.ToArray();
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
                                            ref uint sequence, out ulong hash, Action<long> echo = null)
    {
        long header = r.ReadInt64();
        while (header < 0 && echo != null)
        {
            echo(~header);
            header = r.ReadInt64();
        }
        if (header != tick) throw new InvalidDataException("Out of order frame");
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
        readonly BlockingCollection<(byte[] Data, bool Final)> frames;
        readonly BlockingCollection<NetCommand> pending = new BlockingCollection<NetCommand>(PendingLimit);
        readonly ulong[] hashes = new ulong[Window];
        readonly TcpClient socket;
        readonly NetworkStream stream;
        readonly byte slot;
        readonly long limit;
        readonly bool room;
        long ack = -1, published = -1;
        int duplicates;
        string failure;

        internal long VerifiedTick => Interlocked.Read(ref ack);
        internal string Failure => Volatile.Read(ref failure);
        internal int Duplicates => Volatile.Read(ref duplicates);

        internal Peer(TcpClient client, byte player, long ticks, bool room = false)
        {
            socket = client;
            stream = socket.GetStream();
            slot = player;
            limit = ticks;
            this.room = room;
            // Allow room for replies without extending the verification window.
            frames = new BlockingCollection<(byte[], bool)>(Window + (room ? EchoWindow : 0));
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
                if (message == Verified || message == VerifiedWithEcho)
                {
                    long tick = r.ReadInt64();
                    ulong hash = r.ReadUInt64();
                    long latest = Interlocked.Read(ref published);
                    if (tick != VerifiedTick + 1 || tick > latest || hash != hashes[tick % Window]
                        || (message == VerifiedWithEcho && (!room || !EchoDue(tick, limit))))
                        throw new InvalidDataException("Invalid acknowledgement");
                    Interlocked.Exchange(ref ack, tick);
                    if (message == VerifiedWithEcho && latest < limit - 1 && !frames.TryAdd((Echo(tick), false)))
                        throw new InvalidDataException("Room reply queue full");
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
                stream.Write(frame.Data, 0, frame.Data.Length);
                // A concurrently queued reply can no longer be read after
                // the client has received the final authoritative frame.
                if (frame.Final) return;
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
            if (!frames.TryAdd((frame, tick == limit - 1))) Fail("Frame queue full");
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
