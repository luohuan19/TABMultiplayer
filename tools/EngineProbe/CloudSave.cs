using System;
using System.IO;
using System.Diagnostics;
using System.Threading;
using System.Linq;
using System.Text;
using DXVision;
using TABMP.Sim;

namespace TABMP.MP;

public sealed partial class Session
{
    // Only the isolated host has access to the request directory. Ordinary
    // seats, LAN games, and offline recordings never receive save requests.
    static readonly string CloudDirectory = Environment.GetEnvironmentVariable("TABMP_CLOUD_STORAGE");
    static readonly Encoding MarkerEncoding = new UTF8Encoding(false, true);

    static void Mark(string path, string revision)
    {
        string temp = path + ".tmp";
        File.WriteAllText(temp, revision, MarkerEncoding);
        if (File.Exists(path)) File.Replace(temp, path, null);
        else File.Move(temp, path);
    }

    bool unmanagedPause;
    Stopwatch saveCleanup, finishCleanup, pauseCleanup;

    // Failure notices are advisory. Losing a notice must not tear down a
    // running game or turn a failed write into a successful publication.
    static bool TryControlMarker(string path, string value)
    {
        try { Mark(path, value); return true; }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
        {
            Log.Warn($"CLOUD cannot write {Path.GetFileName(path)}: {error.GetType().Name}");
            return false;
        }
    }

    // An SSH request cannot be replaced until the engine removes it. If
    // deleting it fails, retry only the deletion, never the consumed action.
    static void ReleaseMarker(string path, ref Stopwatch retry)
    {
        if (retry != null && retry.ElapsedMilliseconds < 2000) return;
        try { File.Delete(path); retry = null; }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
        {
            if (retry == null) Log.Warn($"CLOUD cannot clear {Path.GetFileName(path)}: {error.GetType().Name}");
            retry = Stopwatch.StartNew();
        }
    }

    // Pause is the ordinary shared space-bar action. Saving, reading a
    // revision and closing a room still require the host control channel.
    // Consume competing requests together in the same slot order as HUD
    // orders. A late request from an election cannot pause the next tick.
    bool ReadSeatPause(AuthorityWire.Peer[] peers, bool discard = false)
    {
        if (nativeReturns == null) return false;
        bool? target = null;
        foreach (var peer in peers)
        {
            bool? update = peer.TakePause();
            if (update.HasValue) target = update;
        }
        if (discard || target == null) return false;
        if (string.IsNullOrEmpty(CloudDirectory)) unmanagedPause = target.Value;
        else
        {
            string path = Path.Combine(CloudDirectory, "pause.request");
            // The SSH control can write the same request concurrently.
            // Never share its temporary path or overwrite its other flags.
            try
            {
                if (!target.Value) File.Delete(path);
                else if (!File.Exists(path))
                {
                    string temp = path + ".seat";
                    File.WriteAllText(temp, "1", MarkerEncoding);
                    try { File.Move(temp, path); }
                    catch (IOException) when (File.Exists(path)) { File.Delete(temp); }
                }
            }
            catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
            {
                Log.Warn("Unable to publish seat pause: " + error.Message);
                return false;
            }
        }
        Log.Info($"NATIVE PAUSE requested={target.Value}");
        return true;
    }

