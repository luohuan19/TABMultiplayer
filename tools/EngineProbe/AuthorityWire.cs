using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using TABMP.Net;

namespace TABMP.MP;

// Private test protocol. One process owns the clock. A client
// supplies neither a player id nor a target tick, global sequence or world.
internal static class AuthorityWire
{
    internal static long Bound(long ticks) => ticks == 0 ? long.MaxValue : ticks;
    internal const int MaxPlayers = 6;
    internal const int Window = 180;
    internal const int PendingLimit = 16;
    internal const int LobbyMs = 180000;
    internal const int RoomMs = 600000;
    const int Magic = 0x02424154; // TAB, experiment 2
    const byte Input = 1, Verified = 2, VerifiedWithEcho = 3, VoteAlive = 4, Finished = 5;
    // Ordinary echoes are ~tick. No room can run to long.MaxValue.
    internal const long VoteWaitHeader = long.MinValue;
    const long SavingHeader = long.MinValue + 2;
    const long PauseHeader = long.MinValue + 3;
    const long EndHeader = long.MinValue + 4;
    const long CandidatesHeader = long.MinValue + 1;
    // During one 10 s read timeout, allow five 2 s heartbeats plus
    // immediate progress updates while the other five seats vote.
    internal const int VoteWindow = 5 + MaxPlayers - 1;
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

