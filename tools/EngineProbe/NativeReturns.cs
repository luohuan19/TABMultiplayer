using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using NetCommand = TABMP.Net.NetCommand;
using Peer = TABMP.MP.AuthorityWire.Peer;
using static TABMP.MP.AuthorityWire;

namespace TABMP.MP;

// An explicitly enabled, native-room-only admission path. Socket recovery
// keeps the existing Peer and byte offsets. A new process can start only
// after that Peer has permanently failed, at a new state boundary.
internal sealed class NativeReturns
{
    static readonly byte[] Purpose = Encoding.ASCII.GetBytes("TABMP/v4/return-seat");
    static readonly byte[] Boundary = Encoding.ASCII.GetBytes("TABMP/v4/return-frame");
    const uint Magic = 0x31524254;
    const int HeaderSize = 4 + 8 + 8 + 4 + 4 + 1;
    const byte Paused = 1, Voted = 2;

    // The initial admission uses fresh nonces on both sides. Retain only
    // this separate seat capability. Never persist the live stream key.
    internal static Guid Credential(Guid key, int slot)
    {
        if (key == Guid.Empty || slot < 1 || slot > MaxPlayers)
            throw new InvalidDataException("缺少回席凭证。");
        return RoomProbe.RecoveryKey(key, Purpose, Array.Empty<byte>(), (ulong)slot, null);
    }

    static byte[] Header(Guid key, long tick, ulong hash, uint sequence, uint request, bool paused, bool voted)
    {
        using var output = new MemoryStream(HeaderSize + RoomProbe.MacSize);
        using var w = new BinaryWriter(output);
        w.Write(Magic);
        w.Write(tick);
        w.Write(hash);
        w.Write(sequence);
        w.Write(request);
        w.Write((byte)((paused ? Paused : 0) | (voted ? Voted : 0)));
        w.Write(RoomProbe.Mac(key, RoomProbe.Step.Result, output.ToArray(), Boundary, 0, null));
        return output.ToArray();
    }

    internal static long ReadHeader(BinaryReader input, Guid key, long limit, out ulong hash,
                                     out uint sequence, out uint request, out bool paused, out bool voted)
    {
        byte[] header = input.ReadBytes(HeaderSize);
        if (header.Length != HeaderSize ||
            !RoomProbe.Matches(input.ReadBytes(RoomProbe.MacSize),
                RoomProbe.Mac(key, RoomProbe.Step.Result, header, Boundary, 0, null)))
            throw new InvalidDataException("无法验证云端回席状态。");
        using var r = new BinaryReader(new MemoryStream(header, false));
        uint magic = r.ReadUInt32();
        long tick = r.ReadInt64();
        hash = r.ReadUInt64();
        sequence = r.ReadUInt32();
        request = r.ReadUInt32();
        byte flags = r.ReadByte();
        if (magic != Magic || tick < 0 || tick >= limit || flags > (Paused | Voted))
            throw new InvalidDataException("云端回席状态无效。");
        paused = (flags & Paused) != 0;
        voted = (flags & Voted) != 0;
        return tick;
    }

    sealed class Return
    {
        internal Peer Old;
        internal Guid StreamKey;
        internal TcpClient Socket;
    }

    readonly object gate = new object();
    readonly object ticketWriter = new object();
    readonly Guid[] credentials = new Guid[MaxPlayers];
    readonly Action<int> admitted;
    readonly Func<int, Guid> reissue;
    readonly Return[] waiting = new Return[MaxPlayers];
    readonly TcpClient[] confirming = new TcpClient[MaxPlayers];
    Peer[] peers;
    long limit;
    int count;
    bool closed, stopping, savingEmpty, lobbyExpired;
    internal bool Pending => Volatile.Read(ref count) > 0;
    internal string LastFailure { get; private set; }
    internal bool DropIn => reissue != null;

    internal NativeReturns(Action<int> admitted = null, Func<int, Guid> reissue = null)
    {
        if ((admitted == null) != (reissue == null)) throw new ArgumentException("Incomplete guest ticket service");
        this.admitted = admitted;
        this.reissue = reissue;
    }