    // Called only after a fully simulated frame. Pause, save and finish
    // never enter the command stream or advance simulated time.
    bool ControlBoundary(DXGame game, long next, AuthorityWire.Peer[] peers, Stopwatch clock)
    {
        bool managed = !string.IsNullOrEmpty(CloudDirectory);
        if ((!managed && nativeReturns == null) || Mayors.RoomRound > 0) return false;
        string pause = managed ? Path.Combine(CloudDirectory, "pause.request") : null;
        string paused = managed ? Path.Combine(CloudDirectory, "paused") : null;
        string finish = managed ? Path.Combine(CloudDirectory, "finish.request") : null;
        bool wasRunning = clock.IsRunning;
        bool held = false;
        bool manual = false;
        var elapsed = Stopwatch.StartNew();
        long heartbeat = 0, pauseRetry = 0;
        try
        {
            while (true)
            {
                ApplyReturns(paused: held);
                if (held)
                {
                    nativeSocial?.Pump();
                    ReadSeatPause(peers);
                }
                if (peers.All(p => p.Failure != null) && nativeReturns != null) return false;
                if (peers.All(p => p.Failure != null))
                {
                    // The room is no longer verifiable. Try to keep a recovery
                    // copy, but never claim a successful end to a lost session.
                    SaveCloudBoundary(game, next, true);
                    throw new IOException("All room participants disconnected");
                }
                // A finish needs either a live verifier or the reserved empty-room
                // path. If all transports are still recovering, retain finish.request
                // and this exact tick. WaitEmptyRoom takes over once they expire.
                bool recoveringAll = nativeReturns != null && peers.All(p =>
                    p.Failure != null || p.Reconnecting || p.VerifiedTick < 0);
                if (managed && finishCleanup != null)
                    ReleaseMarker(finish, ref finishCleanup);
                else if (managed && !recoveringAll && File.Exists(finish) && Mayors.CanCheckpoint)
                {
                    if (SaveCloudBoundary(game, next, true, peers, clock)) return true;
                    TryControlMarker(Path.Combine(CloudDirectory, "finish.failed"), "1");
                    ReleaseMarker(finish, ref finishCleanup);
                }
                if (managed && SaveCloudBoundary(game, next, false, peers, clock)) heartbeat = 0;
                bool requested = managed ? File.Exists(pause) : unmanagedPause;
                if (managed && !requested && pauseCleanup != null) ReleaseMarker(paused, ref pauseCleanup);
                // Keep a solo player's simulation in place during recovery.
                bool behind = recoveringAll || peers.All(p => p.Failure != null || p.Reconnecting ||
                    next - 1 - p.VerifiedTick >= AuthorityWire.Window - 30);
                if (!requested && !recoveringAll && (!behind || elapsed.ElapsedMilliseconds >= 15000))
                {
                    if (emptyMarker != null) ClearEmptyMarker();
                    return false;
                }
                if (!held)
                {
                    held = true;
                    clock.Stop();
                    Log.Info($"CLOUD PAUSE next={next}");
                }
                if (requested && managed && elapsed.ElapsedMilliseconds >= pauseRetry &&
                    !File.Exists(paused) && !TryControlMarker(paused, "1"))
                    pauseRetry = elapsed.ElapsedMilliseconds + 2000;
                if (elapsed.ElapsedMilliseconds >= heartbeat || manual != (requested && !behind))
                {
                    // A temporary I/O error during a return must not leave
                    // the management window stuck on "waiting" while paused.
                    if (emptyMarker != null) ClearEmptyMarker();
                    manual = requested && !behind;
                    foreach (var peer in peers)
                        peer.SaveHeartbeat(paused: true, manual: manual, waitingForDisplay: behind && !requested);
                    heartbeat = elapsed.ElapsedMilliseconds + 1500;
                }
                Thread.Sleep(50);
            }
        }
        finally
        {
            if (held)
            {
                if (managed) ReleaseMarker(paused, ref pauseCleanup);
                if (wasRunning) clock.Start();
                Log.Info($"CLOUD RESUME next={next}");
            }
        }
    }

    static string ReadSaveRequest(string request)
    {
        string revision = File.ReadAllText(request, MarkerEncoding);
        if (!Guid.TryParseExact(revision, "N", out var guid) || guid.ToString("N") != revision)
            throw new InvalidDataException("Invalid save request");
        return revision;
    }

    // A save may have raced the start of a ballot. The unfinished choice
    // cannot be restored by a native save. A finish request stays queued
    // for the first complete boundary after the decision.
    void RejectVoteSave()
    {
        if (string.IsNullOrEmpty(CloudDirectory)) return;
        string request = Path.Combine(CloudDirectory, "save.request");
        if (saveCleanup != null) { ReleaseMarker(request, ref saveCleanup); return; }
        if (!File.Exists(request)) return;
        try { TryControlMarker(Path.Combine(CloudDirectory, "save.failed"), ReadSaveRequest(request)); }
        catch (Exception error) when (error is IOException || error is UnauthorizedAccessException)
        {
            Log.Warn("CLOUD cannot read a voting save request: " + error.GetType().Name);
        }
        ReleaseMarker(request, ref saveCleanup);
    }

