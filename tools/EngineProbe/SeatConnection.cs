using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using TABMP.Net;

namespace TABMP.MP;

internal sealed class SeatTicket
{
    internal readonly int Slot, Players, Port;
    internal readonly long Ticks;
    internal readonly Guid Token;
    internal readonly IPAddress Address;
    internal readonly PublicRoom Gateway;

    static int Number(string text, int min, int max)
    {
        if (!int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out int value)
            || value < min || value > max || text != value.ToString(CultureInfo.InvariantCulture))
            throw new InvalidDataException("Invalid seat parameters");
        return value;
    }

    SeatTicket(string[] lines, string directory)
    {
        if (lines.Length != 7 || lines[0] != "TABMP-SEAT-1" || lines[6] != ""
            || !Guid.TryParseExact(lines[5], "D", out var token) || token == Guid.Empty)
            throw new InvalidDataException("Invalid seat ticket");
        Token = token;
        Players = Number(lines[2], 1, AuthorityWire.MaxPlayers);
        Slot = Number(lines[1], 1, Players);
        Ticks = lines[3] == "0" ? 0 : Number(lines[3], 240, 100000);
        Port = Number(lines[4], 1, 65535);
        string local = Environment.GetEnvironmentVariable("TABMP_SEAT_PORT");
        if (!string.IsNullOrEmpty(local)) Port = Number(local, 1, 65535);
        string host = Environment.GetEnvironmentVariable("TABMP_SEAT_ADDRESS");
        string mode = Environment.GetEnvironmentVariable("TABMP_SEAT_PUBLIC");
        if (mode == "1")
        {
            using var reader = new BinaryReader(File.OpenRead(Path.Combine(directory, "public.txt")));
            Gateway = PublicRoom.Parse(reader.ReadBytes(PublicRoom.MaxBytes + 1));
            if (host != Gateway.Address.ToString() || string.IsNullOrEmpty(local) || Port != Gateway.Port)
                throw new InvalidDataException("Public room endpoint differs from the seat");
            Address = Gateway.Address;
            return;
        }
        if (!string.IsNullOrEmpty(mode)) throw new InvalidDataException("Invalid seat transport");
        Address = IPAddress.Loopback;
        if (!string.IsNullOrEmpty(host))
        {
            if (!IPAddress.TryParse(host, out var address) || address.ToString() != host || !RoomProbe.Allowed(address))
                throw new InvalidDataException("Invalid seat address");
            Address = address;
        }
    }

    internal static SeatTicket Read(string directory)
    {
        using var reader = new BinaryReader(File.OpenRead(Path.Combine(directory, "seat.txt")));
        byte[] bytes = reader.ReadBytes(129);
        if (bytes.Length > 128) throw new InvalidDataException("Oversized seat ticket");
        foreach (byte b in bytes)
            if (b != 10 && (b < 33 || b > 126)) throw new InvalidDataException("Invalid seat ticket");
        return new SeatTicket(Encoding.ASCII.GetString(bytes).Split('\n'), directory);
    }
}

// Only the game thread calls TryReceive, Ack and Submit. The socket reader
// and writer never touch game state or hold a lock across a game callback.
internal sealed class SeatConnection : IDisposable
{
    // Only the socket writer and reader timestamp probes. Never include the
    // wait for a render, a game-thread callback or the next server tick.
    internal sealed class RoundTrip
    {
        sealed class Sample
        {
            internal readonly long Received;
            internal readonly double Ms;
            internal Sample(long sent, long received)
            {
                Received = received;
                Ms = (received - sent) * 1000.0 / Stopwatch.Frequency;
            }
        }

        readonly BlockingCollection<(long Tick, long Sent)> pending =
            new BlockingCollection<(long, long)>(AuthorityWire.EchoWindow);
        Sample latest;

        // When a probe backlog reaches its bound, still send a normal ACK.
        internal bool Begin(long tick, long sent) => pending.TryAdd((tick, sent));

        internal void Echo(long tick, long received)
        {
            if (!pending.TryTake(out var probe) || probe.Tick != tick)
                throw new InvalidDataException("Unexpected room echo");
            Volatile.Write(ref latest, new Sample(probe.Sent, received));
        }

