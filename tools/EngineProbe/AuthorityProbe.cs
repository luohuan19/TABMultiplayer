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
    sealed class VoteAbandoned : OperationCanceledException { }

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
        // Publish only the running authority's own values, before hashing
        // the five files and before any admission ticket can be issued.
        if (PlayerRoom && ReplayClock.Native) NativeColony.PublishOpening(_recDir);
        byte[] initial = StartingWorld(loaded);
        if (ReplayClock.Native) nativeWorld = new NativeWorld(game, loaded, true);
        if (slot == 0 && PlayerRoom) CollectAfterNativeLoad();
        if (slot == 0 && ReplayClock.Native && limit != 0) FireClock.Begin(null, _runDir);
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
        catch (VoteAbandoned)
        {
            Log.Info("AUTH EMPTY VOTE ABANDONED");
            Diag.Shutdown("host discarded an empty room with an unresolved election");
            Environment.Exit(21);
            return;
        }

        if (slot == 0 && ReplayClock.Native) FireClock.Finish();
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
        if (ReplayClock.Native) w.Write(NativeWorld.Version);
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
        long first = roomTiming?.Now ?? 0;
        Driver.OnFrame(game);
        Engine.WaitForGameLogic.Invoke(game, null);
        if (Driver.TicksRun != tick + 1 || Lock.NextTick != tick + 1 || Lock.CanRun(tick + 1))
            throw new InvalidOperationException($"Expected exactly one tick at {tick}");

        // Deferred work and the checksum are delivered on the following frame.
        // The next tick is still locked: it cannot start physics or take input.
        long second = roomTiming?.Now ?? 0;
        Driver.OnFrame(game);
        Engine.WaitForGameLogic.Invoke(game, null);
        roomTiming?.Frame(first, second, Driver.LastTickMs);
        var state = Checksum.Get(tick);
        if (state == null || Driver.TicksRun != tick + 1 || Driver.DeferredRanFor != tick + 1 ||
            _compared != tick + 1 || (EndGame.Active && nativeWorld == null))
            throw new InvalidOperationException($"Incomplete boundary at {tick}");
        if (tick == 0)
            File.WriteAllBytes(Path.Combine(_runDir, "probe-start.bin"), Checksum.Serialize(state));
        AuthorityBenchmark.Snapshots?.Capture(_runDir, tick);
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

    Action awaitFirstNativeReceipt;

    void VerifyRoomStart(AuthorityWire.Peer[] peers, ulong hash)
    {
        // Unassigned native guest slots and disconnected desktops both
        // have no tick-zero ACK. They can start from a later checkpoint.
        if (nativeReturns == null)
        {
            WaitFor(() => peers.Any(p => p.Failure != null) || peers.All(p => p.VerifiedTick == 0), AuthorityWire.StartAckMs);
            if (peers.Any(p => p.Failure != null)) throw new InvalidDataException("Start verification failed");
        }
        else
        {
            try { WaitFor(() => peers.All(p => p.Failure != null || p.VerifiedTick == 0), AuthorityWire.StartAckMs); }
            catch (TimeoutException)
            {
                foreach (var peer in peers)
                    if (peer.Failure == null && peer.VerifiedTick < 0) peer.ExpireStart();
            }
            // No input can have been accepted before the first real ACK.
            // Do not run tick zero twice or write a save to recover it.
            if (!peers.Any(p => p.VerifiedTick == 0) && nativeWorld.Result == null)
                awaitFirstNativeReceipt();
            awaitFirstNativeReceipt = null;
        }
        var missing = new List<int>();
        for (int i = 0; i < peers.Length; i++)
            // An ACK followed by a disconnect is a valid start. The normal
            // empty-room hold takes over before tick one.
            if (peers[i].VerifiedTick != 0 || (nativeReturns == null && peers[i].Failure != null)) missing.Add(i + 1);
        if (missing.Count == peers.Length || missing.Count > 0 && nativeReturns == null)
            throw new InvalidDataException("Start verification failed");
        string suffix = missing.Count == 0 ? "" : " nativeOffline=" + string.Join(",", missing);
        Log.Info($"AUTH START verified={peers.Length - missing.Count} tick=0 hash={hash:X16}{suffix}");
    }

    IDisposable Lobby(string room, AuthorityWire.Peer[] peers, byte[] initial, long limit)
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
            Guid Issue(int slot, bool replacing = false)
            {
                Guid raw = Guid.NewGuid();
                Guid bound = password == null ? raw : RoomPassword.Bind(raw, password);
                string ticket = TicketPath(room, slot);
                string temp = ticket + ".tmp";
                File.WriteAllLines(temp, new[] { port.ToString(), raw.ToString() });
                if (replacing && File.Exists(ticket)) File.Replace(temp, ticket, null);
                else File.Move(temp, ticket);
                return bound;
            }
            for (int i = 0; i < peers.Length; i++) tickets[i] = Issue(i + 1);
            bool managed = PlayerRoom && !string.IsNullOrEmpty(CloudDirectory);
            bool dropIn = managed && ReplayClock.Native && password != null &&
                          Environment.GetEnvironmentVariable("TABMP_CLOUD_DROPIN") == "1";
            string vacant = Path.Combine(room, "host.vacant");
            var clock = Stopwatch.StartNew();
            long nextCheck = 0;
            bool startRequested = false;
            string begin = dropIn ? Path.Combine(CloudDirectory, "start.request") : null;
            bool StartEarly(bool hasHost)
            {
                if (!startRequested) return false;
                startRequested = false;
                if (!hasHost)
                {
                    File.Delete(begin);
                    return false;
                }
                Mark(Path.Combine(CloudDirectory, "start.accepted"), "1");
                Log.Info("AUTH LOBBY host requested early start");
                return true;
            }
            void CheckLobby()
            {
                // Cancellation and committing the last seat run on one thread.
                // A request racing with the start can never stop a live game.
                if (clock.ElapsedMilliseconds < nextCheck) return;
                nextCheck = clock.ElapsedMilliseconds + 100;
                if (dropIn && nativeReturns == null && File.Exists(begin))
                {
                    try { startRequested = new FileInfo(begin).Length == 1 &&
                                           File.ReadAllText(begin, MarkerEncoding) == "1"; }
                    catch (FileNotFoundException) { startRequested = false; }
                }
                string request = Path.Combine(CloudDirectory, "cancel.request");
                if (!File.Exists(request)) return;
                try
                {
                    if (new FileInfo(request).Length != 1 || File.ReadAllText(request, MarkerEncoding) != "1") return;
                }
                catch (FileNotFoundException) { return; }
                // In the gap between admission and ACK 0 a return can
                // already have passed its proof on the existing listener.
                if (nativeReturns != null && !nativeReturns.TryCloseEmpty()) return;
                Mark(Path.Combine(CloudDirectory, "cancelled"), "1");
                throw new LobbyCancelled();
            }
            int joined = 0;
            void HostLeft()
            {
                joined--;
                if (managed) Mark(vacant, "1");
                Log.Info($"AUTH LOBBY HOST LEFT joined={joined}/{peers.Length}");
            }
            void GuestLeft(int slot)
            {
                joined--;
                Log.Info($"AUTH LOBBY GUEST LEFT slot={slot} joined={joined}/{peers.Length}");
            }
            void Admitted(int slot)
            {
                joined++;
                File.Delete(TicketPath(room, slot));
                if (managed && slot == 1) File.Delete(vacant);
                Log.Info($"AUTH ADMITTED slot={slot} joined={joined}/{peers.Length}");
            }
            void GuestAdmitted(int slot)
            {
                // Only the listener thread retires late tickets. Errors here
                // cannot make a consumed ticket valid again, nor should a
                // failed marker write stop other players from reconnecting.
                try { File.Delete(TicketPath(room, slot)); }
                catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                {
                    Log.Warn($"AUTH GUEST cannot retire ticket slot={slot}: {e.GetType().Name}");
                }
                Log.Info($"AUTH GUEST admitted slot={slot}");
            }
            Guid Reissue(int slot)
            {
                // File sharing or a temporary storage error can delay one
                // replacement. The departed writer owns this work, never
                // the game thread or the room's admission listener.
                for (int attempt = 1; ; attempt++)
                {
                    try
                    {
                        Guid ticket = Issue(slot, replacing: true);
                        Log.Info($"AUTH GUEST vacant slot={slot}");
                        return ticket;
                    }
                    catch (Exception e) when (e is IOException || e is UnauthorizedAccessException)
                    {
                        Log.Warn($"AUTH GUEST reissue slot={slot} attempt={attempt}: {e.GetType().Name}");
                        if (attempt >= 3) throw;
                        Thread.Sleep(500);
                    }
                }
            }
            if (PlayerRoom)
                AuthorityWire.AdmitRoom(listener, tickets, peers, SimContext.SessionSeed, initial, limit, Admitted,
                    recover: true, checkLobby: managed ? CheckLobby : null, hostLeft: managed || ReplayClock.Native ? HostLeft : null,
                    native: ReplayClock.Native, guestLeft: GuestLeft, startEarly: dropIn ? StartEarly : null);
            else
                AdmitLoopback(listener, tickets, peers, initial, limit, Admitted);
            foreach (var peer in peers) peer.Start();
            if (!PlayerRoom) return null;
            if (ReplayClock.Native)
            {
                nativeReturns = dropIn ? new NativeReturns(GuestAdmitted, Reissue) : new NativeReturns();
                awaitFirstNativeReceipt = () => WaitForFirstNativeReceipt(peers, () => clock.ElapsedMilliseconds,
                    managed ? CheckLobby : null, managed ? room : null,
                    Mayors.RoomRound > 0 ? Mayors.RoomChoice(0) : null);
            }
            var recovery = AuthorityWire.KeepListening(listener, peers, SimContext.SessionSeed, initial, limit, nativeReturns);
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

    // A hard wire limit closes both ends at the last packet, even when
    // that packet opens an election. Managed timers use the live protocol
    // and send the ordinary explicit Finish after a complete boundary.
    static int CloudTimer(long wireLimit)
    {
        string timer = Environment.GetEnvironmentVariable("TABMP_CLOUD_TIMER");
        if (string.IsNullOrEmpty(timer)) return 0;
        if (!PlayerRoom || string.IsNullOrEmpty(CloudDirectory) || wireLimit != 0 ||
            !int.TryParse(timer, out int ticks) || ticks < 240 || ticks > 100000 || timer != ticks.ToString())
            throw new InvalidDataException("Invalid managed room timer");
        return ticks;
    }

    // Only Serve owns a clock. Benchmarks, followers and extensions also
    // call AuthorityStep, but have no live room window to account for.
    internal AuthorityTiming roomTiming;

    internal enum RoomPhase { Physics, Colony, Orders, Begin, Local, Tiles, Shared, Sprites, Systems, Paths,
                              Interp, Checksum, Deferred, Publish, StepCount, Pre, Solve, Post, Count }

    internal sealed class AuthorityTiming
    {
        const int Window = 300, Warmup = 30;
        readonly Stopwatch clock;
        readonly long[] frame = new long[(int)RoomPhase.Count], sums = new long[(int)RoomPhase.Count],
            slow = new long[(int)RoomPhase.Count];
        readonly long[] boundaries = new long[Window];
        readonly Pace[] pace = { new Pace(20), new Pace(100), new Pace(Window) };
        long frameElapsed, firstFrame, total, peak, peakTick, phaseStart, completed;
        int samples;
        double logic, frameLogic, peakLogic;

        internal AuthorityTiming(Stopwatch clock) { this.clock = clock; }
        internal long Now => clock.ElapsedTicks;

        // Compare every pair of completed boundaries N ticks apart, including
        // pairs spanning a report. The room clock runs through normal pacing
        // but stops for saves, votes, pauses and empty-room waits.
        sealed class Pace
        {
            readonly int width;
            long peak, end, low, count;

            internal Pace(int width) { this.width = width; }

            internal void Add(long ticks, long now, long[] history)
            {
                if (ticks < Warmup + width) return;
                long elapsed = now - history[(ticks - width) % Window];
                if (count == 0 || elapsed > peak)
                {
                    peak = elapsed;
                    end = ticks - 1;
                }
                if (elapsed > Stopwatch.Frequency * width / 20) low++;
                count++;
            }

            internal string Report()
            {
                // Round up so even a sub-microsecond overrun remains visible.
                long us = (long)Math.Ceiling(peak * 1000000.0 / Stopwatch.Frequency);
                return $"end{width}={end} us{width}={us} low{width}={low} count{width}={count}";
            }
        }

        // The synchronous room driver records boundaries around whole passes,
        // never inside an entity or on a worker. No sampling or extra barrier.
        // Nested in Physics. Use the same frame buffer so a failed tick
        // never leaks partial step timings into the final room report.
        internal void StepTimes(long pre, long solve, long post)
        {
            frame[(int)RoomPhase.StepCount]++;
            frame[(int)RoomPhase.Pre] += pre;
            frame[(int)RoomPhase.Solve] += solve;
            frame[(int)RoomPhase.Post] += post;
        }

        internal void BeginPhase() => phaseStart = Now;
        internal void Split(RoomPhase phase)
        {
            long now = Now;
            frame[(int)phase] += now - phaseStart;
            phaseStart = now;
        }

        // The first frame runs exactly one tick synchronously. Its residual
        // includes physics, command execution and the driver's housekeeping.
        // The locked second frame only drains the completed tick's boundary.
        internal void Frame(long first, long second, double logicMs)
        {
            frameElapsed = second - first;
            frame[(int)RoomPhase.Deferred] += Now - second;
            frameLogic = logicMs;
        }

        internal void Publish(long start) => frame[(int)RoomPhase.Publish] += Now - start;

        long MeanUs(long ticks) => (long)(ticks * 1000000.0 / Stopwatch.Frequency / samples);

        static string Breakdown(long[] sample, int count)
        {
            long Us(RoomPhase part) => (long)(sample[(int)part] * 1000000.0 / Stopwatch.Frequency / count);
            return $"physicsUs={Us(RoomPhase.Physics)} colonyUs={Us(RoomPhase.Colony)} ordersUs={Us(RoomPhase.Orders)} " +
                   $"beginUs={Us(RoomPhase.Begin)} localUs={Us(RoomPhase.Local)} tilesUs={Us(RoomPhase.Tiles)} " +
                   $"sharedUs={Us(RoomPhase.Shared)} spritesUs={Us(RoomPhase.Sprites)} systemsUs={Us(RoomPhase.Systems)} " +
                   $"pathsUs={Us(RoomPhase.Paths)} interpUs={Us(RoomPhase.Interp)} checksumUs={Us(RoomPhase.Checksum)}";
        }

        internal void Finish(long ticks, long begin)
        {
            long now = Now, work = now - begin;
            // Only a finished tick contributes to the window. A failure in
            // publication can leave Frame and Split populated for the next tick.
            completed = ticks;
            // Read the oldest boundary before overwriting its ring slot.
            foreach (var p in pace) p.Add(ticks, now, boundaries);
            boundaries[ticks % Window] = now;
            firstFrame += frameElapsed;
            logic += frameLogic;
            total += work;
            // Keep all components of the same slow tick, not a sum of
            // unrelated maxima. Tick IDs on the wire start at zero.
            if (work > peak || samples == 0)
            {
                peak = work;
                peakTick = ticks - 1;
                peakLogic = frameLogic;
                Array.Copy(frame, slow, frame.Length);
            }
            for (int i = 0; i < frame.Length; i++)
            {
                sums[i] += frame[i];
                frame[i] = 0;
            }
            if (++samples == Window) Flush();
        }

        internal void Flush()
        {
            if (samples == 0) return;
            long ticks = completed;
            long frameUs = MeanUs(firstFrame), deferredUs = MeanUs(sums[(int)RoomPhase.Deferred]);
            long logicUs = Math.Min(frameUs, (long)(logic * 1000 / samples));
            long publishUs = MeanUs(sums[(int)RoomPhase.Publish]), totalUs = MeanUs(total);
            long otherUs = totalUs - frameUs - deferredUs - publishUs;
            long maxUs = (long)(peak * 1000000.0 / Stopwatch.Frequency);
            Log.Info($"AUTH TIMING ticks={ticks} logicUs={logicUs} physicsOrdersUs={frameUs - logicUs} " +
                $"deferredUs={deferredUs} publishUs={publishUs} otherUs={otherUs} totalUs={totalUs} maxUs={maxUs}");
            Log.Info($"AUTH PHASES ticks={ticks} " + Breakdown(sums, samples));
            long steps = sums[(int)RoomPhase.StepCount];
            if (steps > 0)
            {
                long PerStep(RoomPhase part) => (long)(sums[(int)part] * 1000000.0 / Stopwatch.Frequency / steps);
                Log.Info($"AUTH PHYSICS ticks={ticks} steps={steps} preUs={PerStep(RoomPhase.Pre)} " +
                    $"solveUs={PerStep(RoomPhase.Solve)} postUs={PerStep(RoomPhase.Post)}");
            }
            long PeakUs(RoomPhase part) => (long)(slow[(int)part] * 1000000.0 / Stopwatch.Frequency);
            Log.Info($"AUTH SLOW ticks={ticks} tick={peakTick} totalUs={maxUs} logicUs={(long)(peakLogic * 1000)} " +
                $"deferredUs={PeakUs(RoomPhase.Deferred)} publishUs={PeakUs(RoomPhase.Publish)} " + Breakdown(slow, 1));
            Log.Info($"AUTH PACE ticks={ticks} {pace[0].Report()} {pace[1].Report()} {pace[2].Report()}");
            Array.Clear(sums, 0, sums.Length);
            firstFrame = total = peak = 0;
            samples = 0;
            logic = 0;
        }
    }

    long Serve(DXGame game, string room, int players, byte[] initial, long limit)
    {
        int timer = CloudTimer(limit);
        var peers = new AuthorityWire.Peer[players];
        try
        {
            using var listener = Lobby(room, peers, initial, limit);
            if (nativeReturns != null) nativeSocial = new NativeSocial(peers);
            using var csv = limit == 0 && timer == 0 ? null : new StreamWriter(Path.Combine(_runDir, "progress.csv"));
            using var journal = limit == 0 ? null : new BinaryWriter(File.Create(Path.Combine(_runDir, "commands.bin")));
            limit = AuthorityWire.Bound(limit);
            bool finished = false;
            uint sequence = 0;
            // A lab-only player can submit ordinary building orders in a
            // finite loopback run. A managed player room never injects them.
            var play = nativeWorld != null && limit <= 100000 && string.IsNullOrEmpty(CloudDirectory) &&
                Environment.GetEnvironmentVariable("TABMP_PROBE_PLAY") == "1" ? new NativePlayTest() : null;
            uint generated = 0;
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
            roomTiming = new AuthorityTiming(clock);
            double due = 0;
            var pacing = AuthorityBenchmark.Smooth ? new AuthorityPacing() : null;
            for (long tick = 0; tick < limit; tick++)
            {
                if (tick > 0) nativeSocial?.Pump();
                if (PlayerRoom && nativeReturns == null && peers.All(p => p.Failure != null))
                {
                    if (tick > 0) SaveCloudBoundary(game, tick, true);
                    throw new IOException("All room participants disconnected");
                }
                // A confirmed return can spend an arbitrary time in a
                // manual pause and disconnect again before resuming. Use
                // the normal empty-room grace for each new absence without
                // advancing a tick or clearing the host's pause request.
                while (nativeReturns != null && tick > 0 && Mayors.RoomRound == 0 && peers.All(p => p.Failure != null))
                {
                    if (WaitEmptyRoom(game, tick, peers, clock))
                    {
                        finished = true;
                        limit = tick;
                        if (!closedEmpty)
                            foreach (var peer in peers) peer.Finish(limit);
                        break;
                    }
                    due = clock.Elapsed.TotalMilliseconds;
                }
                if (finished) break;
                NetCommand decision = null;
                if (PlayerRoom && tick > 0 && Mayors.RoomRound > 0)
                {
                    clock.Stop();
                    decision = WaitMayor(peers, tick);
                    clock.Start();
                    due = clock.Elapsed.TotalMilliseconds;
                }
                if (timer > 0 && tick >= timer && decision == null)
                    throw new InvalidDataException("Only an election decision may extend the room timer");
                bool physics = pacing != null && Driver.AuthorityPhysicsDue(tick);
                PaceAuthority(clock, ref due, pacing, tick, physics);
                long begin = clock.ElapsedTicks;
                var orders = new List<NetCommand>();
                if (decision != null) orders.Add(decision);
                else if (nativeWorld != null && play == null)
                    AuthorityWire.CollectNative(peers, tick, delay, orders);
                else for (int i = 0; i < peers.Length; i++)
                {
                    var cmd = peers[i].Take(tick, delay);
                    if (i == 0 && cmd == null && play != null)
                    {
                        cmd = play.Next(tick, 1);
                        if (cmd != null) cmd.Seq = ++generated;
                    }
                    if (cmd != null) orders.Add(cmd);
                }
                foreach (var cmd in orders)
                {
                    uint request = cmd.Seq;
                    cmd.IssueTime = cmd.Seq = ++sequence;
                    Log.Info($"AUTH ACCEPT tick={tick} slot={cmd.Player} request={request} seq={sequence} kind={cmd.Kind}");
                }
                if (nativeWorld != null) NativeDispatch.Begin(tick, orders);
                ulong hash = AuthorityStep(game, tick, orders);
                if (timer > 0 && tick >= timer) Log.Info($"CLOUD TIMER decision tick={tick}");
                long capture = clock.ElapsedTicks;
                var packet = AuthorityWire.Complete(tick, hash, orders,
                    PlayerRoom && !EndGame.Active && Mayors.RoomRound > 0 ? Mayors.RoomChoice(0) : null);
                if (nativeWorld != null)
                    packet = nativeWorld.Write(tick, hash, packet, NativeDispatch.Receipts(tick, orders));
                roomTiming.Publish(capture);
                pacing?.Observe(tick, physics, orders.Count != 0,
                    (clock.ElapsedTicks - begin) * 1000.0 / Stopwatch.Frequency);
                if (journal != null && orders.Count != 0)
                {
                    journal.Write(tick);
                    journal.Write((byte)0);
                    NetCommand.WriteList(journal, orders);
                }
                long fanout = clock.ElapsedTicks;
                foreach (var peer in peers) peer.Publish(tick, hash, packet);
                roomTiming.Publish(fanout);
                lastSequence = sequence;
                bool completedGame = nativeWorld?.Result != null;
                if (!completedGame && EndGame.Active && nativeWorld != null)
                    throw new InvalidDataException("Game finished without a confirmed outcome");
                bool timedOut = timer > 0 && tick + 1 >= timer;
                // Preserve the generation which acknowledged the opening
                // world until its receipt has been counted by VerifyRoomStart.
                if (tick > 0 && !completedGame && !timedOut && Mayors.RoomRound == 0 && tick + 1 < limit) ApplyReturns();
                csv?.WriteLine($"{tick},{clock.ElapsedMilliseconds}," + string.Join(",", peers.Select(p => p.VerifiedTick)));
                // Compute time starts after pacing. Pace uses the interval
                // from the previous completed boundary, including pacing.
                roomTiming.Finish(tick + 1, begin);
                if (tick == 0)
                {
                    // The lobby keeps its own deadline. Time spent waiting
                    // for a desktop to open or reopen is not simulation work.
                    if (nativeReturns != null) clock.Stop();
                    VerifyRoomStart(peers, hash);
                    if (PlayerRoom && !string.IsNullOrEmpty(CloudDirectory))
                        Mark(Path.Combine(CloudDirectory, "started"), "1");
                    if (nativeReturns != null) clock.Start();
                    due = clock.Elapsed.TotalMilliseconds + 1000.0 / 30;
                }
                if (completedGame)
                {
                    Log.Info($"NATIVE END next={tick + 1} result={nativeWorld.Result}");
                    if (tick + 1 < limit)
                    {
                        finished = true;
                        limit = tick + 1;
                        foreach (var peer in peers) peer.Finish(limit);
                    }
                    break;
                }
                if (timedOut)
                {
                    // Keep the live election open, including its normal
                    // return, voting and host-abandonment rules. On the
                    // first complete boundary save before waiting for ACKs.
                    if (Mayors.RoomRound > 0) continue;
                    if (!SaveCloudBoundary(game, tick + 1, true, peers, clock, timed: true))
                        throw new IOException("Cloud timer save failed");
                }
                if (timedOut || (PlayerRoom && tick > 0 && tick + 1 < limit &&
                    (ReadSeatPause(peers, Mayors.RoomRound > 0) || tick % 5 == 0) &&
                    ControlBoundary(game, tick + 1, peers, clock)))
                {
                    finished = true;
                    limit = tick + 1;
                    foreach (var peer in peers) peer.Finish(limit);
                    break;
                }
            }
            nativeReturns?.StopReturns();
            ReportElapsed(clock, limit);
            if (nativeWorld != null) Log.Info("NATIVE SOURCE " + nativeWorld.Summary);
            Paths.ReportRoutes();
            if (play != null) Log.Info("NATIVE PLAY done " + play.Summary);
            if (pacing != null) Log.Info(pacing.Report);
            // The final drain is outside the measured simulation. A lost seat
            // invalidates this test, but does not interrupt any previous tick.
            bool Confirmed(AuthorityWire.Peer p) =>
                p.VerifiedTick == limit - 1 && (!finished || p.FinishReceived);
            // A live renderer can still be loading assets when the room
            // ends. Allow its normal backlog at 30 TPS plus five seconds
            // to resume. Failed links leave immediately. Only a real ACK
            // resets this timer, and the whole drain remains bounded.
            var drain = Stopwatch.StartNew();
            long[] lastAck = new long[players], lastProgress = new long[players];
            bool Drained()
            {
                bool waiting = false;
                for (int i = 0; i < peers.Length; i++)
                {
                    var peer = peers[i];
                    if (peer.Failure != null || Confirmed(peer)) continue;
                    long ack = peer.VerifiedTick, now = drain.ElapsedMilliseconds;
                    if (ack != lastAck[i])
                    {
                        lastAck[i] = ack;
                        lastProgress[i] = now;
                    }
                    if (nativeWorld != null && now - lastProgress[i] >= AuthorityWire.NativeIdleMs)
                    {
                        if (!Confirmed(peer)) peer.ExpireFinish();
                    }
                    else waiting = true;
                }
                return !waiting;
            }
            try { WaitFor(Drained, nativeWorld == null ? 15000 : 90000); }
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
            bool unverified = PlayerRoom && !closedEmpty && !peers.Any(p => p.Failure == null && Confirmed(p));
            if (PlayerRoom && nativeWorld?.Result == null && !finished && !string.IsNullOrEmpty(CloudDirectory) &&
                !SaveCloudBoundary(game, limit, true))
                throw new IOException("Cloud final save failed");
            if (unverified) throw new IOException("No participant verified the final tick");
            return limit;
        }
        finally
        {
            roomTiming?.Flush();
            roomTiming = null;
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
