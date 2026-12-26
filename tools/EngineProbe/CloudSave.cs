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

    void SaveCloudBoundary(DXGame game, long next, bool final,
                           AuthorityWire.Peer[] peers = null, Stopwatch clock = null)
    {
        if (string.IsNullOrEmpty(CloudDirectory) || !PlayerRoom || !Replaying || Coop) return;
        string request = Path.Combine(CloudDirectory, "save.request");
        bool requested = File.Exists(request);
        if (!requested && !final) return;
        string revision = requested ? File.ReadAllText(request, MarkerEncoding) : "final";
        if (requested && (!Guid.TryParseExact(revision, "N", out var guid) || guid.ToString("N") != revision))
            throw new InvalidDataException("Invalid save request");
        if (EndGame.Active || !Mayors.CanCheckpoint || Ownership.On || Colonies.On ||
            Lock.NextTick != next || Lock.CanRun(next) || Driver.DeferredRanFor != next)
        {
            if (final) Log.Warn("CLOUD SAVE skipped at an incomplete boundary");
            return;
        }

        // Native saves must stay on the simulation thread. Keep only the
        // transport alive during long saves, using the normal bounded FIFO.
        using var stop = new ManualResetEventSlim(false);
        Thread pulse = null;
        if (!final)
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
        }
        catch (Exception error)
        {
            if (requested) Mark(Path.Combine(CloudDirectory, "save.failed"), revision);
            Log.Error("CLOUD SAVE failed", error);
            if (error is InvalidDataException) throw;
        }
        finally
        {
            stop.Set();
            pulse?.Join();
            clock?.Start();
            SetLocalPaused(paused);
            if (requested) File.Delete(request);
        }
    }
}
