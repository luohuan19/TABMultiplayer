using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using DXVision;

namespace TABMP.MP;

public sealed partial class Session
{
    // A lost TCP stream is retried in place. A completely new process needs
    // longer to start and load a large map. Do not run the colony unattended.
    const int EmptyGraceMs = 10 * 60 * 1000;
    NativeReturns nativeReturns;
    uint lastSequence;
    bool closedEmpty;
    string emptyMarker;

    // This marker describes an automatic hold, never a manual pause.
    // Keep pause.request untouched so a returning player sees the same
    // manual intent. The UI marker is best effort, just like finish.failed.
    void ClearEmptyMarker()
    {
        if (emptyMarker == null) return;
        try
        {
            File.Delete(emptyMarker);
            emptyMarker = null;
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Log.Warn("NATIVE EMPTY could not clear marker: " + ex.GetType().Name);
        }
    }

    void ApplyReturns(bool paused = false, byte[] candidates = null, int voted = 0)
    {
        if (nativeReturns?.Pending != true || nativeWorld.PublishedTick < 0) return;
        int count = nativeReturns.Apply(nativeWorld.PublishedTick, nativeWorld.PublishedHash,
            lastSequence, nativeWorld.Checkpoint, paused, candidates, voted);
        if (count > 0) Log.Info($"NATIVE REJOIN tick={nativeWorld.PublishedTick} count={count}");
        if (nativeReturns.LastFailure != null) Log.Warn("NATIVE REJOIN failed " + nativeReturns.LastFailure);
    }