    // SavePair owns one fresh checkpoint.pending-<id> and renames it to
    // checkpoint on success. Its synchronous callback gives us the exact
    // path before it starts copying. Never scan siblings or recurse into
    // unknown files, diagnostics, older attempts or published revisions.
    static void DiscardSaveAttempt(string stage, string pair)
    {
        try
        {
            const FileAttributes mask = FileAttributes.Directory | FileAttributes.ReparsePoint;
            if (Path.GetDirectoryName(pair) != stage ||
                (File.GetAttributes(CloudDirectory) & mask) != FileAttributes.Directory ||
                (File.GetAttributes(Path.Combine(CloudDirectory, "saves")) & mask) != FileAttributes.Directory ||
                (File.GetAttributes(stage) & mask) != FileAttributes.Directory ||
                (File.GetAttributes(pair) & mask) != FileAttributes.Directory)
                throw new IOException("Unexpected staging directory");
            foreach (string name in new[] { "session.zxsav", "session.zxcheck" })
            {
                string file = Path.Combine(pair, name);
                if (File.Exists(file) && (File.GetAttributes(file) & mask) == 0) File.Delete(file);
            }
            Directory.Delete(pair, false);
            Directory.Delete(stage, false);
        }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            // Do not obscure the original failure, including a fatal
            // simulation-boundary error, if the filesystem is unavailable.
            Log.Warn("CLOUD SAVE could not clear temporary data: " + ex.GetType().Name);
        }
    }

    void WriteCloudPair(DXGame game, long next, string revision)
    {
        // A retry or replayed request must not claim an earlier stage.
        string stage = Path.Combine(CloudDirectory, "saves", ".pending-" + Guid.NewGuid().ToString("N"));
        string target = Path.Combine(CloudDirectory, "saves", revision);
        string scratch = null;
        try
        {
            if (Directory.Exists(stage) || File.Exists(stage) || Directory.Exists(target) || File.Exists(target))
                throw new IOException("Cloud save path already exists");
            SetLocalPaused(true);
            Driver.SettlePhysics();
            if (!game.Paused || Driver.TicksRun != next)
                throw new InvalidOperationException("Could not pause for cloud save");
            byte[] before = Checksum.SaveBoundary();
            try
            {
                ProbeRecording.SavePair(game, stage, next, pending =>
                {
                    if (Path.GetDirectoryName(pending) != stage || Directory.EnumerateFileSystemEntries(pending).Any())
                        throw new IOException("Expected a fresh save directory");
                    scratch = pending;
                });
                scratch = Path.Combine(stage, "checkpoint");
            }
            finally
            {
                if (!before.SequenceEqual(Checksum.SaveBoundary()) ||
                    Lock.NextTick != next || Driver.TicksRun != next)
                    throw new InvalidDataException("Cloud save changed the simulation boundary");
            }
            // A reader must never see an incomplete or unverified pair.
            Directory.Move(stage, target);
            scratch = null;
        }
        finally
        {
            if (scratch != null) DiscardSaveAttempt(stage, scratch);
        }
    }

    bool SaveCloudBoundary(DXGame game, long next, bool final,
                           AuthorityWire.Peer[] peers = null, Stopwatch clock = null, bool timed = false)
    {
        if (string.IsNullOrEmpty(CloudDirectory) || !PlayerRoom || !Replaying || Coop) return false;
        string request = Path.Combine(CloudDirectory, "save.request");
        bool requested = saveCleanup == null && File.Exists(request);
        if (saveCleanup != null) ReleaseMarker(request, ref saveCleanup);
        if (!requested && !final) return false;
        if (EndGame.Active || !Mayors.CanCheckpoint || Ownership.On || Colonies.On ||
            Lock.NextTick != next || Lock.CanRun(next) || Driver.DeferredRanFor != next)
        {
            if (final) Log.Warn("CLOUD SAVE skipped at an incomplete boundary");
            return false;
        }

        // Native saves must stay on the simulation thread. Keep only the
        // transport alive during long saves, using the normal bounded FIFO.
        using var stop = new ManualResetEventSlim(false);
        Thread pulse = null;
        bool wasRunning = clock?.IsRunning == true;
        if (peers != null)
        {
            foreach (var peer in peers) peer.SaveHeartbeat();
            pulse = new Thread(() => {
                while (!stop.Wait(2000))
                    foreach (var peer in peers) peer.SaveHeartbeat();
            }) { IsBackground = true };
            pulse.Start();
            clock.Stop();
        }
        bool paused = game.Paused;
        string revision = null;
        bool written = false, published = false;
        var retry = timed && final ? Stopwatch.StartNew() : null;
        try
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    // Keep the same revision and publish only missing markers
                    // after a successful rename. Never save the world twice
                    // just because the final marker could not be published.
                    revision ??= requested ? ReadSaveRequest(request) : Guid.NewGuid().ToString("N");
                    if (!written)
                    {
                        WriteCloudPair(game, next, revision);
                        written = true;
                    }
                    if (!published)
                    {
                        Mark(Path.Combine(CloudDirectory, "latest"), revision);
                        published = true;
                    }
                    if (final) Mark(Path.Combine(CloudDirectory, "finished"), revision);
                    Log.Info($"CLOUD SAVE complete next={next} final={final}");
                    return true;
                }
                catch (Exception error)
                {
                    // Never interrupt an in-flight native save. Bound the
                    // retry window, including the cost of earlier attempts.
                    // Reflection can wrap the native writer's I/O failure.
                    Exception cause = error is System.Reflection.TargetInvocationException ? error.InnerException : error;
                    int delay = 250 << attempt;
                    if (retry != null && attempt < 2 && (cause is IOException || cause is UnauthorizedAccessException) &&
                        !(cause is InvalidDataException) &&
                        retry.ElapsedMilliseconds + delay < 10000)
                    {
                        Log.Warn($"CLOUD TIMER save retry next={next} delayMs={delay} cause={error.GetType().Name}");
                        Thread.Sleep(delay);
                        if (retry.ElapsedMilliseconds < 10000) continue;
                    }
                    Log.Error("CLOUD SAVE failed", error);
                    if (requested && revision != null)
                        TryControlMarker(Path.Combine(CloudDirectory, "save.failed"), revision);
                    if (error is InvalidDataException) throw;
                    return false;
                }
            }
        }
        finally
        {
            stop.Set();
            pulse?.Join();
            if (wasRunning) clock.Start();
            SetLocalPaused(paused);
            if (requested) ReleaseMarker(request, ref saveCleanup);
        }
    }
}