        internal double At(long now)
        {
            var sample = Volatile.Read(ref latest);
            return sample == null || now - sample.Received > 5L * Stopwatch.Frequency ? -1 : sample.Ms;
        }
    }

    // Immutable status snapshots cross from the socket reader to the UI.
    // They contain participation only, never the candidates or ballots.
    sealed class VoteStatus
    {
        internal readonly int Round, Voted, Active;
        internal readonly long Received = Stopwatch.GetTimestamp();
        internal readonly string Text;

        internal VoteStatus(int round, int voted, int active)
        {
            Round = round;
            Voted = voted;
            Active = active;
            Text = $"已投 {Count(voted)}/{Count(active)} 票";
        }

        static int Count(int mask)
        {
            int n = 0;
            for (; mask != 0; mask &= mask - 1) n++;
            return n;
        }
    }

    const long VoteReplyMessage = -2;
    VoteStatus voteStatus;
    internal byte[] Candidates;
    int queuedVoteReplies;
    readonly SeatTicket ticket;
    readonly RoundTrip rtt = new RoundTrip();
    readonly TcpClient socket = new TcpClient(AddressFamily.InterNetwork);
    Stream transport;
    readonly BlockingCollection<(long Tick, ulong Hash, List<NetCommand> Orders)> frames =
        new BlockingCollection<(long, ulong, List<NetCommand>)>(AuthorityWire.Window);
    readonly BlockingCollection<(long Tick, ulong Hash, uint Request, CmdKind Kind, byte[] Data)> outgoing =
        new BlockingCollection<(long, ulong, uint, CmdKind, byte[])>(
            AuthorityWire.Window + AuthorityWire.PendingLimit + 1 + AuthorityWire.VoteWindow);
    long received = -1, verified = -1;
    long maxReceiveGap;
    ulong expected;
    uint request;
    int outstanding, closed;
    int decidedMayorRound;
    string failure;
    const long FinishMessage = -3;
    long endedAt;
    int finishQueued;
    volatile bool finalAckSent;
    internal volatile bool HostPaused;
    internal long EndedAt => Interlocked.Read(ref endedAt);
    internal bool Reconnecting => (Volatile.Read(ref transport) as ResumeStream)?.Recovering == true;
    internal int Recoveries => (Volatile.Read(ref transport) as ResumeStream)?.Restored ?? 0;

    internal string Failure => Volatile.Read(ref failure);
    internal int Buffered => frames.Count;
    internal int PendingMayorRound { get; private set; }
    internal int Outstanding => outstanding + (PendingMayorRound != 0 ? 1 : 0);
    internal bool FinalAckSent => finalAckSent;
    internal double RttMs => rtt.At(Stopwatch.GetTimestamp());
    internal double TakeReceiveGap() =>
        Interlocked.Exchange(ref maxReceiveGap, 0) * 1000.0 / Stopwatch.Frequency;
    bool Closed => Volatile.Read(ref closed) != 0;

    internal string MayorProgress(int round)
    {
        var status = Volatile.Read(ref voteStatus);
        return Closed || round <= decidedMayorRound || status == null || status.Round != round ||
            Stopwatch.GetTimestamp() - status.Received > 10L * Stopwatch.Frequency ? "" : status.Text;
    }

    uint heartbeatSerial;

    void VoteWait(int round, int voted, int active, uint serial)
    {
        var previous = Volatile.Read(ref voteStatus);
        if ((active & (1 << (ticket.Slot - 1))) == 0 || serial != heartbeatSerial + 1 ||
            (previous != null && (round < previous.Round ||
                (round == previous.Round && ((active & ~previous.Active) != 0 || (previous.Voted & active & ~voted) != 0)))))
            throw new InvalidDataException("Unexpected voting heartbeat");
        ReplyToPause(serial);
        Volatile.Write(ref voteStatus, new VoteStatus(round, voted, active));
    }

    void ReplyToPause(uint serial)
    {
        if (serial == 0 || serial != heartbeatSerial + 1) throw new InvalidDataException("Invalid pause sequence");
        heartbeatSerial = serial;
        if (Interlocked.Increment(ref queuedVoteReplies) > AuthorityWire.VoteWindow ||
            !outgoing.TryAdd((VoteReplyMessage, 0, serial, default, null)))
            throw new InvalidDataException("Voting reply queue full");
    }

