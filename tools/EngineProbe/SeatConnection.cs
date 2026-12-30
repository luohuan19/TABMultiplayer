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
using RectangleF = System.Drawing.RectangleF;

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

    SeatTicket(string[] lines, string directory, byte[] gateway = null)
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
            if (gateway == null)
            {
                using var reader = new BinaryReader(File.OpenRead(Path.Combine(directory, "public.txt")));
                gateway = reader.ReadBytes(PublicRoom.MaxBytes + 1);
            }
            Gateway = PublicRoom.Parse(gateway);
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
#if !NET8_0_OR_GREATER
        // The desktop launcher hands the game a user-protected record.
        // Isolated wire tests and direct lab runs retain their file protocol.
        var entry = NativeRecall.Acquire(directory);
        if (entry != null)
        {
            if ((entry.Gateway != null) != (Environment.GetEnvironmentVariable("TABMP_SEAT_PUBLIC") == "1"))
                throw new InvalidDataException("上局连接方式已改变。");
            var seat = new SeatTicket(Encoding.ASCII.GetString(entry.Ticket).Split('\n'), directory, entry.Gateway);
            if (!seat.Address.Equals(entry.Address) || (entry.Tunnel == null && seat.Port != entry.Port))
                throw new InvalidDataException("上局连接地址已改变。");
            return seat;
        }