    internal void Open(Peer[] slots, long ticks)
    {
        if (peers != null || slots.Length < 1 || slots.Length > MaxPlayers || !RoomProbe.ValidLimit(ticks))
            throw new InvalidOperationException("Invalid native room");
        peers = slots;
        limit = ticks;
        for (int i = 0; i < peers.Length; i++)
        {
            if (!peers[i].Native) throw new InvalidOperationException("Native room required");
            if (DropIn && i > 0) peers[i].ReleaseGuest = ReleaseGuest;
            if (peers[i].Vacant && (!DropIn || i == 0))
                throw new InvalidOperationException("Vacant guests require a ticket service");
            credentials[i] = peers[i].Vacant ? peers[i].UnassignedTicket :
                peers[i].LobbyCredential != Guid.Empty ? peers[i].LobbyCredential :
                Credential(peers[i].RecoveryKey, i + 1);
        }
    }

    // Runs only on the leaving guest's writer, after sending the terminal
    // acknowledgement. Never hold the gate or the engine thread across the
    // new ticket's password binding and atomic publication. If publication
    // fails the old ticket and the old return credential both stay retired.
    void ReleaseGuest(int index, Peer generation)
    {
        lock (gate)
        {
            if (!ReferenceEquals(peers[index], generation)) return;
            credentials[index] = Guid.Empty;
            // Distinguish an explicit departure from a failed connection
            // immediately. The gateway cannot assign the slot until its
            // new private ticket is published.
            generation.Vacant = true;
            generation.GuestDeparted();
            if (closed || stopping || generation.Ending) return;
        }
        Guid ticket;
        // If several guests depart together, use at most one core for
        // password binding. No admission, save or simulation takes this lock.
        lock (ticketWriter)
        {
            lock (gate)
                if (closed || stopping) return;
            ticket = reissue(index + 1);
        }
        lock (gate)
        {
            if (closed || stopping || !ReferenceEquals(peers[index], generation)) return;
            credentials[index] = ticket;
        }
    }

    internal Guid Select(int index, bool joining, out Peer generation, out bool returning) =>
        Select(index, joining, out generation, out returning, out _);

    // A live stream, an offline player and a vacant seat have three distinct
    // credentials. Remember the exact generation until proof confirmation.
    internal Guid Select(int index, bool joining, out Peer generation, out bool returning, out bool lateJoin)
    {
        lock (gate)
        {
            generation = peers[index];
            returning = !joining || generation.Failure != null;
            lateJoin = returning && generation.Vacant;
            return returning ? credentials[index] : generation.RecoveryKey;
        }
    }

    internal bool Available(int index, Peer generation, bool returning, Guid proof = default)
    {
        lock (gate)
            return !closed && !savingEmpty && ReferenceEquals(peers[index], generation) && waiting[index] == null &&
                   // End markers can be in flight across a broken socket.
                   // Only its original process may recover that same stream.
                   (returning ? credentials[index] != Guid.Empty && (proof == Guid.Empty || credentials[index] == proof) &&
                                !stopping && (!lobbyExpired || confirming[index] != null) &&
                                !generation.Ending && generation.Failure != null :
                    generation.Failure == null && !generation.FinishReceived &&
                    generation.VerifiedTick < Bound(limit) - 1);
    }

    // Stop *new* admissions at the original lobby deadline. A proof that
    // already reserved its place can still finish and acknowledge tick zero.
    internal void SetLobbyExpired(bool expired)
    {
        lock (gate) lobbyExpired = expired;
    }

    // A return proves ownership before the server writes its Ready status.
    // Reserve this small gap too: closing the empty room after acknowledging
    // the proof but before Enqueue would strand an already admitted seat.
    internal bool BeginConfirmation(int index, Peer generation, TcpClient socket, Guid proof = default)
    {
        lock (gate)
        {
            if (confirming[index] != null || !Available(index, generation, true, proof)) return false;
            confirming[index] = socket;
            return true;
        }
    }

    internal void CancelConfirmation(int index, TcpClient socket)
    {
        lock (gate)
            if (confirming[index] == socket) confirming[index] = null;
    }

    internal bool Enqueue(int index, Peer generation, Guid streamKey, TcpClient socket)
    {
        bool guest;
        lock (gate)
        {
            if (confirming[index] != null && confirming[index] != socket) return false;
            bool available = Available(index, generation, true);
            confirming[index] = null;
            if (!available) return false;
            guest = generation.Vacant;
            if (guest)
            {
                // The client stores this on signed admission, before loading
                // the first checkpoint. Even if that load fails only its new
                // recall credential may retry the same slot.
                credentials[index] = Credential(streamKey, index + 1);
                generation.Vacant = false;
            }
            waiting[index] = new Return { Old = generation, StreamKey = streamKey, Socket = socket };
            count++;
        }
        if (guest) admitted(index + 1);
        return true;
    }

