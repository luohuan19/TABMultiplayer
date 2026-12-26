using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Threading;
using DXVision;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// Exercise a real engine per seat in the isolated diagnostic build. The stock
// replay loader is used only for the common initial world, never for inputs.
public sealed partial class Session
{
    Action<CmdKind, byte[]> ProbeSubmit;
    static readonly bool PlayerRoom = Environment.GetEnvironmentVariable("TABMP_AUTHORITY_ROOM") == "1";
    sealed class LobbyCancelled : OperationCanceledException { }

    internal void RunAuthorityProbe(DXGame game, long limit)
    {
        int slot = int.Parse(Environment.GetEnvironmentVariable("TABMP_PROBE_SLOT"));
        int players = int.Parse(Environment.GetEnvironmentVariable("TABMP_PROBE_PLAYERS"));
        if (players < (PlayerRoom ? 1 : 2) || players > AuthorityWire.MaxPlayers || slot < 0 || slot > players ||
            (PlayerRoom && slot != 0) ||
            !Replaying || Coop || _refHashes.Count != 0 || _refCmds.Count != 0 ||
            Lock.NextTick != 0 || _lastTick != AuthorityWire.Bound(limit) - 1 || EndGame.Active)
            throw new InvalidOperationException("Expected an empty, tick-zero authority run");

        string room = Path.GetDirectoryName(_recDir);
        var loaded = Checksum.Take(-1);
        File.WriteAllBytes(Path.Combine(_runDir, "probe-loaded.bin"), Checksum.Serialize(loaded));
        byte[] initial = StartingWorld(loaded);
        Log.Info($"AUTH READY slot={slot} players={players} start={loaded.Hash:X16}");
        Log.Info($"AUTH ENGINE slot={slot} optimized={ReplayClock.Optimize} workers={AuthorityBenchmark.Workers}");
        try
        {
            if (slot == 0) limit = Serve(game, room, players, initial, limit);
            else Follow(game, room, slot, players, initial, limit);
        }
        catch (LobbyCancelled)
        {
            Log.Info("AUTH LOBBY CANCELLED");
            Diag.Shutdown("host cancelled the lobby");
            Environment.Exit(20);
            return;
        }

        NullPlatform.Report();
        ProbeRecording.Replayed(this);
        _w.Flush();
        End("authority probe complete");
        Log.Info($"AUTH COMPLETE ticks={limit} slot={slot}");
        Diag.Shutdown("authority probe complete");
        Environment.Exit(0);
    }

    // Production totals can still be transient after loading. Require identical
    // files, entity IDs, types, positions and next ID up front. Verify the full
    // checksum (including production) on tick zero before applying any input.
    byte[] StartingWorld(Checksum.Snapshot loaded)
    {
        using var hash = SHA256.Create();
        using var data = new MemoryStream();
        using var w = new BinaryWriter(data);
        // Seat bundles are usable only with the same diagnostic Mod binary.
        w.Write(typeof(Session).Module.ModuleVersionId.ToByteArray());
        w.Write(typeof(DXGame).Module.ModuleVersionId.ToByteArray());
        foreach (var name in new[] { "header.txt", "session.zxsav", "session.zxcheck", "start.bin", "grid.bin" })
        {
            using var input = File.OpenRead(Path.Combine(_recDir, name));
            w.Write(hash.ComputeHash(input));
        }
        w.Write(loaded.Count);
        w.Write(loaded.EntityHash);
        w.Write(loaded.Globals[0]);
        return hash.ComputeHash(data.ToArray());
    }