    internal SeatConnection(SeatTicket ticket, ulong seed, byte[] start, bool recover = false)
    {
        this.ticket = ticket ?? throw new ArgumentNullException(nameof(ticket));
        if (start == null || start.Length != 32) throw new InvalidDataException("Invalid starting world digest");
        byte[] digest = (byte[])start.Clone();
        Start(() => Read(seed, digest, recover));
    }

    void Start(Action work)
    {
        new Thread(() =>
        {
            try { work(); }
            catch (Exception e) { Close(e.Message); }
        }) { IsBackground = true }.Start();
    }

    void Read(ulong seed, byte[] digest, bool recover)
    {
        var stream = RoomProbe.Connect(socket, ticket.Address, ticket.Port, 10000, ticket.Gateway);
        // Both threads must retain the same TLS stream through the final ACK,
        // which is sent after this reader has received the last frame.
        Interlocked.Exchange(ref transport, stream);
        if (Closed) { Interlocked.Exchange(ref transport, null)?.Dispose(); return; }
        Guid key = AuthorityWire.JoinSeat(stream, ticket.Token, seed, digest, ticket.Ticks, ticket.Slot, ticket.Players);
        if (recover)
        {
            stream = new ResumeStream(stream, timeout => {
                var replacement = new TcpClient(AddressFamily.InterNetwork);
                try
                {
                    var watch = Stopwatch.StartNew();
                    var connected = RoomProbe.Connect(replacement, ticket.Address, ticket.Port, timeout, ticket.Gateway);
                    RoomProbe.Authenticate(connected, key, ticket.Slot, ticket.Players, ticket.Ticks,
                        typeof(AuthorityWire).Module.ModuleVersionId, seed, digest, RoomProbe.Remaining(watch, timeout));
                    return connected;
                }
                catch { replacement.Close(); throw; }
            });
            Interlocked.Exchange(ref transport, stream);
            if (Closed) { Interlocked.Exchange(ref transport, null)?.Dispose(); return; }
        }
        Start(() => Write(stream));
        var reader = new BinaryReader(stream);
        Action<long> echo = tick => rtt.Echo(tick, Stopwatch.GetTimestamp());
        uint sequence = 0;
        long last = 0;
        Action<int, int, int, uint> heartbeat = (round, voted, active, serial) =>
        {
            VoteWait(round, voted, active, serial);
            last = 0; // An intentional vote pause is not a frame delivery gap.
        };
        Action<uint> saving = serial => { ReplyToPause(serial); last = 0; };
        Action<uint> paused = serial => { ReplyToPause(serial); HostPaused = true; last = 0; };
        Action<byte[]> offered = pair => Volatile.Write(ref Candidates, pair);
        for (long tick = 0; tick < AuthorityWire.Bound(ticket.Ticks) && !Closed; tick++)
        {
            if (tick <= 2) stream.ReadTimeout = tick == 0 ? 615000 : tick == 1 ? 30000 : recover ? 4000 : 10000;
            var orders = AuthorityWire.Receive(reader, tick, ticket.Players, ref sequence, out ulong hash, echo,
                                               room: true, voteWait: heartbeat, offer: offered, saving: saving, paused: paused, allowFinish: true);
            if (orders == null)
            {
                Interlocked.Exchange(ref endedAt, tick);
                TryFinish();
                return;
            }
            HostPaused = false;
            // Measure completed reads, including any local reader scheduling
            // delay. Exclude both handshake barriers from the live stream.
            long now = Stopwatch.GetTimestamp();
            if (tick >= 2 && last != 0 && now - last > Interlocked.Read(ref maxReceiveGap))
                Interlocked.Exchange(ref maxReceiveGap, now - last);
            last = now;
            if (tick == 0 && orders.Count != 0) throw new InvalidDataException("Orders before start verification");
            if (!frames.TryAdd((tick, hash, orders))) throw new InvalidDataException("Seat frame queue full");
        }
    }

    void TryFinish()
    {
        long next = EndedAt;
        if (next > 0 && next == Interlocked.Read(ref verified) + 1 &&
            Interlocked.CompareExchange(ref finishQueued, 1, 0) == 0 &&
            !outgoing.TryAdd((FinishMessage, (ulong)next, 0, default, null)))
            Close("Cannot acknowledge room end");
    }

