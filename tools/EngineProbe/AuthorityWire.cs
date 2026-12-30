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
    // A native desktop can keep receiving during a slow shader/asset load.
    // Allow up to a minute at 30 TPS for small updates. The independent
    // 15 MiB limit still wins for busy worlds or a large initial checkpoint.
    // Ordinary checksum peers retain their original six-second limit.
    internal const int NativeWindow = 60 * 30;
    internal const int NativeIdleMs = NativeWindow * 1000 / 30 + 5000;
    internal const int StartAckMs = 15000;
    internal const int PendingLimit = 16;
    internal const int LobbyMs = 180000;
    internal const int RoomMs = 600000;
    const int Magic = 0x02424154; // TAB, experiment 2
    internal const byte DisplayAlive = 7; // 6 is NativeSocial.Message
    const byte TimedInput = 8;
    internal const byte LeaveSeat = 9;
    const int MaxQueuedMs = 600000;
    static readonly Stopwatch inputClock = Stopwatch.StartNew();
    const byte Input = 1, Verified = 2, VerifiedWithEcho = 3, VoteAlive = 4, Finished = 5;
    // Ordinary echoes are ~tick. No room can run to long.MaxValue.
    internal const long VoteWaitHeader = long.MinValue;
    const long SavingHeader = long.MinValue + 2;
    const long PauseHeader = long.MinValue + 3;
    const long EndHeader = long.MinValue + 4;
    const long ManualPauseHeader = long.MinValue + 6; // +5 is NativeSocial.Header
    internal const long LeaveHeader = long.MinValue + 7;
    const long CandidatesHeader = long.MinValue + 1;
    // During one 10 s read timeout, allow five 2 s heartbeats plus
    // immediate progress updates while the other five seats vote.
    internal const int VoteWindow = 5 + MaxPlayers - 1;
    // Native pauses send a heartbeat every 1.5 s. The reader can take
    // 10 s to notice a silent link and then has 12 s to restore it. Allow
    // 15 periodic messages, five ballot changes and four boundary updates
    // (pause/save transitions). These slots cannot advance the frame window.
    internal const int NativeVoteWindow = 15 + (MaxPlayers - 1) + 4;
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
                                  int slot, int players, Action lobbyReturn = null,
                                  Action lateJoin = null, Action releasable = null)
    {
        if (start == null) throw new InvalidDataException("Missing starting world");
        Guid key = RoomProbe.Authenticate(stream, ticket, slot, players, ticks,
            typeof(AuthorityWire).Module.ModuleVersionId, seed, start, 10000,
            returning: lobbyReturn != null, lobbyReturn: lobbyReturn, lateJoin: lateJoin, releasable: releasable);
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
        internal bool Returning;
        internal Peer Generation;
        NativeReturns returns;
        Guid[] lobbyKeys;
        bool lobbyReturn, recall, lateJoin;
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

        internal void Challenge(Guid[] tickets, ulong roomSeed, byte[] initial, NativeReturns returns = null,
                                Guid[] lobbyKeys = null)
        {
            var stream = Socket.GetStream();
            hello = Exact(new BinaryReader(stream), RoomProbe.HelloSize);
            using var r = new BinaryReader(new MemoryStream(hello));
            int magic = r.ReadInt32();
            recall = magic == RoomProbe.ReturnJoinMagic || magic == RoomProbe.ReturnCheckMagic;
            Joining = magic == RoomProbe.JoinMagic || magic == RoomProbe.ReturnJoinMagic;
            if (!Joining && magic != RoomProbe.CheckMagic && !recall)
                throw new InvalidDataException("Unsupported room protocol");
            int slot = r.ReadInt32();
            if (slot < 1 || slot > tickets.Length) throw new InvalidDataException("Invalid seat");
            Index = slot - 1;
            this.returns = returns;
            this.lobbyKeys = lobbyKeys;
            lobbyReturn = recall && returns == null;
            if (lobbyReturn && (lobbyKeys == null || lobbyKeys[Index] == Guid.Empty))
                throw new InvalidDataException("No previous admission");
            ticket = lobbyReturn ? lobbyKeys[Index] :
                returns == null ? tickets[Index] : returns.Select(Index, Joining, out Generation, out Returning, out lateJoin);
            if (ticket == Guid.Empty || (lateJoin && recall))
                throw new InvalidDataException("Unavailable guest seat");
            if (recall && !lobbyReturn && !Returning)
                throw new InvalidDataException("Seat still connected");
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

        internal bool Confirm(Peer[] peers, long limit, long remainingMs, bool reconnect = false, bool openLobby = false)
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
            else if (returns != null && recall && !Joining && Returning && !Generation.Ending &&
                     Generation.Reconnecting && Generation.Failure == null)
                status = RoomProbe.Status.Releasing;
            else if (returns != null ? !returns.Available(Index, Generation, Returning, ticket) :
                reconnect ? (!Joining || peers[Index]?.Failure != null) : peers[Index] != null) status = RoomProbe.Status.Occupied;
            // A guest stays assigned even after a lobby disconnect. Only
            // that process's persisted return credential can reclaim it.
            // The host can still fetch the original host ticket over SSH.
            else if (lobbyKeys != null && (lobbyReturn ? lobbyKeys[Index] != ticket :
                     Index != 0 && lobbyKeys[Index] != Guid.Empty)) status = RoomProbe.Status.Occupied;
            else if (!Joining && remainingMs < RoomProbe.MinLoadMs) status = RoomProbe.Status.TooLate;
            bool reserved = Joining && Returning && status == RoomProbe.Status.Ready &&
                            returns.BeginConfirmation(Index, Generation, Socket, ticket);
            if (Joining && Returning && status == RoomProbe.Status.Ready && !reserved)
                status = RoomProbe.Status.Occupied;
            try
            {
                var w = new BinaryWriter(stream);
                var result = status;
                if (Joining && status == RoomProbe.Status.Ready)
                {
                    bool guest = Index > 0 && (openLobby || (Returning && returns.DropIn));
                    result = lateJoin ? RoomProbe.Status.LateJoin :
                        lobbyReturn ? (guest ? RoomProbe.Status.GuestLobbyReturn : RoomProbe.Status.LobbyReturn) :
                        guest ? RoomProbe.Status.Guest : RoomProbe.Status.Ready;
                }
                w.Write((int)result);
                w.Write(RoomProbe.Mac(ticket, RoomProbe.Step.Result, hello, nonce, seed, world, result));
            }
            catch
            {
                if (reserved) returns.CancelConfirmation(Index, Socket);
                throw;
            }
            return Joining && status == RoomProbe.Status.Ready;
        }

        internal Guid LobbyCredential(Guid streamKey) =>
            lobbyReturn ? ticket : NativeReturns.Credential(streamKey, Index + 1);
    }

    internal static void AdmitRoom(TcpListener listener, Guid[] tickets, Peer[] peers, ulong seed, byte[] initial,
                                   long limit, Action<int> admitted, int timeoutMs = RoomMs,
                                   bool recover = false, CancellationToken? listening = null,
                                   Action checkLobby = null, Action hostLeft = null, bool native = false,
                                   NativeReturns returns = null, Action<int> guestLeft = null, Func<bool, bool> startEarly = null)
    {
        const int maxPending = MaxPlayers * 4;
        var pending = new List<Greeting>(maxPending);
        var clock = Stopwatch.StartNew();
        int count = 0;
        try
        {
            bool reconnect = listening.HasValue;
            Guid[] lobbyKeys = native && recover && !reconnect ? new Guid[peers.Length] : null;
            if (startEarly != null && lobbyKeys == null)
                throw new InvalidOperationException("Early start requires a recoverable native lobby");
            long? drainUntil = null;
            // No reader or game tick has started. Release only the dead
            // socket, retaining the original assignment for a fresh process.
            void ReleaseDisconnected()
            {
                if (reconnect) return;
                for (int j = 0; j < peers.Length; j++)
                {
                    if (lobbyKeys == null && (j != 0 || hostLeft == null)) continue;
                    if (peers[j]?.LobbyDisconnected != true) continue;
                    peers[j].Dispose();
                    peers[j] = null;
                    count--;
                    if (j == 0) hostLeft?.Invoke();
                    else guestLeft?.Invoke(j + 1);
                }
            }
            while (count < peers.Length && listening?.IsCancellationRequested != true)
            {
                if (!reconnect && !drainUntil.HasValue)
                {
                    if (clock.ElapsedMilliseconds >= timeoutMs) throw new TimeoutException("Room expired");
                    checkLobby?.Invoke();
                    ReleaseDisconnected();
                    // The host has committed the start. Let already accepted
                    // greetings finish the lobby handshake, including guests
                    // currently waiting for their challenge to cross the wire.
                    // Stop accepting new sockets here: the same listener will
                    // serve its backlog as live admissions. A silent client
                    // cannot hold the host for the full greeting timeout.
                    if (startEarly != null && startEarly(peers[0] != null) && peers[0] != null)
                        drainUntil = clock.ElapsedMilliseconds + 1500;
                }
                if (drainUntil.HasValue && (pending.Count == 0 || clock.ElapsedMilliseconds >= drainUntil.Value))
                {
                    // A disconnected lobby guest retains their personal
                    // credential. Only a never-admitted slot is unassigned.
                    for (int j = 1; j < peers.Length; ++j)
                        if (peers[j] == null)
                            peers[j] = Peer.Offline((byte)(j + 1), limit, peers.Length, tickets[j], lobbyKeys[j]);
                    return;
                }
                while (!drainUntil.HasValue && pending.Count < maxPending && listener.Pending())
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
                                entry.Challenge(tickets, seed, initial, returns, lobbyKeys);
                                continue;
                            }
                            accepted = entry.Confirm(peers, limit, reconnect || drainUntil.HasValue ? RoomMs : timeoutMs - clock.ElapsedMilliseconds,
                                                     reconnect, openLobby: startEarly != null);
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
                        bool taken;
                        if (entry.Returning)
                        {
                            try { taken = returns.Enqueue(index, entry.Generation, entry.RecoveryKey, entry.Socket); }
                            finally { returns.CancelConfirmation(index, entry.Socket); }
                        }
                        else taken = (entry.Generation ?? peers[index]).Reconnect(entry.Socket);
                        if (!taken) entry.Socket.Close();
                        continue;
                    }
                    var key = recover ? entry.RecoveryKey : Guid.Empty;
                    if (lobbyKeys != null) lobbyKeys[index] = entry.LobbyCredential(key);
                    peers[index] = new Peer(entry.Socket, (byte)(index + 1), limit, room: true, players: peers.Length,
                                            recoveryKey: key, native: native, lobbyCredential: lobbyKeys?[index] ?? Guid.Empty);
                    admitted(index + 1);
                    count++;
                    if (count == peers.Length)
                    {
                        if (!drainUntil.HasValue) ReleaseDisconnected();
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

    // Only keys negotiated during initial admission are accepted here.
    // Optional native return reuses the same slot after a permanent failure.
    internal static IDisposable KeepListening(TcpListener listener, Peer[] peers, ulong seed, byte[] initial, long limit,
                                               NativeReturns returns = null)
        => new RecoveryListener(listener, peers, seed, initial, limit, returns);

    sealed class RecoveryListener : IDisposable
    {
        readonly CancellationTokenSource stop = new CancellationTokenSource();
        readonly Thread worker;
        readonly TcpListener listener;
        readonly NativeReturns returns;
        internal RecoveryListener(TcpListener listener, Peer[] peers, ulong seed, byte[] initial, long limit,
                                  NativeReturns returns)
        {
            this.listener = listener;
            this.returns = returns;
            returns?.Open(peers, limit);
            var keys = peers.Select(p => p.RecoveryKey).ToArray();
            worker = new Thread(() => {
                try { AdmitRoom(listener, keys, peers, seed, initial, limit, null, listening: stop.Token, returns: returns); }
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
            returns?.Close();
            listener.Stop();
            worker.Join();
            stop.Dispose();
        }
    }

    // The desktop client checks the same limits before it assigns a request ID.
    const int LegacySelectionLimit = 128;
    internal const int NativeSelectionLimit = NativePacket.SelectionLimit;
    static bool HudSize(CmdKind kind, int size, bool native = false) =>
        (kind == CmdKind.HudExecute || kind == CmdKind.HudRightClick)
        && size >= NativePacket.HudBytes
        && size <= NativePacket.HudBytes + (native ? NativeSelectionLimit : LegacySelectionLimit) * 8
            + (native && kind == CmdKind.HudExecute ? NativePacket.SlotBytes : 0);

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

    static bool RoomOrderSize(CmdKind kind, int size, bool native) => kind switch
    {
        CmdKind.RepairAll => size == 0,
        CmdKind.CancelOrder => size >= 13 && size <= 14 + MaxIdentityBytes,
        _ => HudSize(kind, size, native)
    };

    // Queue.Queue_ writes the entity, queue index (-1 for current) and
    // BinaryWriter's length-prefixed type identity. An empty identity is
    // legal when the order has already disappeared at the time of the click.
    internal static bool ValidRoomOrder(CmdKind kind, byte[] data, bool native = false)
    {
        if (data == null || !RoomOrderSize(kind, data.Length, native)) return false;
        if (kind == CmdKind.RepairAll) return true;
        if (kind != CmdKind.CancelOrder) return ValidHud(kind, data, native);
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

    static byte[] ReadOrder(BinaryReader r, CmdKind kind, bool room, bool native = false)
    {
        int size = r.ReadInt32();
        bool mayor = room && kind == CmdKind.ChooseMayor;
        if (!(mayor ? MayorSize(size) : room ? RoomOrderSize(kind, size, native) : HudSize(kind, size)))
            throw new InvalidDataException("Unsupported room order");
        byte[] data = Exact(r, size);
        if (!(mayor ? ValidMayor(data, out _) : room ? ValidRoomOrder(kind, data, native) : ValidHud(kind, data)))
            throw new InvalidDataException("Invalid room order");
        return data;
    }

    internal static bool ValidHud(CmdKind kind, byte[] data, bool native = false) =>
        data != null && HudSize(kind, data.Length, native) &&
        NativePacket.ValidHudPayload(data, native ? NativeSelectionLimit : LegacySelectionLimit,
                                     native && kind == CmdKind.HudExecute, out _);

    internal static void Submit(BinaryWriter w, uint request, CmdKind kind, byte[] data, long queuedAt = 0)
    {
        w.Write(queuedAt == 0 ? Input : TimedInput);
        if (queuedAt != 0)
        {
            double age = (Stopwatch.GetTimestamp() - queuedAt) * 1000.0 / Stopwatch.Frequency;
            w.Write((int)Math.Min(MaxQueuedMs, Math.Max(0, age)));
        }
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
                                            Action<uint> saving = null, Action<uint> paused = null, bool allowFinish = false,
                                            NativeSocial.Inbox social = null, bool native = false,
                                            Action<uint> manualPause = null, Action leave = null)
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
            if (header == LeaveHeader)
            {
                if (!room || !native || tick <= 0 || leave == null)
                    throw new InvalidDataException("Unexpected seat release");
                leave();
                hash = 0;
                return null;
            }
            if (header == EndHeader)
            {
                if (!room || !allowFinish || tick <= 0 || r.ReadInt64() != tick)
                    throw new InvalidDataException("Unexpected room end");
                hash = 0;
                return null;
            }
            if (header == NativeSocial.Header)
            {
                if (!room || !native || tick <= 0 || social == null)
                    throw new InvalidDataException("Unexpected room display message");
                social.Read(r);
            }
            else if (header == PauseHeader || header == ManualPauseHeader)
            {
                var handler = header == PauseHeader ? paused : native ? manualPause : null;
                if (!room || tick <= 0 || handler == null)
                    throw new InvalidDataException("Unexpected room pause");
                handler(r.ReadUInt32());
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
        if (count > (native ? NativePacket.OrderLimit : players)) throw new InvalidDataException("Too many orders");
        int bytes = NativePacket.OrderBytes;
        var list = new List<NetCommand>(count);
        int last = 0;
        bool hasMayor = false;
        for (int i = 0; i < count; i++)
        {
            var cmd = new NetCommand { Player = r.ReadByte(), Kind = r.ReadUInt16(),
                                       IssueTime = r.ReadInt64(), Seq = r.ReadUInt32() };
            if (cmd.Player == 0 || (!native && cmd.Player <= last) || cmd.Player > players ||
                sequence == uint.MaxValue || cmd.Seq != ++sequence || cmd.IssueTime != sequence)
                throw new InvalidDataException("Invalid authoritative sequence");
            last = cmd.Player;
            if (cmd.Kind == (ushort)CmdKind.ChooseMayor)
            {
                if (hasMayor || (native && count != 1)) throw new InvalidDataException("Invalid mayor decision frame");
                hasMayor = true;
            }
            cmd.Data = ReadOrder(r, (CmdKind)cmd.Kind, room, native);
            if (native && (bytes -= NativePacket.OrderOverhead + cmd.Data.Length) < 0)
                throw new InvalidDataException("Too many order bytes");
            list.Add(cmd);
        }
        return list;
    }

    // Snapshot the queues once, then merge their eligible heads. Requests
    // arriving during the merge belong to the next boundary. A large order
    // that no longer fits stays at the head, ahead of later small ones.
    internal static void CollectNative(Peer[] peers, long tick, int delay, List<NetCommand> orders)
    {
        int[] remaining = null;
        for (int i = 0; i < peers.Length; i++)
        {
            int count = peers[i].PendingAtBoundary;
            if (count == 0) continue;
            remaining ??= new int[peers.Length];
            remaining[i] = count;
        }
        if (remaining == null) return;
        int bytes = NativePacket.OrderBytes;
        while (orders.Count < NativePacket.OrderLimit)
        {
            int index = -1;
            NetCommand first = null;
            for (int i = 0; i < peers.Length; i++)
            {
                if (remaining[i] == 0) continue;
                var head = peers[i].Peek(tick, delay);
                if (head == null) { remaining[i] = 0; continue; }
                if (first == null || head.IssueTime < first.IssueTime ||
                    (head.IssueTime == first.IssueTime && head.Player < first.Player))
                {
                    first = head;
                    index = i;
                }
            }
            if (first == null || NativePacket.OrderOverhead + first.Data.Length > bytes) break;
            if (peers[index].Take(tick, delay) == null) { remaining[index] = 0; continue; }
            remaining[index]--;
            bytes -= NativePacket.OrderOverhead + first.Data.Length;
            orders.Add(first);
        }
    }

    // No socket I/O or blocking writes in Publish or Take. Limit both the
    // pending queue and the number of unverified frames (including TCP buffers).
    internal sealed class Peer : IDisposable
    {
        readonly BlockingCollection<(byte[] Data, bool Final, long Tick)> frames;
        readonly BlockingCollection<(NetCommand Order, long Seen)> pending =
            new BlockingCollection<(NetCommand, long)>(PendingLimit);
        (NetCommand Order, long Seen) held;
        readonly BlockingCollection<uint> heartbeats;
        NetCommand pendingMayor;
        uint voteSerial;
        readonly ulong[] hashes;
        readonly int[] nativeSizes;
        int nativeBytes;
        long firstTick, returnDeadline;
        readonly object inputGate = new object();
        uint lastRequest;
        long lastClick = inputClock.ElapsedMilliseconds;
        internal uint LastRequest { get { lock (inputGate) return lastRequest; } }
        internal bool Native => nativeSizes != null;
        internal readonly NativeSocial.Source Social;
        const long SocialTick = -2;
        const long LeaveTick = -3;
        int socialQueued;
        internal bool Ending => Interlocked.Read(ref finishing) != 0 || Interlocked.Read(ref published) == limit - 1;
        readonly TcpClient socket;
        readonly Stream stream;
        internal readonly Guid RecoveryKey;
        internal readonly Guid LobbyCredential;
        internal readonly Guid UnassignedTicket;
        internal volatile bool Vacant;
        internal Action<int, Peer> ReleaseGuest;
        internal bool Reconnecting => (stream as ResumeStream)?.Recovering == true;
        internal int Recoveries => (stream as ResumeStream)?.Restored ?? 0;
        internal bool Reconnect(TcpClient replacement) =>
            Failure == null && !FinishReceived && stream is ResumeStream link && link.Offer(replacement.GetStream());
        readonly byte slot;
        readonly long limit;
        readonly bool room;
        readonly int players;
        long ack = -1, published = -1, finishing;
        long waitingAck = -1, waitingSince, restoredWait;
        int waitingRecoveries;
        internal volatile bool FinishReceived;
        int duplicates, disposed;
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

        // Offline slots follow the same failed-peer path as a dropped
        // connection. They never have a socket, reader, writer or fake ACK.
        internal static Peer Offline(byte player, long ticks, int players, Guid ticket, Guid credential) =>
            new Peer(player, ticks, players, ticket, credential);

        Peer(byte player, long ticks, int players, Guid ticket, Guid credential)
        {
            if (player <= 1 || player > players || ticket == Guid.Empty)
                throw new InvalidDataException("Invalid offline guest");
            room = true;
            slot = player;
            this.players = players;
            limit = Bound(ticks);
            nativeSizes = Array.Empty<int>();
            heartbeats = new BlockingCollection<uint>(NativeVoteWindow);
            LobbyCredential = credential;
            UnassignedTicket = credential == Guid.Empty ? ticket : Guid.Empty;
            Vacant = credential == Guid.Empty;
            failure = credential == Guid.Empty ? "Vacant guest" : "Lobby guest offline";
        }

        internal Peer(TcpClient client, byte player, long ticks, bool room = false, int players = MaxPlayers,
                      Guid recoveryKey = default, bool native = false, Guid lobbyCredential = default)
        {
            socket = client;
            RecoveryKey = recoveryKey;
            LobbyCredential = lobbyCredential;
            stream = recoveryKey == Guid.Empty ? (Stream)socket.GetStream() :
                new ResumeStream(socket.GetStream(), native: native, sharedPackets: native);
            hashes = new ulong[native ? NativeWindow : Window];
            if (native) nativeSizes = new int[hashes.Length];
            slot = player;
            limit = Bound(ticks);
            this.room = room;
            this.players = players;
            // Allow room for replies without extending the verification window.
            int heartbeatWindow = native ? NativeVoteWindow : VoteWindow;
            heartbeats = new BlockingCollection<uint>(heartbeatWindow);
            if (room && native) Social = new NativeSocial.Source();
            frames = new BlockingCollection<(byte[], bool, long)>(hashes.Length +
                (room ? EchoWindow + heartbeatWindow + 1 : 0) + (Social != null ? 1 : 0));
        }

        internal void Start()
        {
            if (socket == null) return;
            new Thread(() => Run(Read)) { IsBackground = true }.Start();
            new Thread(() => Run(Write)) { IsBackground = true }.Start();
        }

        internal void StartAt(long tick, ulong hash, uint request, byte[] header, byte[] packet)
        {
            if (!Native || !room || published != -1 || tick < 0 || tick >= limit)
                throw new InvalidOperationException("Invalid native return");
            firstTick = tick;
            returnDeadline = Stopwatch.GetTimestamp() + 30L * Stopwatch.Frequency;
            lastRequest = request;
            frames.Add((header, false, -1));
            Publish(tick, hash, packet);
            if (Failure != null) throw new InvalidDataException(Failure);
            Start();
        }

        void Run(Action action)
        {
            try { action(); }
            catch (Exception e) { Fail(e.Message); }
        }

        void Read()
        {
            // No second ACK can arrive while the authority is still waiting
            // for the other desktops to confirm tick zero. Give the socket
            // enough time for that barrier and delivery of the first delta.
            // Returning seats have their own deadline and never enter it.
            const int openingReadMs = StartAckMs + 5000;
            int liveReadMs = Native && room && returnDeadline == 0 ? stream.ReadTimeout : 0;
            bool opening = liveReadMs > 0 && liveReadMs < openingReadMs;
            if (opening) stream.ReadTimeout = openingReadMs;
            // Read the tag, tick and hash of a native ACK in one socket read
            // when available. The sole reader keeps this buffer across
            // reconnects. The writer and history still use the original stream.
            var r = new BinaryReader(Native ? new BufferedStream(stream, 4096) : stream);
            while (VerifiedTick < limit - 1)
            {
                byte message = r.ReadByte();
                if (ReturnExpired()) return;
                if (message == LeaveSeat)
                {
                    // A normal network interruption never releases the slot.
                    // Finish any queued frames before acknowledging departure.
                    if (slot <= 1 || !room || !Native || ReleaseGuest == null || VerifiedTick < 0)
                        throw new InvalidDataException("Unexpected guest departure");
                    if (Ending) continue; // A natural end still needs its ordinary final receipt.
                    if (!QueueFrame(BitConverter.GetBytes(LeaveHeader), true, LeaveTick))
                        throw new InvalidDataException("Frame queue full");
                    return;
                }
                if (message == DisplayAlive && Native && room)
                {
                    long latest = Interlocked.Read(ref published);
                    long applied = VerifiedTick;
                    if (Interlocked.Read(ref finishing) > 0 || latest == limit - 1 ||
                        (applied >= 0 && applied < latest))
                        continue; // liveness only, never an ACK, input, or extension of the frame window
                    throw new InvalidDataException("Unexpected display heartbeat");
                }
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
                    long previous = VerifiedTick;
                    if (tick != (previous < 0 ? firstTick : previous + 1) || tick > latest || hash != hashes[tick % hashes.Length]
                        || (message == VerifiedWithEcho && (!room || !EchoDue(tick, limit))))
                        throw new InvalidDataException("Invalid acknowledgement");
                    // Retire bytes before releasing this ring slot to Publish.
                    if (nativeSizes != null)
                    {
                        Interlocked.Add(ref nativeBytes, -nativeSizes[tick % hashes.Length]);
                        (stream as ResumeStream)?.Retire(tick);
                    }
                    if (opening && tick == 1) stream.ReadTimeout = liveReadMs;
                    if (Native)
                    {
                        // A real receipt and a display deadline must have one
                        // winner. Never revive an expired generation.
                        lock (inputGate)
                        {
                            if (Failure != null || ReturnExpired()) return;
                            Interlocked.Exchange(ref ack, tick);
                        }
                    }
                    else Interlocked.Exchange(ref ack, tick);
                    if (message == VerifiedWithEcho && latest < limit - 1 && !QueueFrame(Echo(tick)))
                        throw new InvalidDataException("Room reply queue full");
                    continue;
                }
                if (message == NativeSocial.Message && Social != null && VerifiedTick >= 0)
                {
                    Social.Read(r);
                    continue;
                }
                bool timed = message == TimedInput && Native;
                if (!timed && message != Input) throw new InvalidDataException("Unknown client message");
                if (VerifiedTick < 0) throw new InvalidDataException("Input before start verification");
                int age = timed ? r.ReadInt32() : 0;
                uint id = r.ReadUInt32();
                ushort kind = r.ReadUInt16();
                if ((uint)age > MaxQueuedMs || (timed && kind == (ushort)CmdKind.ChooseMayor))
                    throw new InvalidDataException("Invalid queued input");
                var data = ReadOrder(r, (CmdKind)kind, room, Native);
                lock (inputGate)
                {
                    if (Failure != null) return;
                    if (id == 0) throw new InvalidDataException("Request gap");
                    if (id <= lastRequest)
                    {
                        Interlocked.Increment(ref duplicates);
                        continue;
                    }
                    if (id != lastRequest + 1) throw new InvalidDataException("Request gap");
                    lastRequest = id;
                }
                // HUD orders stay queued during a paused vote. A full HUD
                // queue cannot prevent this seat from casting its ballot.
                var cmd = new NetCommand { Player = slot, Kind = kind, Seq = id, Data = data };
                if (kind == (ushort)CmdKind.ChooseMayor)
                {
                    if (Interlocked.CompareExchange(ref pendingMayor, cmd, null) != null)
                        throw new InvalidDataException("Vote queue full");
                }
                else
                {
                    // Estimate order on the authority's clock. A local queue
                    // delay never changes tick eligibility or reverses a FIFO.
                    if (Native) cmd.IssueTime = lastClick = Math.Max(lastClick, inputClock.ElapsedMilliseconds - age);
                    if (!pending.TryAdd((cmd, VerifiedTick))) throw new InvalidDataException("Input queue full");
                }
            }
        }

        void Write()
        {
            foreach (var frame in frames.GetConsumingEnumerable())
            {
                if (Failure != null) return;
                if (Native && stream is ResumeStream link) link.WritePacket(frame.Data, frame.Tick);
                else stream.Write(frame.Data, 0, frame.Data.Length);
                if (frame.Tick == LeaveTick)
                {
                    ReleaseGuest(slot - 1, this);
                    return;
                }
                if (frame.Tick == SocialTick) Volatile.Write(ref socialQueued, 0);
                // A concurrently queued reply can no longer be read after
                // the client has received the final authoritative frame.
                if (frame.Final) return;
            }
        }

        internal bool CanSendSocial => Social != null && Volatile.Read(ref socialQueued) == 0 &&
            frames.Count <= 2 && Failure == null && !Ending && !Reconnecting && VerifiedTick >= 0;

        internal bool SendSocial(byte[] packet)
        {
            if (!CanSendSocial || Interlocked.CompareExchange(ref socialQueued, 1, 0) != 0) return false;
            if (QueueFrame(packet, tick: SocialTick)) return true;
            Volatile.Write(ref socialQueued, 0);
            return false;
        }

        // Only the simulation thread drains the FIFO. Fix the scheduling
        // reference at receipt, using the last verified tick for that seat.
        // Time already spent in transit counts towards the chosen delay.
        internal int PendingAtBoundary => pending.Count + (held.Order == null ? 0 : 1);

        internal NetCommand Peek(long tick, int delay)
        {
            if (Failure != null || (held.Order == null && !pending.TryTake(out held))) return null;
            if (delay > 0 && tick < held.Seen + 1 + delay) return null;
            return held.Order;
        }

        internal NetCommand Take(long tick = 0, int delay = 0)
        {
            var order = Peek(tick, delay);
            if (order != null) held = default;
            return order;
        }

        internal NetCommand TakeVote() => Failure == null ? Interlocked.Exchange(ref pendingMayor, null) : null;

        internal bool? TakePause()
        {
            var state = Social?.TakePause();
            return state.HasValue && VerifiedTick >= 0 && Failure == null && !Reconnecting && !Ending ? state : null;
        }

        internal void RejectMayorVote() => Fail("Invalid mayor vote");
        internal void GuestDeparted()
        {
            lock (inputGate)
            {
                Fail("Guest left the room");
                // Any later admission belongs to a new person, including
                // when their first checkpoint fails and they have to retry.
                lastRequest = 0;
            }
        }

        internal void ExpireStart()
        {
            lock (inputGate)
                if (Native && firstTick == 0 && VerifiedTick < 0) Fail("Start acknowledgement timeout");
        }

        // A recovered socket can answer save and voting heartbeats even
        // when its display thread never applies the checkpoint. Give the
        // first real ACK its own deadline, including during a pause.
        internal void ExpireReturn(long now)
        {
            if (returnDeadline == 0 || now < returnDeadline) return;
            lock (inputGate)
                if (VerifiedTick < 0) Fail("Return acknowledgement timeout");
        }

        bool ReturnExpired()
        {
            if (returnDeadline == 0 || VerifiedTick >= 0) return false;
            ExpireReturn(Stopwatch.GetTimestamp());
            return Failure != null;
        }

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
            if (!QueueFrame(packet.ToArray(), true)) Fail("Frame queue full");
        }

        // The socket reader answers heartbeats even if the foreground no
        // longer applies frames. Only time waits for a *missing* frame ACK.
        // A vote after the offer was applied has no time limit. Keep the
        // same observation across the short bursts between automatic holds.
        internal bool DisplayExpired(long now)
        {
            if (!Native || !room) return false;
            lock (inputGate)
            {
                if (Failure != null) return true;
                long seen = VerifiedTick;
                if (seen < 0 || seen >= Interlocked.Read(ref published))
                {
                    waitingAck = -1; // The first ACK has its own deadline.
                    return false;
                }
                if (waitingAck != seen)
                {
                    waitingAck = seen;
                    waitingSince = now;
                    waitingRecoveries = Recoveries;
                    restoredWait = 0;
                    return false;
                }
                long elapsed = now - waitingSince;
                long idle = NativeIdleMs * Stopwatch.Frequency / 1000;
                // Restore commits the new stream before its reader can apply
                // a replayed ACK. Allow one short drain for this ACK position.
                // Neither another recovery nor a heartbeat may renew it.
                if (restoredWait == 0)
                {
                    long latestRestore = idle + RoomProbe.RecoveryGraceMs * Stopwatch.Frequency / 1000;
                    if (Reconnecting)
                    {
                        if (elapsed < latestRestore) return false;
                    }
                    else
                    {
                        int restored = Recoveries;
                        long drain = 5L * Stopwatch.Frequency;
                        if (restored != waitingRecoveries && elapsed > idle - drain)
                            restoredWait = Math.Min(elapsed, latestRestore) + drain;
                        waitingRecoveries = restored;
                    }
                }
                if (elapsed < Math.Max(idle, restoredWait)) return false;
                Fail("Display acknowledgement timeout");
                return true;
            }
        }

        internal void SaveHeartbeat(bool paused = false, bool manual = false, bool waitingForDisplay = false)
        {
            if (Failure != null || ReturnExpired()) return;
            long latest = Interlocked.Read(ref published);
            if (!room || latest < 0 || latest >= limit - 1) return;
            if (paused && !manual && waitingForDisplay)
            {
                if (DisplayExpired(Stopwatch.GetTimestamp())) return;
            }
            else Interlocked.Exchange(ref waitingAck, -1);
            if (!heartbeats.TryAdd(++voteSerial)) { Fail("Save reply timeout"); return; }
            using var packet = new MemoryStream();
            using var writer = new BinaryWriter(packet);
            writer.Write(!paused ? SavingHeader : manual && Native ? ManualPauseHeader : PauseHeader);
            writer.Write(voteSerial);
            if (!QueueFrame(packet.ToArray())) Fail("Frame queue full");
        }

        internal void VoteHeartbeat(int round, int votedMask, int activeMask)
        {
            if (Failure != null || ReturnExpired()) return;
            long latest = Interlocked.Read(ref published);
            if (!room || latest < 0 || latest >= limit - 1 ||
                !ValidVoteWait(round, votedMask, activeMask, players) || (activeMask & (1 << (slot - 1))) == 0)
                throw new InvalidDataException("Invalid voting heartbeat");
            if (DisplayExpired(Stopwatch.GetTimestamp())) return;
            if (!heartbeats.TryAdd(++voteSerial)) { Fail("Voting reply timeout"); return; }
            using var packet = new MemoryStream();
            using var writer = new BinaryWriter(packet);
            writer.Write(VoteWaitHeader);
            writer.Write(round);
            writer.Write((byte)votedMask);
            writer.Write((byte)activeMask);
            writer.Write(voteSerial);
            if (!QueueFrame(packet.ToArray())) Fail("Frame queue full");
        }

        internal void Publish(long tick, ulong hash, byte[] frame)
        {
            if (Failure != null || ReturnExpired()) return;
            long previous = VerifiedTick;
            if (tick - (previous < 0 ? firstTick - 1 : previous) > hashes.Length) { Fail("Verification window full"); return; }
            if (nativeSizes != null)
            {
                if (frame.Length > (tick == firstTick ? NativePacket.MaxStartBytes : NativePacket.MaxPacketBytes) ||
                    Interlocked.Add(ref nativeBytes, frame.Length) > NativePacket.WindowBytes)
                {
                    Fail("原生状态帧待确认数据超出限制。");
                    return;
                }
                nativeSizes[tick % hashes.Length] = frame.Length;
            }
            hashes[tick % hashes.Length] = hash;
            Interlocked.Exchange(ref published, tick);
            if (!QueueFrame(frame, tick == limit - 1, tick)) Fail("Frame queue full");
        }

        bool QueueFrame(byte[] packet, bool final = false, long tick = -1)
        {
            // A reader may retire its own native connection after the
            // publisher checked Failure, including during a save heartbeat.
            try { return frames.TryAdd((packet, final, tick)); }
            catch (InvalidOperationException) when (Volatile.Read(ref disposed) != 0) { return false; }
        }

        void Fail(string reason)
        {
            // Freeze the input high-water mark before a new process can
            // inherit it. No read or write of the socket occurs in this lock.
            lock (inputGate)
                if (Interlocked.CompareExchange(ref failure, reason, null) != null) return;
            // Wake the old client immediately, even when no more frames
            // are due. Closing a congested socket must never stall the world.
            if (Native && Volatile.Read(ref disposed) == 0)
                ThreadPool.QueueUserWorkItem(_ => Run(Dispose));
        }

        public void Dispose()
        {
            if (Interlocked.Exchange(ref disposed, 1) != 0 || socket == null) return;
            frames.CompleteAdding();
            while (frames.TryTake(out _)) { }
            socket.Close();
            stream.Dispose();
        }
    }
}