    ulong AuthorityStep(DXGame game, long tick, List<NetCommand> orders)
    {
        if (Lock.NextTick != tick || !LockstepRunning || !ReferenceEquals(game, DXGame.Current))
            throw new InvalidOperationException("Authority engine stopped");
        Lock.Preload(new Dictionary<long, List<NetCommand>> { [tick] = orders }, tick);
        Driver.OnFrame(game);
        Engine.WaitForGameLogic.Invoke(game, null);
        if (Driver.TicksRun != tick + 1 || Lock.NextTick != tick + 1 || Lock.CanRun(tick + 1))
            throw new InvalidOperationException($"Expected exactly one tick at {tick}");

        // Deferred work and the checksum are delivered on the following frame.
        // The next tick is still locked: it cannot start physics or take input.
        Driver.OnFrame(game);
        Engine.WaitForGameLogic.Invoke(game, null);
        var state = Checksum.Get(tick);
        if (state == null || Driver.TicksRun != tick + 1 || Driver.DeferredRanFor != tick + 1 ||
            _compared != tick + 1 || EndGame.Active)
            throw new InvalidOperationException($"Incomplete boundary at {tick}");
        if (tick == 0)
            File.WriteAllBytes(Path.Combine(_runDir, "probe-start.bin"), Checksum.Serialize(state));
        return state.Hash;
    }

    static string TicketPath(string room, int slot) => Path.Combine(room, $"seat-{slot}.txt");

    static void WaitFor(Func<bool> ready, int timeout)
    {
        var elapsed = Stopwatch.StartNew();
        while (!ready())
        {
            if (elapsed.ElapsedMilliseconds >= timeout) throw new TimeoutException("Authority probe timeout");
            Thread.Sleep(10);
        }
    }