    internal static Guid JoinSeat(Stream stream, Guid ticket, ulong seed, byte[] start, long ticks,
                                  int slot, int players)
    {
        if (start == null) throw new InvalidDataException("Missing starting world");
        Guid key = RoomProbe.Authenticate(stream, ticket, slot, players, ticks,
            typeof(AuthorityWire).Module.ModuleVersionId, seed, start, 10000);
        stream.ReadTimeout = stream.WriteTimeout = 10000;
        return key;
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

        internal Guid RecoveryKey => RoomProbe.RecoveryKey(ticket, hello, nonce, seed, world);

        internal bool Confirm(Peer[] peers, long limit, long remainingMs, bool reconnect = false)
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
            else if (reconnect ? (!Joining || peers[Index]?.Failure != null) : peers[Index] != null) status = RoomProbe.Status.Occupied;
            else if (!Joining && remainingMs < RoomProbe.MinLoadMs) status = RoomProbe.Status.TooLate;
            var w = new BinaryWriter(stream);
            w.Write((int)status);
            w.Write(RoomProbe.Mac(ticket, RoomProbe.Step.Result, hello, nonce, seed, world, status));
            return Joining && status == RoomProbe.Status.Ready;
        }
    }

    internal static void AdmitRoom(TcpListener listener, Guid[] tickets, Peer[] peers, ulong seed, byte[] initial,
                                   long limit, Action<int> admitted, int timeoutMs = RoomMs,
                                   bool recover = false, CancellationToken? listening = null,
                                   Action checkLobby = null, Action hostLeft = null)
    {
        const int maxPending = MaxPlayers * 4;
        var pending = new List<Greeting>(maxPending);
        var clock = Stopwatch.StartNew();
        int count = 0;
        try
        {
            bool reconnect = listening.HasValue;
            // Nobody has simulated a tick or started a peer reader yet. A
            // disconnected host can therefore re-load the original world.
            // Never replace a live peer, a guest, or a running game's peer.
            void ReleaseHost()
            {
                if (reconnect || hostLeft == null || peers[0]?.LobbyDisconnected != true) return;
                peers[0].Dispose();
                peers[0] = null;
                count--;
                hostLeft();
            }
            while (count < peers.Length && listening?.IsCancellationRequested != true)
            {
                if (!reconnect && clock.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException("Room expired");
                if (!reconnect) checkLobby?.Invoke();
                ReleaseHost();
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
                            accepted = entry.Confirm(peers, limit, reconnect ? RoomMs : timeoutMs - clock.ElapsedMilliseconds, reconnect);
                        }
                    }
                    catch (Exception e) when (e is IOException || e is InvalidDataException || e is SocketException)
                    {
                        // Invalid, obsolete and disconnected clients only lose their own connection.
                    }
                    pending.RemoveAt(i);
                    if (!accepted) { entry.Socket.Close(); continue; }
                    int index = entry.Index;
                    if (reconnect)
                    {
                        if (!peers[index].Reconnect(entry.Socket)) entry.Socket.Close();
                        continue;
                    }
                    peers[index] = new Peer(entry.Socket, (byte)(index + 1), limit, room: true, players: peers.Length,
                                            recoveryKey: recover ? entry.RecoveryKey : Guid.Empty);
                    admitted(index + 1);
                    count++;
                    if (count == peers.Length)
                    {
                        ReleaseHost();
                        if (count == peers.Length) break;
                    }
                }
                if (count < peers.Length) Thread.Sleep(reconnect && pending.Count == 0 ? 50 : 5);
            }
        }
        finally
        {
            foreach (var entry in pending) entry.Socket.Close();
        }
    }

    // Only the keys negotiated during initial admission are accepted here.
    // No new seats or replacements of the logical Peer are allowed.
    internal static IDisposable KeepListening(TcpListener listener, Peer[] peers, ulong seed, byte[] initial, long limit)
        => new RecoveryListener(listener, peers, seed, initial, limit);

    sealed class RecoveryListener : IDisposable
    {
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly Thread worker;
        readonly TcpListener listener;
        internal RecoveryListener(TcpListener listener, Peer[] peers, ulong seed, byte[] initial, long limit)
        {
            this.listener = listener;
            var keys = peers.Select(p => p.RecoveryKey).ToArray();
            worker = new Thread(() => {
                try { AdmitRoom(listener, keys, peers, seed, initial, limit, null, listening: stop.Token); }
                catch (Exception ex) when (ex is SocketException || ex is InvalidOperationException || ex is IOException)
                {
                    // Existing streams remain authoritative if accepting a
                    // replacement connection is no longer possible.
                }
            }) { IsBackground = true };
            worker.Start();
        }
        public void Dispose()
        {
            stop.Cancel();
            listener.Stop();
            worker.Join();
            stop.Dispose();
        }
    }

    // The desktop client checks the same limits before it assigns a request ID.
    static bool HudSize(CmdKind kind, int size) =>
        (kind == CmdKind.HudExecute || kind == CmdKind.HudRightClick)
        && size >= 69 && size <= 69 + 128 * 8;

    const int MayorIdBytes = 120;
    static readonly UTF8Encoding StrictUtf8 = new UTF8Encoding(false, true);
    static bool MayorSize(int size) => size >= 1 + 3 * 2 + 4 && size <= 1 + 3 * (1 + MayorIdBytes) + 4;

    // BinaryWriter.Write(string) uses a seven-bit byte count. All valid
    // lengths fit in one byte, so reject extended and overlong encodings.
    static string MayorId(byte[] data, ref int offset)
    {
        if (offset >= data.Length - 4) return null;
        int length = data[offset++];
        if (length < 1 || length > MayorIdBytes || length > data.Length - 4 - offset) return null;
        string id = StrictUtf8.GetString(data, offset, length);
        offset += length;
        foreach (char c in id)
            if (char.IsControl(c)) return null;
        return id;
    }

    // Only checks the wire format. The engine thread must also match the
    // current open round and its two real candidates before accepting it.
    internal static bool ValidMayor(byte[] data, out int round)
    {
        round = 0;
        if (data == null || !MayorSize(data.Length) || data[0] > 1) return false;
        int i = 1;
        try
        {
            string male = MayorId(data, ref i);
            if (male == null) return false;
            string female = MayorId(data, ref i);
            if (female == null || male == female) return false;
            if (MayorId(data, ref i) != (data[0] == 0 ? male : female) || i != data.Length - 4)
                return false;
        }
        catch (DecoderFallbackException) { return false; }
        int value = data[i] | data[i + 1] << 8 | data[i + 2] << 16 | data[i + 3] << 24;
        if (value <= 0) return false;
        round = value;
        return true;
    }

    const int MaxIdentityBytes = 512;

    static bool RoomOrderSize(CmdKind kind, int size) => kind switch
    {
        CmdKind.RepairAll => size == 0,
        CmdKind.CancelOrder => size >= 13 && size <= 14 + MaxIdentityBytes,
        _ => HudSize(kind, size)
    };

    // Queue.Queue_ writes the entity, queue index (-1 for current) and
    // BinaryWriter's length-prefixed type identity. An empty identity is
    // legal when the order has already disappeared at the time of the click.
    internal static bool ValidRoomOrder(CmdKind kind, byte[] data)
    {
        if (data == null || !RoomOrderSize(kind, data.Length)) return false;
        if (kind == CmdKind.RepairAll) return true;
        if (kind != CmdKind.CancelOrder) return ValidHud(kind, data);
        using var r = new BinaryReader(new MemoryStream(data));
        if (r.ReadUInt64() == 0 || r.ReadInt32() < -1) return false;
        int start = 13, size = data[12];
        if (size >= 128)
        {
            if (data.Length < 14 || data[13] == 0) return false;
            size = (size & 127) | (data[13] << 7);
            start++;
        }
        if (size > MaxIdentityBytes || start + size != data.Length) return false;
        try
        {
            foreach (char c in StrictUtf8.GetString(data, start, size))
                if (char.IsControl(c)) return false;
        }
        catch (DecoderFallbackException) { return false; }
        return true;
    }

    static byte[] ReadOrder(BinaryReader r, CmdKind kind, bool room)
    {
        int size = r.ReadInt32();
        bool mayor = room && kind == CmdKind.ChooseMayor;
        if (!(mayor ? MayorSize(size) : room ? RoomOrderSize(kind, size) : HudSize(kind, size)))
            throw new InvalidDataException("Unsupported room order");
        byte[] data = Exact(r, size);
        if (!(mayor ? ValidMayor(data, out _) : room ? ValidRoomOrder(kind, data) : ValidHud(kind, data)))
            throw new InvalidDataException("Invalid room order");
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

    static bool ValidVoteWait(int round, int voted, int active, int players) =>
        players > 0 && players <= MaxPlayers && round > 0 && active > 0 && active < (1 << players)
        && (voted & ~active) == 0;

    internal static void VoteReply(BinaryWriter w, uint serial)
    {
        w.Write(VoteAlive);
        w.Write(serial);
    }

    internal static void FinishReply(BinaryWriter w, long next)
    {
        w.Write(Finished);
        w.Write(next);
    }

    internal static byte[] Complete(long tick, ulong hash, List<NetCommand> orders, byte[] candidates = null)
    {
        using var b = new MemoryStream();
        using var w = new BinaryWriter(b);
        if (candidates != null)
        {
            if (!ValidMayor(candidates, out _) || candidates[0] != 0)
                throw new InvalidDataException("Invalid mayor offer");
            w.Write(CandidatesHeader);
            w.Write(candidates.Length);
            w.Write(candidates);
        }
        w.Write(tick);
        w.Write(hash);
        NetCommand.WriteList(w, orders);
        return b.ToArray();
    }

    internal static List<NetCommand> Receive(BinaryReader r, long tick, int players,
                                            ref uint sequence, out ulong hash, Action<long> echo = null, bool room = false,
                                            Action<int, int, int, uint> voteWait = null, Action<byte[]> offer = null,
                                            Action<uint> saving = null, Action<uint> paused = null, bool allowFinish = false)
    {
        long header = r.ReadInt64();
        while (header < 0)
        {
            if (header == CandidatesHeader)
            {
                if (!room || offer == null) throw new InvalidDataException("Unexpected mayor offer");
                var candidates = ReadOrder(r, CmdKind.ChooseMayor, true);
                if (candidates[0] != 0) throw new InvalidDataException("Invalid mayor offer");
                offer(candidates);
                header = r.ReadInt64();
                break;
            }
            if (header == EndHeader)
            {
                if (!room || !allowFinish || tick <= 0 || r.ReadInt64() != tick)
                    throw new InvalidDataException("Unexpected room end");
                hash = 0;
                return null;
            }
            if (header == PauseHeader)
            {
                if (!room || tick <= 0 || paused == null)
                    throw new InvalidDataException("Unexpected room pause");
                paused(r.ReadUInt32());
            }
            else if (header == SavingHeader)
            {
                if (!room || tick == 0 || saving == null)
                    throw new InvalidDataException("Unexpected saving heartbeat");
                saving(r.ReadUInt32());
            }
            else if (header == VoteWaitHeader)
            {
                if (!room || tick == 0 || voteWait == null)
                    throw new InvalidDataException("Unexpected voting heartbeat");
                int round = r.ReadInt32(), voted = r.ReadByte(), active = r.ReadByte();
                uint serial = r.ReadUInt32();
                if (!ValidVoteWait(round, voted, active, players) || serial == 0)
                    throw new InvalidDataException("Invalid voting heartbeat");
                voteWait(round, voted, active, serial);
            }
            else if (echo != null) echo(~header);
            else throw new InvalidDataException("Unexpected echo");
            header = r.ReadInt64();
        }
        if (header != tick) throw new InvalidDataException("Out of order frame");
        hash = r.ReadUInt64();
        int count = r.ReadUInt16();
        if (count > players) throw new InvalidDataException("Too many orders");
        var list = new List<NetCommand>(count);
        int last = 0;
        bool hasMayor = false;
        for (int i = 0; i < count; i++)
        {
            var cmd = new NetCommand { Player = r.ReadByte(), Kind = r.ReadUInt16(),
                                       IssueTime = r.ReadInt64(), Seq = r.ReadUInt32() };
            if (cmd.Player <= last || cmd.Player > players || cmd.Seq != ++sequence || cmd.IssueTime != sequence)
                throw new InvalidDataException("Invalid authoritative sequence");
            last = cmd.Player;
            if (cmd.Kind == (ushort)CmdKind.ChooseMayor)
            {
                if (hasMayor) throw new InvalidDataException("Multiple mayor decisions in one frame");
                hasMayor = true;
            }
            cmd.Data = ReadOrder(r, (CmdKind)cmd.Kind, room);
            list.Add(cmd);
        }
        return list;
    }

    // No socket I/O or blocking writes in Publish or Take. Limit both the
    // pending queue and the number of unverified frames (including TCP buffers).
    internal sealed class Peer : IDisposable
    {
        readonly BlockingCollection<(byte[] Data, bool Final)> frames;
        readonly BlockingCollection<(NetCommand Order, long Seen)> pending =
            new BlockingCollection<(NetCommand, long)>(PendingLimit);
        (NetCommand Order, long Seen) held;
        readonly BlockingCollection<uint> heartbeats = new BlockingCollection<uint>(VoteWindow);
        NetCommand pendingMayor;
        uint voteSerial;
        readonly ulong[] hashes = new ulong[Window];
        readonly TcpClient socket;
        readonly Stream stream;
        internal readonly Guid RecoveryKey;
        internal bool Reconnecting => (stream as ResumeStream)?.Recovering == true;
        internal int Recoveries => (stream as ResumeStream)?.Restored ?? 0;
        internal bool Reconnect(TcpClient replacement) =>
            Failure == null && !FinishReceived && stream is ResumeStream link && link.Offer(replacement.GetStream());
        readonly byte slot;
        readonly long limit;
        readonly bool room;
        readonly int players;
        long ack = -1, published = -1, finishing;
        internal volatile bool FinishReceived;
        int duplicates;
        string failure;

        internal long VerifiedTick => Interlocked.Read(ref ack);
        internal string Failure => Volatile.Read(ref failure);
        internal int Duplicates => Volatile.Read(ref duplicates);
        internal int PendingVoteReplies => heartbeats.Count;

        // A silent socket is expected in the lobby. Only a confirmed EOF or
        // transport error allows the authority to retire this connection.
        internal bool LobbyDisconnected
        {
            get
            {
                try { return socket.Client.Poll(0, SelectMode.SelectRead) && socket.Available == 0; }
                catch (SocketException) { return true; }
            }
        }

        internal Peer(TcpClient client, byte player, long ticks, bool room = false, int players = MaxPlayers, Guid recoveryKey = default)
        {
            socket = client;
            RecoveryKey = recoveryKey;
            stream = recoveryKey == Guid.Empty ? (Stream)socket.GetStream() : new ResumeStream(socket.GetStream());
            slot = player;
            limit = Bound(ticks);
            this.room = room;
            this.players = players;
            // Allow room for replies without extending the verification window.
            frames = new BlockingCollection<(byte[], bool)>(Window + (room ? EchoWindow + VoteWindow : 0));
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
                if (message == Finished)
                {
                    long next = r.ReadInt64();
                    if (!room || next <= 0 || next != Interlocked.Read(ref finishing) || next != VerifiedTick + 1)
                        throw new InvalidDataException("Invalid room end reply");
                    FinishReceived = true;
                    return;
                }
                if (message == VoteAlive)
                {
                    uint reply = r.ReadUInt32();
                    if (!room || !heartbeats.TryTake(out uint serial) || reply != serial)
                        throw new InvalidDataException("Unexpected voting reply");
                    continue;
                }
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
                var data = ReadOrder(r, (CmdKind)kind, room);
                if (id == 0 || id > last + 1) throw new InvalidDataException("Request gap");
                if (id <= last)
                {
                    Interlocked.Increment(ref duplicates);
                    continue;
                }
                last = id;
                // HUD orders stay queued during a paused vote. A full HUD
                // queue cannot prevent this seat from casting its ballot.
                var cmd = new NetCommand { Player = slot, Kind = kind, Seq = id, Data = data };
                if (kind == (ushort)CmdKind.ChooseMayor)
                {
                    if (Interlocked.CompareExchange(ref pendingMayor, cmd, null) != null)
                        throw new InvalidDataException("Vote queue full");
                }
                else if (!pending.TryAdd((cmd, VerifiedTick))) throw new InvalidDataException("Input queue full");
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

        // Only the simulation thread drains the FIFO. Fix the scheduling
        // reference at receipt, using the last verified tick for that seat.
        // Time already spent in transit counts towards the chosen delay.
        internal NetCommand Take(long tick = 0, int delay = 0)
        {
            if (Failure != null || (held.Order == null && !pending.TryTake(out held))) return null;
            if (delay > 0 && tick < held.Seen + 1 + delay) return null;
            var order = held.Order;
            held = default;
            return order;
        }

        internal NetCommand TakeVote() => Failure == null ? Interlocked.Exchange(ref pendingMayor, null) : null;

        internal void RejectMayorVote() => Fail("Invalid mayor vote");

        internal void ExpireFinish() => Fail("Final acknowledgement timeout");

        // Enqueue on the normal single writer. The reply has its own bounded
        // sequence and can never advance VerifiedTick or the frame window.
        internal void Finish(long next)
        {
            if (Failure != null) return;
            if (!room || next <= 0 || next >= limit || next != Interlocked.Read(ref published) + 1 ||
                Interlocked.CompareExchange(ref finishing, next, 0) != 0)
                throw new InvalidDataException("Invalid room end boundary");
            using var packet = new MemoryStream();
            using var writer = new BinaryWriter(packet);
            writer.Write(EndHeader);
            writer.Write(next);
            if (!frames.TryAdd((packet.ToArray(), true))) Fail("Frame queue full");
        }

        internal void SaveHeartbeat(bool paused = false)
        {
            if (Failure != null) return;
            long latest = Interlocked.Read(ref published);
            if (!room || latest < 0 || latest >= limit - 1) return;
            if (!heartbeats.TryAdd(++voteSerial)) { Fail("Save reply timeout"); return; }
            using var packet = new MemoryStream();
            using var writer = new BinaryWriter(packet);
            writer.Write(paused ? PauseHeader : SavingHeader);
            writer.Write(voteSerial);
            if (!frames.TryAdd((packet.ToArray(), false))) Fail("Frame queue full");
        }

        internal void VoteHeartbeat(int round, int votedMask, int activeMask)
        {
            if (Failure != null) return;
            long latest = Interlocked.Read(ref published);
            if (!room || latest < 0 || latest >= limit - 1 ||
                !ValidVoteWait(round, votedMask, activeMask, players) || (activeMask & (1 << (slot - 1))) == 0)
                throw new InvalidDataException("Invalid voting heartbeat");
            if (!heartbeats.TryAdd(++voteSerial)) { Fail("Voting reply timeout"); return; }
            using var packet = new MemoryStream();
            using var writer = new BinaryWriter(packet);
            writer.Write(VoteWaitHeader);
            writer.Write(round);
            writer.Write((byte)votedMask);
            writer.Write((byte)activeMask);
            writer.Write(voteSerial);
            if (!frames.TryAdd((packet.ToArray(), false))) Fail("Frame queue full");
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
            stream.Dispose();
        }
    }
}
