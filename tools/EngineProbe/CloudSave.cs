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

    // Called only after a fully simulated frame. Pause, save and finish
    // never enter the command stream or advance simulated time.
    bool ControlBoundary(DXGame game, long next, AuthorityWire.Peer[] peers, Stopwatch clock)
    {
        if (string.IsNullOrEmpty(CloudDirectory) || Mayors.RoomRound > 0) return false;
        string pause = Path.Combine(CloudDirectory, "pause.request");
        string paused = Path.Combine(CloudDirectory, "paused");
        string finish = Path.Combine(CloudDirectory, "finish.request");
        bool held = false;
        var elapsed = Stopwatch.StartNew();
        long heartbeat = 0;
        try
        {
            while (true)
            {
                if (peers.All(p => p.Failure != null))
                {
                    // The room is no longer verifiable. Try to keep a recovery
                    // copy, but never claim a successful end to a lost session.
                    SaveCloudBoundary(game, next, true);
                    throw new IOException("All room participants disconnected");
                }
                if (File.Exists(finish) && Mayors.CanCheckpoint)
                {
                    if (SaveCloudBoundary(game, next, true, peers, clock)) return true;
                    Mark(Path.Combine(CloudDirectory, "finish.failed"), "1");
                    File.Delete(finish);
                }
                SaveCloudBoundary(game, next, false, peers, clock);
                bool requested = File.Exists(pause);
                // Keep a solo player's simulation in place during recovery.
                bool behind = peers.All(p => p.Failure != null || p.Reconnecting ||
                    next - 1 - p.VerifiedTick >= AuthorityWire.Window - 30);
                if (!requested && (!behind || elapsed.ElapsedMilliseconds >= 15000)) return false;
                if (!held)
                {
                    held = true;
                    clock.Stop();
                    Log.Info($"CLOUD PAUSE next={next}");
                }
                if (requested && !File.Exists(paused)) Mark(paused, "1");
                if (elapsed.ElapsedMilliseconds >= heartbeat)
                {
                    foreach (var peer in peers) peer.SaveHeartbeat(paused: true);
                    heartbeat = elapsed.ElapsedMilliseconds + 1500;
                }
                Thread.Sleep(50);
            }
        }
        finally
        {
            if (held)
            {
                File.Delete(paused);
                clock.Start();
                Log.Info($"CLOUD RESUME next={next}");
            }
        }
    }

    bool SaveCloudBoundary(DXGame game, long next, bool final,
                           AuthorityWire.Peer[] peers = null, Stopwatch clock = null)
    {
        if (string.IsNullOrEmpty(CloudDirectory) || !PlayerRoom || !Replaying || Coop) return false;
        string request = Path.Combine(CloudDirectory, "save.request");
        bool requested = File.Exists(request);
        if (!requested && !final) return false;
        // Retry a failed final publication in its own directory. Even a
        // failure between the two marker updates must not block the next try.
        string revision = requested ? File.ReadAllText(request, MarkerEncoding) : Guid.NewGuid().ToString("N");
        if (requested && (!Guid.TryParseExact(revision, "N", out var guid) || guid.ToString("N") != revision))
            throw new InvalidDataException("Invalid save request");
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
            pulse = new Thread(() => {
                while (!stop.Wait(2000))
                    foreach (var peer in peers) peer.SaveHeartbeat();
            }) { IsBackground = true };
            pulse.Start();
            clock.Stop();
        }
        bool paused = game.Paused;
        string stage = Path.Combine(CloudDirectory, "saves", ".pending-" + revision);
        try
        {
            SetLocalPaused(true);
            Driver.SettlePhysics();
            if (!game.Paused || Driver.TicksRun != next)
                throw new InvalidOperationException("Could not pause for cloud save");
            byte[] before = Checksum.Serialize(Checksum.Take(-1));
            try
            {
                ProbeRecording.SavePair(game, stage, next);
            }
            finally
            {
                if (!before.SequenceEqual(Checksum.Serialize(Checksum.Take(-1))) ||
                    Lock.NextTick != next || Driver.TicksRun != next)
                    throw new InvalidDataException("Cloud save changed the simulation boundary");
            }
            // A reader must never see an incomplete or unverified pair.
            Directory.Move(stage, Path.Combine(CloudDirectory, "saves", revision));
            Mark(Path.Combine(CloudDirectory, "latest"), revision);
            if (final) Mark(Path.Combine(CloudDirectory, "finished"), revision);
            Log.Info($"CLOUD SAVE complete next={next} final={final}");
            return true;
        }
        catch (Exception error)
        {
            if (requested) Mark(Path.Combine(CloudDirectory, "save.failed"), revision);
            Log.Error("CLOUD SAVE failed", error);
            if (error is InvalidDataException) throw;
            return false;
        }
        finally
        {
            stop.Set();
            pulse?.Join();
            if (wasRunning) clock.Start();
            SetLocalPaused(paused);
            if (requested) File.Delete(request);
        }
    }
}