    // Everyone completed admission, but no desktop confirmed the opening
    // world. The old tickets have already been retired. Keep the existing
    // listener, original return credentials and single published boundary.
    void WaitForFirstNativeReceipt(AuthorityWire.Peer[] peers, Func<long> lobbyMs,
                                   Action checkLobby, string room, byte[] candidates)
    {
        if (nativeWorld.PublishedTick != 0 || nativeReturns == null || peers.Length == 0)
            throw new InvalidOperationException("Missing opening world");
        bool expired = false, marked = false;
        long heartbeat = 0, nextMarker = 0;
        Log.Info("NATIVE LOBBY waiting for first receipt");
        try
        {
            while (true)
            {
                long now = lobbyMs();
                if (!expired && now >= AuthorityWire.RoomMs)
                {
                    nativeReturns.SetLobbyExpired(true);
                    expired = true;
                }
                // Failure and the first ACK are serialized by Peer. Once
                // every generation has failed the observed receipts are
                // final, so replacing a peer cannot erase a valid start.
                bool absent = peers.All(p => p.Failure != null);
                if (peers.Any(p => p.VerifiedTick == 0)) return;
                if (absent)
                {
                    checkLobby?.Invoke();
                    if (expired && nativeReturns.TryCloseEmpty())
                        throw new TimeoutException("Room expired");
                    if (!marked && room != null && now >= nextMarker)
                    {
                        try
                        {
                            Mark(Path.Combine(room, "host.recall"), "1");
                            Mark(Path.Combine(room, "host.vacant"), "1");
                            marked = true;
                        }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            nextMarker = now + 5000;
                            Log.Warn("NATIVE LOBBY could not publish recall status: " + ex.GetType().Name);
                        }
                    }
                    ApplyReturns(candidates: candidates);
                }
                else if (now >= heartbeat)
                {
                    // Also enforces the replacement's own first-ACK
                    // deadline while the world is held at its opening.
                    foreach (var peer in peers) peer.SaveHeartbeat();
                    heartbeat = now + 1500;
                }
                Thread.Sleep(10);
            }
        }
        finally
        {
            if (expired) nativeReturns.SetLobbyExpired(false);
            if (room != null)
            {
                try
                {
                    File.Delete(Path.Combine(room, "host.vacant"));
                    File.Delete(Path.Combine(room, "host.recall"));
                }
                catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                {
                    Log.Warn("NATIVE LOBBY could not clear recall status: " + ex.GetType().Name);
                }
            }
        }
    }

    // Marker publication and cleanup may fail if the disk is full. An I/O
    // failure cannot justify throwing the last in-memory world away. Keep
    // integrity failures (e.g. a save that changed simulation state) fatal.
    bool SaveEmptyBoundary(DXGame game, long next, AuthorityWire.Peer[] peers, Stopwatch clock, bool final)
    {
        try { return SaveCloudBoundary(game, next, final, peers, clock); }
        catch (Exception ex) when (!(ex is InvalidDataException) && (ex is IOException || ex is UnauthorizedAccessException))
        {
            Log.Warn("NATIVE EMPTY save I/O failed: " + ex.GetType().Name);
            return false;
        }
    }

    static void EmptySaveFailed(string finish, bool requested)
    {
        try
        {
            Mark(Path.Combine(CloudDirectory, "finish.failed"), "1");
            if (requested) File.Delete(finish);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Log.Warn("NATIVE EMPTY could not mark failed save: " + ex.GetType().Name);
        }
    }

    // Only managed rooms can publish a final save. A room that was explicitly
    // paused stays paused after the first player returns.
    bool WaitEmptyRoom(DXGame game, long next, AuthorityWire.Peer[] peers, Stopwatch clock,
                       long graceMs = EmptyGraceMs)
    {
        bool managed = !string.IsNullOrEmpty(CloudDirectory);
        string finish = managed ? Path.Combine(CloudDirectory, "finish.request") : null;
        string save = managed ? Path.Combine(CloudDirectory, "save.request") : null;
        var lost = Stopwatch.StartNew();
        bool running = clock.IsRunning;
        clock.Stop();
        Log.Info($"NATIVE EMPTY waiting next={next}");
        long heartbeat = 0, retryAt = 0, retryDelay = 2000, markAt = 0;
        try
        {
            while (true)
            {
                ApplyReturns(true);
                if (peers.Any(p => p.Failure == null && p.VerifiedTick == next - 1 && !p.Reconnecting))
                {
                    // ControlBoundary can hold indefinitely on a manual pause.
                    ClearEmptyMarker();
                    Log.Info($"NATIVE EMPTY returned next={next}");
                    if ((managed || unmanagedPause) && ControlBoundary(game, next, peers, clock)) return true;
                    return false;
                }
                if (managed && emptyMarker == null && lost.ElapsedMilliseconds >= markAt)
                {
                    string marker = Path.Combine(CloudDirectory, "waiting.empty");
                    try
                    {
                        Mark(marker, "1");
                        emptyMarker = marker;
                    }
                    catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                    {
                        markAt = lost.ElapsedMilliseconds + 5000;
                        Log.Warn("NATIVE EMPTY could not mark wait: " + ex.GetType().Name);
                    }
                }
                bool expired = lost.ElapsedMilliseconds >= graceMs;
                if (managed && lost.ElapsedMilliseconds >= retryAt)
                {
                    bool requested = File.Exists(finish);
                    if (requested || expired)
                    {
                        // Enqueue and this reservation have exactly one winner.
                        // Do not close over an admitted but unconfirmed seat.
                        if (nativeReturns.TryBeginEmptySave())
                        {
                            bool saved = false;
                            try { saved = SaveEmptyBoundary(game, next, peers, clock, true); }
                            finally { nativeReturns.EndEmptySave(saved); }
                            if (saved)
                            {
                                closedEmpty = true;
                                Log.Info($"NATIVE EMPTY closed next={next}");
                                return true;
                            }
                            EmptySaveFailed(finish, requested);
                            // Manual finishes can be retried or cancelled by
                            // rejoining. Once grace expires retry automatically.
                            retryAt = lost.ElapsedMilliseconds + retryDelay;
                            Log.Warn($"NATIVE EMPTY save failed, room retained retryMs={retryDelay}");
                            retryDelay = Math.Min(60000, retryDelay * 2);
                        }
                    }
                    else if (File.Exists(save) && !SaveEmptyBoundary(game, next, peers, clock, false))
                        retryAt = lost.ElapsedMilliseconds + 2000;
                }
                if (!managed && expired && nativeReturns.TryCloseEmpty())
                    throw new IOException("No seat returned before the room expired");
                if (lost.ElapsedMilliseconds >= heartbeat)
                {
                    foreach (var peer in peers) peer.SaveHeartbeat(paused: true);
                    heartbeat = lost.ElapsedMilliseconds + 1500;
                }
                Thread.Sleep(50);
            }
        }
        finally
        {
            ClearEmptyMarker();
            if (running) clock.Start();
        }
    }
}