    // Called on the authority thread after publishing K and before taking
    // any orders for K+1, including when K is held for a pause or election.
    // Capture one shared immutable packet for all waiting seats. A failed
    // capture or slow return affects only the seats requesting a checkpoint.
    internal int Apply(long tick, ulong hash, uint sequence, Func<byte[]> checkpoint,
                       bool paused = false, byte[] candidates = null, int votedMask = 0)
    {
        if (!Pending) return 0;
        byte[] packet = null;
        int joined = 0;
        bool attempted = false;
        for (int i = 0; i < peers.Length; i++)
        {
            Return entry;
            lock (gate) entry = waiting[i];
            if (entry == null) continue;
            Peer replacement = null;
            bool installed = false;
            try
            {
                // A process can leave while a save is still in progress.
                // Its dead connection must not reserve a fresh generation
                // or make the other players wait for another recovery grace.
                if (entry.Socket.Client.Poll(0, SelectMode.SelectRead) && entry.Socket.Available == 0) continue;
                if (!attempted)
                {
                    attempted = true;
                    LastFailure = null;
                    if (tick < 0 || tick >= Bound(limit) || votedMask < 0 ||
                        votedMask >= 1 << peers.Length || (votedMask != 0 && candidates == null))
                        throw new InvalidDataException("Invalid return boundary");
                    byte[] data = checkpoint();
                    if (data == null || data.Length == 0)
                        throw new InvalidDataException("Missing native checkpoint");
                    packet = NativePacket.Append(Complete(tick, hash, new List<NetCommand>(), candidates),
                                                 tick, hash, data, checkpoint: true);
                }
                if (packet == null) continue;
                uint request = entry.Old.LastRequest;
                byte[] prefix = Header(entry.StreamKey, tick, hash, sequence, request,
                                       paused, (votedMask & (1 << i)) != 0);
                replacement = new Peer(entry.Socket, (byte)(i + 1), limit, room: true, players: peers.Length,
                                       recoveryKey: entry.StreamKey, native: true);
                if (DropIn && i > 0) replacement.ReleaseGuest = ReleaseGuest;
                lock (gate)
                {
                    if (closed || stopping || !ReferenceEquals(peers[i], entry.Old) || entry.Old.Ending) continue;
                    replacement.StartAt(tick, hash, request, prefix, packet);
                    Volatile.Write(ref peers[i], replacement);
                    installed = true;
                    joined++;
                }
                // A retiring writer may still be waiting on a slow stream.
                // Never join it synchronously on the simulation thread.
                ThreadPool.QueueUserWorkItem(old => ((Peer)old).Dispose(), entry.Old);
            }
            catch (Exception e) { LastFailure = e.GetType().Name; }
            finally
            {
                lock (gate)
                {
                    if (waiting[i] == entry) { waiting[i] = null; count--; }
                }
                if (!installed)
                {
                    if (replacement != null) replacement.Dispose();
                    else entry.Socket.Close();
                }
            }
        }
        return joined;
    }

    // Called only under gate. A successful first handshake is insufficient:
    // the new process must retain its place while applying the checkpoint.
    bool Empty()
    {
        if (closed || stopping || savingEmpty || count != 0 || peers == null) return false;
        for (int i = 0; i < peers.Length; i++)
            if (peers[i].Failure == null || confirming[i] != null) return false;
        return true;
    }

    // Do not hold gate across engine or file I/O. If the final save fails
    // the existing return credentials can immediately be used again.
    internal bool TryBeginEmptySave()
    {
        lock (gate)
        {
            if (!Empty()) return false;
            savingEmpty = true;
            return true;
        }
    }

    internal void EndEmptySave(bool success)
    {
        lock (gate)
        {
            if (!savingEmpty) throw new InvalidOperationException("No empty-room save in progress");
            savingEmpty = false;
            if (success) closed = true;
        }
    }

    // An explicit empty-room abandonment must race neither a queued
    // return nor its installation on the next authority boundary.
    internal bool TryCloseEmpty()
    {
        lock (gate)
        {
            if (!Empty()) return false;
            closed = true;
            return true;
        }
    }

    // No new world boundary exists during the final drain. An original
    // process can still reconnect to finish receiving its last packet.
    internal void StopReturns() => Stop(false);
    internal void Close() => Stop(true);

    void Stop(bool shutdown)
    {
        lock (gate)
        {
            stopping = true;
            if (shutdown) closed = true;
            for (int i = 0; i < waiting.Length; i++)
            {
                waiting[i]?.Socket.Close();
                waiting[i] = null;
            }
            count = 0;
        }
    }
}