#endif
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
    const long SocialMessage = -4;
    readonly NativeSocial.Outbox publish;
    readonly NativeSocial.Inbox social;
    bool SocialReady => native && !Closed && !Leaving && verified >= 0 && received < AuthorityWire.Bound(ticket.Ticks) - 1 &&
        EndedAt == 0;

    bool ScheduleSocial()
    {
        try { return !Closed && outgoing.TryAdd((SocialMessage, 0, 0, default, null, 0)); }
        catch (InvalidOperationException) when (Closed) { return false; }
    }

    internal bool SetName(string name) => SocialReady && publish.SetName(name);
    internal bool Pause(bool paused) => SocialReady && !Reconnecting && publish.Pause(paused);
    internal bool Ping(float x, float y) => SocialReady && !Reconnecting && publish.Ping(x, y);
    internal bool Ghost(bool on, RectangleF area, bool valid, ulong bad0, ulong bad1) =>
        SocialReady && !Reconnecting && publish.Ghost(on, area, valid, bad0, bad1);

    internal void ReadSocial(Action<int, string, bool> player, Action<int, float, float> ping,
                             Action<int, bool, RectangleF, bool, ulong, ulong> ghost = null)
    {
        if (!SocialReady) return;
        if (!Reconnecting) publish.Flush();
        social.Drain(player, ping, ghost);
    }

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
        double peakMs = -1;

        // When a probe backlog reaches its bound, still send a normal ACK.
        internal bool Begin(long tick, long sent) => pending.TryAdd((tick, sent));

        internal void Echo(long tick, long received)
        {
            if (!pending.TryTake(out var probe) || probe.Tick != tick)
                throw new InvalidDataException("Unexpected room echo");
            var sample = new Sample(probe.Sent, received);
            // Only this reader raises the peak. The desktop can only clear
            // it, so a simultaneous exchange assigns the echo to one window.
            if (sample.Ms > Volatile.Read(ref peakMs)) Interlocked.Exchange(ref peakMs, sample.Ms);
            Volatile.Write(ref latest, sample);
        }

        // The latest sample can remain visible for five seconds. Only an
        // actual echo contributes to the peak of a new reporting window.
        internal double TakePeak() => Interlocked.Exchange(ref peakMs, -1);

        internal double At(long now)
        {
            var sample = Volatile.Read(ref latest);
            return sample == null || now - sample.Received > 5L * Stopwatch.Frequency ? -1 : sample.Ms;
        }
    }

    // One monotonic clock on this computer, from local queue admission to
    // applying the server's reply. Replies include refusals. Do not confuse
    // this with a successful action, a network ping or monitor latency.
    internal sealed class OrderTimings
    {
        const int Limit = 128;
        readonly (double Total, double Local)[] recent = new (double, double)[Limit];
        readonly double[] sorted = new double[Limit];
        int count, next, epoch;
        string report = "";

        // The reader may observe an entire pause or reconnect between two
        // draws. Only the generation crosses threads. The game thread owns
        // all samples, including the one currently being applied.
        internal void Interrupt() => Interlocked.Increment(ref epoch);
        internal int Epoch => Volatile.Read(ref epoch);

        internal void Applied(long start, int generation, long arrived, long end)
        {
            if (start <= 0 || generation != Epoch || arrived < start || end < arrived) return;
            double ms = 1000.0 / Stopwatch.Frequency;
            recent[next] = ((end - start) * ms, (end - arrived) * ms);
            next = (next + 1) % Limit;
            if (count < Limit) count++;
            report = null;
        }

        // Calculate exact nearest-rank P95 only at display report time.
        internal string Report()
        {
            if (report != null) return report;
            double sum = 0, local = 0;
            for (int i = 0; i < count; i++)
            {
                sorted[i] = recent[i].Total;
                sum += recent[i].Total;
                local += recent[i].Local;
            }
            Array.Sort(sorted, 0, count);
            return report = FormattableString.Invariant(
                $" orderReplyMs={count}/{sum/count:F1}/{sorted[count-1-count/20]:F1}/{sorted[count-1]:F1}/{local/count:F1}");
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
    long nativeOfferAt = -1;
    internal long OfferAt => Interlocked.Read(ref nativeOfferAt);
    int queuedVoteReplies;
    readonly SeatTicket ticket;
    readonly RoundTrip rtt = new RoundTrip();
    TcpClient socket;
    Stream transport;
    readonly BlockingCollection<(long Tick, ulong Hash, List<NetCommand> Orders, byte[] Payload, byte[] Offer,
                                 bool Voted, int WireBytes, long Arrived)> frames;
    int nativeBytes;
    readonly BlockingCollection<(long Tick, ulong Hash, uint Request, CmdKind Kind, byte[] Data, long Queued)> outgoing;
    long received = -1, verified = -1;
    long maxReceiveGap;
    ulong expected;
    uint request;
    int outstanding, closed;
    // Native orders accepted during a manual pause wait on the game thread.
    // Only the first PendingLimit have request IDs and enter the reliable
    // transport. A reconnect replays that transport, never this FIFO.
    internal const int PauseOrderLimit = 256, PauseByteLimit = 1024 * 1024;
    const int InputHeader = sizeof(byte) + sizeof(uint) + sizeof(ushort) + 2 * sizeof(int);
    readonly Queue<(CmdKind Kind, byte[] Data, long Start, int Epoch, long Queued)> waiting;
    readonly Queue<(int Bytes, long Start, int Epoch)> sent;
    readonly OrderTimings timings;
    readonly Queue<(long Start, int Epoch, long Arrived)> applying = new();
    internal void InterruptOrders() => timings?.Interrupt();
    internal string OrderReport() => timings?.Report() ?? "";
    int pendingBytes, pauseRemaining;
    bool playingFeedback;
    internal int Unsent => waiting?.Count ?? 0;
    internal int InFlight => outstanding;
    internal int PendingBytes => pendingBytes;
    internal bool QueueFull { get; private set; }
    internal bool PauseBacklog => native && (hold == Hold.Manual || pauseRemaining != 0 || waiting.Count != 0);
    internal bool Saving => hold == Hold.Saving || hold == Hold.SavingPaused;
    internal bool Voting => hold == Hold.Voting || Volatile.Read(ref offeredMayorRound) > decidedMayorRound;
    int decidedMayorRound;
    string failure;
    const long FinishMessage = -3;
    const long LeaveMessage = -5;
    enum Departure { None, Requested, Sending, Confirmed }
    volatile Departure departure;
    volatile bool lateJoin, releasable;
    internal bool LateJoin => lateJoin;
    internal bool Releasable => releasable;
    internal bool Leaving => departure != Departure.None;
    internal bool Released => departure == Departure.Confirmed;
    long endedAt;
    int finishQueued;
    volatile bool finalAckSent, draining;
    readonly bool native, rejoin;
    long rejoinTick = -1;
    internal long RejoinTick => Interlocked.Read(ref rejoinTick);
    enum Hold { Running, Automatic, Manual, Saving, SavingPaused, Voting }
    volatile Hold hold;
    int offeredMayorRound;
    internal bool HostPaused => IsPaused(hold);
    static bool IsPaused(Hold mode) => mode == Hold.Automatic || mode == Hold.Manual || mode == Hold.SavingPaused;
    bool InputReady => !Closed && !Leaving && !Reconnecting && EndedAt == 0 && verified >= 0 &&
        received != AuthorityWire.Bound(ticket.Ticks) - 1 && request != uint.MaxValue;
    internal bool CanVote
    {
        get
        {
            var mode = hold;
            return InputReady && (mode == Hold.Running || mode == Hold.Voting);
        }
    }
    internal bool CanQueueOrders
    {
        get
        {
            var mode = hold;
            return InputReady && (mode == Hold.Running || mode == Hold.Manual) &&
                   (!native || Volatile.Read(ref offeredMayorRound) <= decidedMayorRound);
        }
    }
    internal long EndedAt => Interlocked.Read(ref endedAt);
    // Also covers a bounded room after reading its last packet. A temporary
    // empty socket or pause does not imply an end of stream.
    internal bool Draining => draining;
    internal bool Reconnecting => ((rejoin || lateJoin) && Interlocked.Read(ref verified) < 0) ||
                                  (Volatile.Read(ref transport) as ResumeStream)?.Recovering == true;
    internal int Recoveries => (Volatile.Read(ref transport) as ResumeStream)?.Restored ?? 0;

    internal string Failure => Volatile.Read(ref failure);
    internal int Buffered => frames.Count;
    internal int PendingMayorRound { get; private set; }
    internal int Outstanding => Unsent + outstanding + (PendingMayorRound != 0 ? 1 : 0);
    internal bool FinalAckSent => finalAckSent;
    internal double RttMs => rtt.At(Stopwatch.GetTimestamp());
    internal double TakeRttPeak() => rtt.TakePeak();
    internal double TakeReceiveGap() =>
        Interlocked.Exchange(ref maxReceiveGap, 0) * 1000.0 / Stopwatch.Frequency;
    bool Closed => Volatile.Read(ref closed) != 0;

    // Game thread only. Never release a guest on EOF, focus loss, a failed
    // join or an ordinary window close. Wait for an explicit server receipt.
    internal bool Leave()
    {
        if (!releasable || !InputReady || Draining) return false;
        departure = Departure.Requested;
        try
        {
            if (outgoing.TryAdd((LeaveMessage, 0, 0, default, null, 0))) return true;
        }
        catch (InvalidOperationException) when (Closed) { }
        departure = Departure.None;
        return false;
    }

    void ConfirmLeave()
    {
        if (departure != Departure.Sending) throw new InvalidDataException("Unexpected seat release");
        departure = Departure.Confirmed;
    }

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
                (round == previous.Round && ((!native && (active & ~previous.Active) != 0) ||
                                             (previous.Voted & active & ~voted) != 0)))))
            throw new InvalidDataException("Unexpected voting heartbeat");
        ReplyToPause(serial);
        Volatile.Write(ref voteStatus, new VoteStatus(round, voted, active));
    }

    void ReplyToPause(uint serial)
    {
        if (serial == 0 || serial != heartbeatSerial + 1) throw new InvalidDataException("Invalid pause sequence");
        InterruptOrders();
        heartbeatSerial = serial;
        if (Interlocked.Increment(ref queuedVoteReplies) > (native ? AuthorityWire.NativeVoteWindow : AuthorityWire.VoteWindow) ||
            !outgoing.TryAdd((VoteReplyMessage, 0, serial, default, null, 0)))
            throw new InvalidDataException("Voting reply queue full");
    }

    internal SeatConnection(SeatTicket ticket, ulong seed, byte[] start, bool recover = false, bool native = false,
                            bool rejoin = false, Action<Guid> retain = null,
                            Action<long, byte[], int, bool> prefetch = null)
    {
        this.ticket = ticket ?? throw new ArgumentNullException(nameof(ticket));
        if (start == null || start.Length != 32) throw new InvalidDataException("Invalid starting world digest");
        if ((rejoin || retain != null) && (!recover || !native))
            throw new InvalidDataException("此房间模式不支持回席。");
        this.native = native;
        this.rejoin = rejoin;
        int window = native ? AuthorityWire.NativeWindow : AuthorityWire.Window;
        frames = new BlockingCollection<(long, ulong, List<NetCommand>, byte[], byte[], bool, int, long)>(window);
        outgoing = new BlockingCollection<(long, ulong, uint, CmdKind, byte[], long)>(
            window + AuthorityWire.PendingLimit + 1 + (native ? AuthorityWire.NativeVoteWindow + 1 : AuthorityWire.VoteWindow));
        if (native)
        {
            waiting = new Queue<(CmdKind, byte[], long, int, long)>();
            sent = new Queue<(int, long, int)>(AuthorityWire.PendingLimit);
            timings = new OrderTimings();
            publish = new NativeSocial.Outbox(ScheduleSocial);
            social = new NativeSocial.Inbox(ticket.Slot, ticket.Players);
        }
        byte[] digest = (byte[])start.Clone();
        Start(() => Read(seed, digest, recover, retain, prefetch));
    }

    void Start(Action work)
    {
        new Thread(() =>
        {
            try { work(); }
            catch (Exception e) { Close(e.Message); }
        }) { IsBackground = true }.Start();
    }

    Stream OpenTransport(int timeout, out string route, out IPAddress selectedEdge, IPAddress previousEdge = null)
    {
        // Both the initial dial and a replacement belong to the sole reader.
        // Close must be able to stop whichever socket is currently in use.
        Interlocked.Exchange(ref socket, new TcpClient(AddressFamily.InterNetwork))?.Close();
        if (Closed)
        {
            Interlocked.Exchange(ref socket, null)?.Close();
            throw new ObjectDisposedException(nameof(SeatConnection));
        }
        byte[] grant = null;
        bool repair = native && Environment.GetEnvironmentVariable("TABMP_EDGE_REPAIR") != "0";
        var main = RoomProbe.ConnectSeat(ref socket, ticket.Address, ticket.Port, timeout,
            ticket.Gateway, out route, out selectedEdge, previousEdge,
            originFirst: native && Environment.GetEnvironmentVariable("TABMP_SEAT_ORIGIN_FIRST") == "1",
            grant: repair ? bytes => grant = bytes : null);
        if (grant == null) return main;
        return EdgeRepairStream.Open(main, selectedEdge, ticket.Gateway.Edge, grant, message =>
        {
#if !NET8_0_OR_GREATER
            Log.Info(message);
#endif
        });
    }

    void Read(ulong seed, byte[] digest, bool recover, Action<Guid> retain,
              Action<long, byte[], int, bool> prefetch)
    {
        // Only this reader dials. A candidate may fail even after the room
        // accepts its proof, so keep the last working edge until replay commits.
        IPAddress lastEdge = null;
        var stream = OpenTransport(10000, out var route, out var candidateEdge);
        void CommitRoute()
        {
            InterruptOrders();
            lastEdge = candidateEdge;
#if !NET8_0_OR_GREATER
            Log.Info("SEAT ROUTE " + route);
#endif
        }

        // Both threads must retain the same TLS stream through the final ACK,
        // which is sent after this reader has received the last frame.
        Interlocked.Exchange(ref transport, stream);
        if (Closed) { Interlocked.Exchange(ref transport, null)?.Dispose(); return; }
        bool waitingInLobby = false;
        bool guest = native && recover && ticket.Slot > 1;
        Guid key = AuthorityWire.JoinSeat(stream, ticket.Token, seed, digest, ticket.Ticks, ticket.Slot, ticket.Players,
            rejoin ? (Action)(() => waitingInLobby = true) : null,
            guest && !rejoin ? (Action)(() => lateJoin = true) : null,
            guest ? (Action)(() => releasable = true) : null);
        // A replacement admitted before the game starts receives the same
        // ordinary tick zero as everyone else. Only a running world has a
        // checkpoint header. The authority signs which path it accepted.
        // A newly admitted guest receives a signed checkpoint too, but
        // keeps a fresh personal credential, not the previous guest's.
        bool resumeWorld = lateJoin || (rejoin && !waitingInLobby);
        if (!rejoin && retain != null)
        {
            // Saving the optional credential must not invalidate admission.
            try { retain(NativeReturns.Credential(key, ticket.Slot)); }
            catch (Exception) { }
        }
        if (recover)
        {
            stream = new ResumeStream(stream, timeout => {
                Stream connected = null;
                try
                {
                    var watch = Stopwatch.StartNew();
                    connected = OpenTransport(timeout, out route, out candidateEdge, native ? lastEdge : null);
                    RoomProbe.Authenticate(connected, key, ticket.Slot, ticket.Players, ticket.Ticks,
                        typeof(AuthorityWire).Module.ModuleVersionId, seed, digest, RoomProbe.Remaining(watch, timeout),
                        nativeResume: native);
                    return connected;
                }
                catch
                {
                    Interlocked.Exchange(ref socket, null)?.Close();
                    connected?.Dispose();
                    throw;
                }
            }, native);
            Interlocked.Exchange(ref transport, stream);
            if (Closed) { Interlocked.Exchange(ref transport, null)?.Dispose(); return; }
        }
        Start(() => Write(stream));
        var reader = new BinaryReader(stream);
        Action<long> echo = tick => rtt.Echo(tick, Stopwatch.GetTimestamp());
        uint sequence = 0;
        long first = 0;
        ulong checkpointHash = 0;
        bool pausedAtStart = false, voted = false;
        if (resumeWorld)
        {
            // The authority cannot capture a checkpoint until a pending
            // save has completed. The control script allows 120 s. This
            // stream isn't installed yet, so redialling cannot recover it.
            stream.ReadTimeout = 135000;
            first = NativeReturns.ReadHeader(reader, key, AuthorityWire.Bound(ticket.Ticks), out checkpointHash,
                out sequence, out request, out pausedAtStart, out voted);
        }
        // A reconnect while reading the signed return header must not be
        // reported until the entire header has also passed validation.
        CommitRoute();
        if (stream is ResumeStream resumable) resumable.RecoveryCompleted += CommitRoute;
        long last = 0;
        Action<int, int, int, uint> heartbeat = (round, voted, active, serial) =>
        {
            if (native) hold = Hold.Voting;
            VoteWait(round, voted, active, serial);
            last = 0; // An intentional vote pause is not a frame delivery gap.
        };
        Action<uint> saving = serial =>
        {
            if (native) hold = HostPaused ? Hold.SavingPaused : Hold.Saving;
            ReplyToPause(serial);
            last = 0;
        };
        Action<uint> paused = serial => { hold = Hold.Automatic; ReplyToPause(serial); last = 0; };
        Action<uint> manual = serial => { hold = Hold.Manual; ReplyToPause(serial); last = 0; };
        byte[] pendingOffer = null;
        Action<byte[]> offered = pair =>
        {
            if (native)
            {
                // The reader may be several frames ahead of the UI. Keep
                // gameplay input blocked until the display consumes the
                // matching decision, even when no vote heartbeat was due.
                if (!AuthorityWire.ValidMayor(pair, out int round))
                    throw new InvalidDataException("Invalid native election");
                InterruptOrders();
                Volatile.Write(ref offeredMayorRound, round);
                pendingOffer = pair;
            }
            else Volatile.Write(ref Candidates, pair);
        };
        Action leave = releasable ? (Action)ConfirmLeave : null;
        for (long tick = first; tick < AuthorityWire.Bound(ticket.Ticks) && !Closed; tick++)
        {
            bool checkpoint = resumeWorld && tick == first;
            if (tick - first <= 2) stream.ReadTimeout = tick == first ? (resumeWorld ? 10000 : 615000) :
                                                       tick == 1 ? 30000 : recover ? 4000 : 10000;
            var orders = AuthorityWire.Receive(reader, tick, ticket.Players, ref sequence, out ulong hash, echo,
                                               room: true, voteWait: heartbeat, offer: offered, saving: saving,
                                               paused: paused, allowFinish: !checkpoint,
                                               social: checkpoint ? null : social, native: native, manualPause: manual,
                                               leave: leave);
            if (orders == null)
            {
                if (Released) return;
                draining = native;
                Interlocked.Exchange(ref endedAt, tick);
                TryFinish();
                break;
            }
            byte[] payload = null;
            int wireBytes = 0;
            if (tick == first && orders.Count != 0)
                throw new InvalidDataException("Orders before start verification");
            if (native)
            {
                if (checkpoint && (hash != checkpointHash || (voted && pendingOffer == null)))
                    throw new InvalidDataException("云端回席首帧不匹配。");
                payload = NativePacket.Read(reader, tick, hash, orders, pendingOffer, out wireBytes, checkpoint);
                if (Interlocked.Add(ref nativeBytes, wireBytes) > NativePacket.WindowBytes)
                    throw new InvalidDataException("原生状态帧接收积压超出限制。");
                if (checkpoint)
                {
                    if (payload.Length == 0) throw new InvalidDataException("云端回席首帧为空。");
                    Interlocked.Exchange(ref rejoinTick, tick);
                }
            }
            hold = checkpoint && pausedAtStart ? Hold.Automatic : Hold.Running;
            // Measure completed reads, including any local reader scheduling
            // delay. Exclude both handshake barriers from the live stream.
            long now = Stopwatch.GetTimestamp();
            if (tick >= 2 && last != 0 && now - last > Interlocked.Read(ref maxReceiveGap))
                Interlocked.Exchange(ref maxReceiveGap, now - last);
            last = now;
            if (!frames.TryAdd((tick, hash, orders, payload, pendingOffer, checkpoint && voted, wireBytes, now)))
                throw new InvalidDataException("Seat frame queue full");
            // Only the verified, immutable world prefix is eligible. The
            // game thread still consumes all receipts and votes in TryReceive.
            if (native) prefetch?.Invoke(tick, payload, payload.Length - orders.Count, checkpoint);
            pendingOffer = null;
        }
        if (native && !Closed)
        {
            draining = true;
            if (stream is ResumeStream link) link.Drain();
        }
    }

    void TryFinish()
    {
        long next = EndedAt;
        if (next > 0 && next == Interlocked.Read(ref verified) + 1 &&
            Interlocked.CompareExchange(ref finishQueued, 1, 0) == 0 &&
            !outgoing.TryAdd((FinishMessage, (ulong)next, 0, default, null, 0)))
            Close("Cannot acknowledge room end");
    }

    void Write(Stream stream)
    {
        using var packet = new MemoryStream(1200);
        using var writer = new BinaryWriter(packet);
        bool sentAck = false;
        while (!Closed)
        {
            if (!outgoing.TryTake(out var message, native ? 2000 : Timeout.Infinite))
            {
                if (Closed || outgoing.IsCompleted) return;
                // A blocked display can leave the reader buffering real
                // updates for longer than the server's socket timeout.
                // Only report a live backlog after the first ACK crossed
                // this writer. Never stand in for a missing start/return ACK.
                if (draining || (sentAck && frames.Count != 0))
                    stream.WriteByte(AuthorityWire.DisplayAlive);
                continue;
            }
            if (Closed) return;
            packet.Position = 0;
            if (message.Tick == LeaveMessage)
            {
                departure = Departure.Sending;
                writer.Write(AuthorityWire.LeaveSeat);
            }
            else if (message.Tick == FinishMessage)
                AuthorityWire.FinishReply(writer, (long)message.Hash);
            else if (message.Tick == SocialMessage) publish.Write(writer);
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
            else AuthorityWire.Submit(writer, message.Request, message.Kind, message.Data, message.Queued);
            bool terminal = message.Tick == FinishMessage || message.Tick == AuthorityWire.Bound(ticket.Ticks) - 1;
            if (terminal && native && stream is ResumeStream link)
                link.WriteTerminal(packet.GetBuffer(), (int)packet.Position);
            else stream.Write(packet.GetBuffer(), 0, (int)packet.Position);
            if (message.Tick >= 0) sentAck = true;
            if (terminal)
            {
                finalAckSent = true;
                return;
            }
        }
    }

    internal bool TryReceive(out long tick, out ulong hash, out List<NetCommand> orders)
        => TryReceive(out tick, out hash, out orders, out _);

    internal bool TryReceive(out long tick, out ulong hash, out List<NetCommand> orders, out byte[] payload,
        int waitMilliseconds = 0)
    {
        tick = -1;
        hash = 0;
        orders = null;
        payload = null;
        if (Closed || received != verified || !frames.TryTake(out var frame, waitMilliseconds)) return false;
        received = tick = frame.Tick;
        expected = hash = frame.Hash;
        orders = frame.Orders;
        payload = frame.Payload;
        if (payload != null) Interlocked.Add(ref nativeBytes, -frame.WireBytes);
        // A returning voter may have already voted when the server sends
        // the result and the next pair. Keep both offers bound to their own
        // frame even if the socket reader is well ahead of the renderer.
        if (frame.Offer != null)
        {
            Volatile.Write(ref Candidates, frame.Offer);
            Interlocked.Exchange(ref nativeOfferAt, tick);
            if (frame.Voted && AuthorityWire.ValidMayor(frame.Offer, out int pending))
                PendingMayorRound = pending;
        }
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
            else if (order.Player == ticket.Slot && outstanding > 0)
            {
                outstanding--;
                if (native)
                {
                    // Match every order in the batch to this seat's FIFO.
                    // A refusal also frees its position in the window.
                    var input = sent.Dequeue();
                    pendingBytes -= input.Bytes;
                    if (input.Start != 0) applying.Enqueue((input.Start, input.Epoch, frame.Arrived));
                    if (pauseRemaining > 0) pauseRemaining--;
                }
            }
        }
        return true;
    }

    internal bool Ack(long tick, ulong hash)
    {
        if (Closed) return false;
        if (tick != (verified < 0 ? Math.Max(0, RejoinTick) : verified + 1) || tick < 0 || tick != received || hash != expected)
        {
            Close($"Invalid seat verification at tick {tick}");
            return false;
        }
        try
        {
            if (!outgoing.TryAdd((tick, hash, 0, default, null, 0)))
            {
                Close("Seat acknowledgement queue full");
                return false;
            }
        }
        catch (InvalidOperationException) when (Closed) { return false; }
        Interlocked.Exchange(ref verified, tick);
        if (applying.Count != 0)
        {
            long now = Stopwatch.GetTimestamp();
            while (applying.Count != 0)
            {
                var input = applying.Dequeue();
                timings.Applied(input.Start, input.Epoch, input.Arrived, now);
            }
        }
        TryFinish();
        // Never advance the sending window from unverified frames, timers
        // or vote heartbeats. Keep the ACK ahead of its replacement input.
        if (native && waiting.Count != 0) FlushOrders();
        return true;
    }

    void FlushOrders()
    {
        if (playingFeedback) return;
        while (waiting.Count != 0 && outstanding < AuthorityWire.PendingLimit && CanQueueOrders)
        {
            var next = waiting.Peek();
            try
            {
                if (!outgoing.TryAdd((-1, 0, request + 1, next.Kind, next.Data, next.Queued))) return;
            }
            catch (InvalidOperationException) when (Closed) { return; }
            waiting.Dequeue();
            request++;
            outstanding++;
            sent.Enqueue((InputHeader + next.Data.Length, next.Start, next.Epoch));
        }
    }

    bool QueueNative(CmdKind kind, byte[] data, Func<bool> feedback)
    {
        if (playingFeedback || !AuthorityWire.ValidRoomOrder(kind, data, true)) return false;
        bool hud = kind == CmdKind.HudExecute || kind == CmdKind.HudRightClick;
        if (feedback != null && !hud) return false;
        int bytes = InputHeader + data.Length;
        // Keep ordinary live play at its prior limit. While draining a
        // pause, new clicks join the tail and never overtake earlier ones.
        int epoch = timings.Epoch;
        bool paused = hold == Hold.Manual;
        bool backlog = paused || PauseBacklog;
        int limit = backlog ? PauseOrderLimit : AuthorityWire.PendingLimit;
        if (waiting.Count + outstanding >= limit || bytes > PauseByteLimit - pendingBytes ||
            uint.MaxValue - request <= waiting.Count)
        {
            QueueFull = true;
            return false;
        }
        byte[] copy = (byte[])data.Clone();
        long queued = Stopwatch.GetTimestamp();
        waiting.Enqueue((kind, copy, backlog ? 0 : queued, epoch, queued));
        pendingBytes += bytes;
        // The final paused orders may all be in flight. Keep the enlarged
        // FIFO until those orders have appeared in authoritative frames.
        if (paused) pauseRemaining = waiting.Count + outstanding;
        // Only the game thread can reach this callback. Reserve a place
        // first, then mark instant feedback in this request's private bytes.
        // ValidHud checks that the last word is the little-endian Extra
        // field (bit 8 = played). Never alter the HUD's duplicate key.
        if (feedback != null)
        {
            playingFeedback = true;
            try { if (feedback()) copy[copy.Length - sizeof(int) + 1] |= 1; }
            finally { playingFeedback = false; FlushOrders(); }
        }
        else FlushOrders();
        return true;
    }

    internal bool Submit(CmdKind kind, byte[] data) => Submit(kind, data, null);

    internal bool Submit(CmdKind kind, byte[] data, Func<bool> feedback)
    {
        // Keep ACK 0 ahead of every input in the same FIFO. Limit all
        // unconfirmed requests, including those already sent over TCP.
        QueueFull = false;
        if (!(kind == CmdKind.ChooseMayor ? CanVote : CanQueueOrders)) return false;
        if (native && kind != CmdKind.ChooseMayor) return QueueNative(kind, data, feedback);
        if (feedback != null) return false;
        int round = 0;
        if (kind == CmdKind.ChooseMayor)
        {
            if (PendingMayorRound != 0 || !AuthorityWire.ValidMayor(data, out round) || round <= decidedMayorRound)
                return false;
        }
        else if (outstanding >= AuthorityWire.PendingLimit || !AuthorityWire.ValidRoomOrder(kind, data, native)) return false;
        try
        {
            if (!outgoing.TryAdd((-1, 0, request + 1, kind, (byte[])data.Clone(), 0))) return false;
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
        Interlocked.Exchange(ref socket, null)?.Close();
        Interlocked.Exchange(ref transport, null)?.Dispose();
    }

    public void Dispose() => Close(null);
}