    static IDisposable Lobby(string room, AuthorityWire.Peer[] peers, byte[] initial, long limit)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        var tickets = new Guid[peers.Length];
        bool retain = false;
        listener.Start(PlayerRoom ? AuthorityWire.MaxPlayers * 4 : peers.Length);
        try
        {
            int port = ((IPEndPoint)listener.LocalEndpoint).Port;
            string password = null;
            if (PlayerRoom && !string.IsNullOrEmpty(CloudDirectory) &&
                Environment.GetEnvironmentVariable("TABMP_CLOUD_PRIVATE") == "1")
            {
                string path = Path.Combine(CloudDirectory, "password");
                password = File.ReadAllText(path, MarkerEncoding);
                File.Delete(path);
                if (string.IsNullOrEmpty(password)) throw new InvalidDataException("Missing room password");
            }
            for (int i = 0; i < peers.Length; i++)
            {
                tickets[i] = Guid.NewGuid();
                string ticket = TicketPath(room, i + 1);
                File.WriteAllLines(ticket + ".tmp", new[] { port.ToString(), tickets[i].ToString() });
                if (password != null) tickets[i] = RoomPassword.Bind(tickets[i], password);
                File.Move(ticket + ".tmp", ticket);
            }
            bool managed = PlayerRoom && !string.IsNullOrEmpty(CloudDirectory);
            string vacant = Path.Combine(room, "host.vacant");
            var clock = Stopwatch.StartNew();
            long nextCheck = 0;
            void CheckLobby()
            {
                // Cancellation and committing the last seat run on one thread.
                // A request racing with the start can never stop a live game.
                if (clock.ElapsedMilliseconds < nextCheck) return;
                nextCheck = clock.ElapsedMilliseconds + 100;
                string request = Path.Combine(CloudDirectory, "cancel.request");
                if (!File.Exists(request)) return;
                try
                {
                    if (new FileInfo(request).Length != 1 || File.ReadAllText(request, MarkerEncoding) != "1") return;
                }
                catch (FileNotFoundException) { return; }
                Mark(Path.Combine(CloudDirectory, "cancelled"), "1");
                throw new LobbyCancelled();
            }
            int joined = 0;
            void HostLeft()
            {
                joined--;
                Mark(vacant, "1");
                Log.Info($"AUTH LOBBY HOST LEFT joined={joined}/{peers.Length}");
            }
            void Admitted(int slot)
            {
                joined++;
                File.Delete(TicketPath(room, slot));
                if (managed && slot == 1) File.Delete(vacant);
                Log.Info($"AUTH ADMITTED slot={slot} joined={joined}/{peers.Length}");
            }
            if (PlayerRoom)
                AuthorityWire.AdmitRoom(listener, tickets, peers, SimContext.SessionSeed, initial, limit, Admitted,
                    recover: true, checkLobby: managed ? CheckLobby : null, hostLeft: managed ? HostLeft : null);
            else
                AdmitLoopback(listener, tickets, peers, initial, limit, Admitted);
            foreach (var peer in peers) peer.Start();
            if (!PlayerRoom) return null;
            var recovery = AuthorityWire.KeepListening(listener, peers, SimContext.SessionSeed, initial, limit);
            retain = true;
            return recovery;
        }
        finally { if (!retain) listener.Stop(); }
    }

    static void AdmitLoopback(TcpListener listener, Guid[] tickets, AuthorityWire.Peer[] peers,
                              byte[] initial, long limit, Action<int> admitted)
    {
        var clock = Stopwatch.StartNew();
        int joined = 0;
        while (joined < peers.Length)
        {
            if (clock.ElapsedMilliseconds >= AuthorityWire.LobbyMs) throw new TimeoutException("Room expired");
            WaitFor(listener.Pending, AuthorityWire.LobbyMs - (int)clock.ElapsedMilliseconds);
            var socket = listener.AcceptTcpClient();
            int index;
            try
            {
                AuthorityWire.Configure(socket);
                WaitFor(() => socket.Available >= 68 ||
                    (socket.Available == 0 && socket.Client.Poll(0, SelectMode.SelectRead)),
                    Math.Min(4000, AuthorityWire.LobbyMs - (int)clock.ElapsedMilliseconds));
                index = AuthorityWire.Identify(socket, tickets, SimContext.SessionSeed, initial, limit);
                if (peers[index] != null) throw new InvalidDataException("Seat already occupied");
            }
            catch (Exception e) when (e is IOException || e is SocketException ||
                                      e is InvalidDataException || e is TimeoutException)
            {
                socket.Close();
                Log.Warn("AUTH REJECT " + e.GetType().Name);
                continue;
            }
            peers[index] = new AuthorityWire.Peer(socket, (byte)(index + 1), limit);
            joined++;
            admitted(index + 1);
        }
    }

    static void ReportElapsed(Stopwatch clock, long ticks)
    {
        Log.Info($"CLOCK PROBE tick={ticks} advanced={ticks} elapsedMs={clock.ElapsedMilliseconds}");
    }

    static void PaceAuthority(Stopwatch clock, ref double due, AuthorityPacing pacing, long tick, bool physics)
    {
        double wake = pacing?.WakeAt(tick, physics, due, clock.Elapsed.TotalMilliseconds) ?? due;
        while (clock.Elapsed.TotalMilliseconds < wake) Thread.Sleep(1);
        double now = clock.Elapsed.TotalMilliseconds;
        if (now - due > 100) due = now;
        due += 1000.0 / 30;
    }

    long Serve(DXGame game, string room, int players, byte[] initial, long limit)
    {
        var peers = new AuthorityWire.Peer[players];
        try
        {
            using var listener = Lobby(room, peers, initial, limit);
            using var csv = limit == 0 ? null : new StreamWriter(Path.Combine(_runDir, "progress.csv"));
            using var journal = limit == 0 ? null : new BinaryWriter(File.Create(Path.Combine(_runDir, "commands.bin")));
            limit = AuthorityWire.Bound(limit);
            bool finished = false;
            uint sequence = 0;
            int delay = 0;
            if (PlayerRoom)
            {
                string setting = Environment.GetEnvironmentVariable("TABMP_CLOUD_DELAY") ?? "0";
                if (setting != "0" && setting != "3" && setting != "6" && setting != "9")
                    throw new InvalidDataException("Invalid host input delay");
                delay = int.Parse(setting);
                Log.Info($"AUTH OPTIONS delay={delay} workers={AuthorityBenchmark.Workers}");
            }
            var clock = Stopwatch.StartNew();
            double due = 0;
            var pacing = AuthorityBenchmark.Smooth ? new AuthorityPacing() : null;
            for (long tick = 0; tick < limit; tick++)
            {
                if (PlayerRoom && peers.All(p => p.Failure != null))
                {
                    if (tick > 0) SaveCloudBoundary(game, tick, true);
                    throw new IOException("All room participants disconnected");
                }
                NetCommand decision = null;
                if (PlayerRoom && tick > 0 && Mayors.RoomRound > 0)
                {
                    clock.Stop();
                    decision = WaitMayor(peers, tick);
                    clock.Start();
                    due = clock.Elapsed.TotalMilliseconds;
                }
                bool physics = pacing != null && Driver.AuthorityPhysicsDue(tick);
                PaceAuthority(clock, ref due, pacing, tick, physics);
                long begin = clock.ElapsedTicks;
                var orders = new List<NetCommand>();
                for (int i = 0; i < (decision == null ? peers.Length : 1); i++)
                {
                    var cmd = decision ?? peers[i].Take(tick, delay);
                    if (cmd == null) continue;
                    uint request = cmd.Seq;
                    cmd.IssueTime = cmd.Seq = ++sequence;
                    orders.Add(cmd);
                    Log.Info($"AUTH ACCEPT tick={tick} slot={cmd.Player} request={request} seq={sequence} kind={cmd.Kind}");
                }
                ulong hash = AuthorityStep(game, tick, orders);
                var packet = AuthorityWire.Complete(tick, hash, orders,
                    PlayerRoom && Mayors.RoomRound > 0 ? Mayors.RoomChoice(0) : null);
                pacing?.Observe(tick, physics, orders.Count != 0,
                    (clock.ElapsedTicks - begin) * 1000.0 / Stopwatch.Frequency);
                if (journal != null && orders.Count != 0)
                {
                    journal.Write(tick);
                    journal.Write((byte)0);
                    NetCommand.WriteList(journal, orders);
                }
                foreach (var peer in peers) peer.Publish(tick, hash, packet);
                csv?.WriteLine($"{tick},{clock.ElapsedMilliseconds}," + string.Join(",", peers.Select(p => p.VerifiedTick)));
                if (PlayerRoom && tick > 0 && tick + 1 < limit && tick % 5 == 0 &&
                    ControlBoundary(game, tick + 1, peers, clock))
                {
                    finished = true;
                    limit = tick + 1;
                    foreach (var peer in peers) peer.Finish(limit);
                    break;
                }
                if (tick == 0)
                {
                    WaitFor(() => peers.Any(p => p.Failure != null) || peers.All(p => p.VerifiedTick == 0), 15000);
                    if (peers.Any(p => p.Failure != null)) throw new InvalidDataException("Start verification failed");
                    Log.Info($"AUTH START verified={players} tick=0 hash={hash:X16}");
                    if (PlayerRoom && !string.IsNullOrEmpty(CloudDirectory))
                        Mark(Path.Combine(CloudDirectory, "started"), "1");
                    due = clock.Elapsed.TotalMilliseconds + 1000.0 / 30;
                }
            }
            ReportElapsed(clock, limit);
            if (pacing != null) Log.Info(pacing.Report);
            // The final drain is outside the measured simulation. A lost seat
            // invalidates this test, but does not interrupt any previous tick.
            bool Confirmed(AuthorityWire.Peer p) =>
                p.VerifiedTick == limit - 1 && (!finished || p.FinishReceived);
            try { WaitFor(() => peers.All(p => p.Failure != null || Confirmed(p)), 15000); }
            catch (TimeoutException) when (PlayerRoom)
            {
                // One expired link must not invalidate everyone else's ACKs.
                foreach (var peer in peers)
                    if (!Confirmed(peer)) peer.ExpireFinish();
            }
            for (int i = 0; i < players; i++)
            {
                var peer = peers[i];
                if (PlayerRoom) Log.Info($"AUTH RECONNECT slot={i+1} restored={peer.Recoveries}");
                Log.Info($"AUTH FINAL slot={i + 1} ack={peer.VerifiedTick} duplicates={peer.Duplicates} failure={peer.Failure ?? "none"}");
                if (!PlayerRoom && peer.Failure != null) throw new IOException(peer.Failure);
            }
            if (PlayerRoom && !peers.Any(p => p.Failure == null && Confirmed(p)))
                throw new IOException("No participant verified the final tick");
            if (PlayerRoom && !finished && !string.IsNullOrEmpty(CloudDirectory) &&
                !SaveCloudBoundary(game, limit, true))
                throw new IOException("Cloud final save failed");
            return limit;
        }
        finally
        {
            foreach (var peer in peers) peer?.Dispose();
        }
    }

    void Follow(DXGame game, string room, int slot, int players, byte[] initial, long limit)
    {
        string path = TicketPath(room, slot);
        WaitFor(() => File.Exists(path), AuthorityWire.LobbyMs);
        string[] ticket = File.ReadAllLines(path);
        using var socket = new TcpClient();
        socket.Connect(IPAddress.Loopback, int.Parse(ticket[0]));
        AuthorityWire.Configure(socket);
        AuthorityWire.Join(socket, Guid.Parse(ticket[1]), SimContext.SessionSeed, initial, limit);
        socket.ReceiveTimeout = AuthorityWire.LobbyMs;
        var r = new BinaryReader(socket.GetStream());
        var w = new BinaryWriter(socket.GetStream());
        var clock = new Stopwatch();
        uint sequence = 0, request = 0;
        var sent = new Queue<long>();
        long seen = -1;
        ProbeSubmit = (kind, data) =>
        {
            request++;
            Log.Info($"AUTH REQUEST slot={slot} request={request} seen={seen} kind={(ushort)kind}");
            sent.Enqueue(clock.ElapsedMilliseconds);
            AuthorityWire.Submit(w, request, kind, data);
            if (request == 1) AuthorityWire.Submit(w, request, kind, data);
        };
        try
        {
            for (long tick = 0; tick < limit; tick++)
            {
                var orders = AuthorityWire.Receive(r, tick, players, ref sequence, out ulong expected);
                if (tick == 0)
                {
                    if (orders.Count != 0) throw new InvalidDataException("Orders before start verification");
                    socket.ReceiveTimeout = 30000;
                    clock.Start();
                }
                if (tick == 1) socket.ReceiveTimeout = 10000;
                ulong actual = AuthorityStep(game, tick, orders);
                if (actual != expected)
                    throw new InvalidDataException($"Authority mismatch at {tick}: {actual:X16} vs {expected:X16}");
                foreach (var cmd in orders)
                    if (cmd.Player == slot)
                    {
                        long latency = clock.ElapsedMilliseconds - sent.Dequeue();
                        Log.Info($"AUTH RESPONSE seq={cmd.Seq} elapsedMs={latency}");
                    }
                AuthorityWire.Ack(w, tick, actual);
                seen = tick;
                if (slot == players && tick == limit / 3)
                {
                    long before = clock.ElapsedMilliseconds;
                    Thread.Sleep(500);
                    Log.Info($"AUTH STALL after={tick} elapsedMs={clock.ElapsedMilliseconds - before}");
                }
                if (slot == 1 && tick == limit / 3 + 3)
                    Bot.ProbeOrder(this, 0);
                else if (tick % 90 == 10 * slot && tick < limit - 60)
                    Bot.ProbeOrder(this, (int)(tick / 90 % 3));
            }
        }
        finally { ProbeSubmit = null; }
        if (sent.Count > 0) throw new InvalidDataException("Unconfirmed input at end of run");
        ReportElapsed(clock, limit);
    }
}