    void Write(Stream stream)
    {
        using var packet = new MemoryStream(1200);
        using var writer = new BinaryWriter(packet);
        foreach (var message in outgoing.GetConsumingEnumerable())
        {
            if (Closed) return;
            packet.Position = 0;
            if (message.Tick == FinishMessage)
                AuthorityWire.FinishReply(writer, (long)message.Hash);
            else if (message.Tick == VoteReplyMessage)
            {
                AuthorityWire.VoteReply(writer, message.Request);
                Interlocked.Decrement(ref queuedVoteReplies);
            }
            else if (message.Data == null)
            {
                bool echo = AuthorityWire.EchoDue(message.Tick, AuthorityWire.Bound(ticket.Ticks)) &&
                            rtt.Begin(message.Tick, Stopwatch.GetTimestamp());
                AuthorityWire.Ack(writer, message.Tick, message.Hash, echo);
            }
            else AuthorityWire.Submit(writer, message.Request, message.Kind, message.Data);
            stream.Write(packet.GetBuffer(), 0, (int)packet.Position);
            if (message.Tick == FinishMessage || message.Tick == AuthorityWire.Bound(ticket.Ticks) - 1)
            {
                finalAckSent = true;
                return;
            }
        }
    }

    internal bool TryReceive(out long tick, out ulong hash, out List<NetCommand> orders)
    {
        tick = -1;
        hash = 0;
        orders = null;
        if (Closed || received != verified || !frames.TryTake(out var frame)) return false;
        received = tick = frame.Tick;
        expected = hash = frame.Hash;
        orders = frame.Orders;
        foreach (var order in orders)
        {
            if (order.Kind == (ushort)CmdKind.ChooseMayor)
            {
                // A single shared result settles all votes, independent of
                // which seat is named in the authoritative command.
                if (AuthorityWire.ValidMayor(order.Data, out int round))
                {
                    decidedMayorRound = Math.Max(decidedMayorRound, round);
                    if (round >= PendingMayorRound) PendingMayorRound = 0;
                }
            }
            else if (order.Player == ticket.Slot && outstanding > 0) outstanding--;
        }
        return true;
    }

    internal bool Ack(long tick, ulong hash)
    {
        if (Closed) return false;
        if (tick != verified + 1 || tick != received || hash != expected)
        {
            Close($"Invalid seat verification at tick {tick}");
            return false;
        }
        try
        {
            if (!outgoing.TryAdd((tick, hash, 0, default, null)))
            {
                Close("Seat acknowledgement queue full");
                return false;
            }
        }
        catch (InvalidOperationException) when (Closed) { return false; }
        Interlocked.Exchange(ref verified, tick);
        TryFinish();
        return true;
    }

    internal bool Submit(CmdKind kind, byte[] data)
    {
        // Keep ACK 0 ahead of every input in the same FIFO. Limit all
        // unconfirmed requests, including those already sent over TCP.
        if (Closed || HostPaused || Reconnecting || EndedAt != 0 || verified < 0 || received == AuthorityWire.Bound(ticket.Ticks) - 1) return false;
        int round = 0;
        if (kind == CmdKind.ChooseMayor)
        {
            if (PendingMayorRound != 0 || !AuthorityWire.ValidMayor(data, out round) || round <= decidedMayorRound)
                return false;
        }
        else if (outstanding >= AuthorityWire.PendingLimit || !AuthorityWire.ValidRoomOrder(kind, data)) return false;
        try
        {
            if (!outgoing.TryAdd((-1, 0, request + 1, kind, (byte[])data.Clone()))) return false;
        }
        catch (InvalidOperationException) when (Closed) { return false; }
        request++;
        if (round > 0) PendingMayorRound = round;
        else outstanding++;
        return true;
    }

    void Close(string reason)
    {
        if (Interlocked.Exchange(ref closed, 1) != 0) return;
        Volatile.Write(ref failure, reason);
        outgoing.CompleteAdding();
        socket.Close();
        Interlocked.Exchange(ref transport, null)?.Dispose();
    }

    public void Dispose() => Close(null);
}
