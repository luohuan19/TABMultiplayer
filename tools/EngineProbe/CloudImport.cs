using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// Only cloud-prepare.sh sets this flag, for a fresh offline --record --continue.
// Keep the source slot outside the recording. A new map starts with settings
// alone. All paths stop before the recorder unpauses the simulation.
internal static class CloudImport
{
    static readonly string Phase = Environment.GetEnvironmentVariable("TABMP_CLOUD_IMPORT");
    internal static bool Active => !string.IsNullOrEmpty(Phase) &&
        Environment.GetEnvironmentVariable("TABMP_ENGINE_PROBE") == "headless-record";
    internal static bool Creating => Active && Phase == "new";

    internal static bool ValidInput(string recording)
    {
        int count = Directory.GetFileSystemEntries(recording).Length;
        if (Creating) return count == 1 && File.Exists(Path.Combine(recording, "settings.txt"));
        return count == 2 && File.Exists(Path.Combine(recording, "session.zxsav")) &&
            File.Exists(Path.Combine(recording, "session.zxcheck"));
    }

    internal static void ConfigureNew(Config cfg)
    {
        string file = Path.Combine(cfg.Continue, "settings.txt");
        long length = new FileInfo(file).Length;
        if (length <= 0 || length > 2048) throw new InvalidDataException("Invalid map settings size");
        string[] lines = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file)).Split('\n');
        if (lines.Length != 11 || lines[10] != "")
            throw new InvalidDataException("Expected exactly ten map settings");
        int line = 0;
        string Read(string key)
        {
            string text = lines[line++];
            if (!text.StartsWith(key + "=", StringComparison.Ordinal))
                throw new InvalidDataException("Missing map setting " + key);
            return text.Substring(key.Length + 1);
        }
        int Choice(string key, int min, int max)
        {
            string text = Read(key);
            if (text.Length != 1 || text[0] < '0' + min || text[0] > '0' + max)
                throw new InvalidDataException("Invalid map setting " + key);
            return text[0] - '0';
        }

        string name = Read("name");
        if (name.Length == 0 || name.Length > 16 || name != name.Trim())
            throw new InvalidDataException("Invalid map name");
        foreach (char c in name)
            if (!char.IsLetterOrDigit(c) && c != ' ' && c != '-')
                throw new InvalidDataException("Invalid map name");
        cfg.NewGameName = name;
        cfg.NewTheme = Choice("theme", 1, 6);
        string seed = Read("seed");
        if (seed.Length != 0 && (!Regex.IsMatch(seed, @"\A-?[0-9]{1,10}\z") ||
            !int.TryParse(seed, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out _)))
            throw new InvalidDataException("Invalid map seed");
        cfg.NewSeed = seed;
        cfg.NewDuration = SeedBook.Durations[Choice("duration", 0, SeedBook.Durations.Length - 1)];
        cfg.NewPopulation = SeedBook.Populations[Choice("population", 0, SeedBook.Populations.Length - 1)];
        cfg.MapScale = Choice("scale", 4, 8) / 4.0;
        cfg.ZombieSpread = Choice("spread", 0, 2);
        cfg.ZombieTypes = Choice("types", 0, 1);
        cfg.ZombieExtras = Choice("extras", 0, 1);
        int quick = Choice("quick", 0, 2);
        cfg.QuickStart = quick != 0;
        cfg.QuickTechs = quick != 2;
        cfg.HostGame = "new";
    }

    internal static string Slot(string recording)
    {
        if (Phase == "prepare") return Session.RecSave;
        if (Phase != "convert") throw new InvalidDataException("Unknown cloud import phase");
        return ReadSlot(recording, false);
    }

    internal static string ReadSlot(string recording, bool allowRecording)
    {
        string file = Path.Combine(Directory.GetParent(recording).FullName, "slot.txt");
        long length = new FileInfo(file).Length;
        if (length <= 0 || length > 247) throw new InvalidDataException("Invalid import slot length");
        string slot = new UTF8Encoding(false, true).GetString(File.ReadAllBytes(file));
        if (slot.Length == 0 || slot.Trim() != slot || slot.EndsWith(".", StringComparison.Ordinal) ||
            slot.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 || Path.GetFileName(slot) != slot ||
            slot[0] == '\uFEFF' || (!allowRecording && slot == Session.RecSave))
            throw new InvalidDataException("Invalid import slot");
        return slot;
    }

    internal static bool TryPrepare(Session session)
    {
        if (!Active) return false;
        if (session.Coop || !session.Recording || !DXGame.Current.Paused || EndGame.Active ||
            session.Lock.NextTick != 0 || Driver.TicksRun != 0 || SimContext.InSim ||
            SaveFilter.Blocked != 0 || !SaveFilter.Installed)
            throw new InvalidDataException("Cloud import requires a clean paused start");
        string directory = session.ProbeRunDirectory;
        // A multi-base save keeps ownership and the other colonies in a
        // .tabmp sidecar. A pair alone cannot reproduce those game rules.
        if (!Creating)
        {
            var center = G.T("ZX.Entities.CommandCenter") ??
                throw new InvalidDataException("Cannot verify the number of bases");
            if (DXGame.Current.EntitiesOfType(center).Take(2).Count() > 1)
            {
                Log.Warn("CLOUD IMPORT multiple bases");
                throw new InvalidDataException("Shared-base saves only");
            }
        }
        if (Phase == "convert")
        {
            // The original slot has been loaded by name. Only the game's save
            // operation can produce a pair that all clients can load as TABMP_Rec.
            ProbeRecording.SavePair(DXGame.Current, directory, 0);
        }
        else if (Phase == "prepare" || Creating)
        {
            if (Creating) session.CheckNewMap();
            // BeginRecording already wrote the room's real initial state.
            foreach (string file in new[] { "session.zxsav", "session.zxcheck", "header.txt", "start.bin", "grid.bin" })
                if (new FileInfo(Path.Combine(directory, file)).Length <= 0)
                    throw new InvalidDataException("Incomplete room start");
        }
        else throw new InvalidDataException("Unknown cloud import phase");
        if (session.Lock.NextTick != 0 || Driver.TicksRun != 0 || !DXGame.Current.Paused)
            throw new InvalidDataException("Simulation advanced while importing");
        Log.Info($"CLOUD IMPORT phase={Phase} ticks=0");
        session.Shutdown("cloud import complete");
        Diag.Shutdown("cloud import complete");
        Environment.Exit(0);
        return true;
    }
}

public sealed partial class Session
{
    string _cloudSlot;

    internal void CheckNewMap()
    {
        var map = CurrentMap() ?? throw new InvalidDataException("Expected a new survival map");
        Log.Info($"CLOUD MAP theme={map.Theme} seed={map.Seed} cells={map.Cells} duration={map.Duration} " +
                 $"population={map.Population} spread={Cfg.ZombieSpread} types={Cfg.ZombieTypes} " +
                 $"extras={Cfg.ZombieExtras} quick={Cfg.QuickStart} techs={Cfg.QuickTechs}");
        if (map.Theme != Cfg.NewTheme || map.Cells != SeedBook.CellsForScale(Cfg.MapScale) ||
            Math.Abs(map.Duration - Cfg.NewDuration) >= 0.01f || Math.Abs(map.Population - Cfg.NewPopulation) >= 0.01f ||
            (Cfg.NewSeed.Length > 0 && map.Seed != int.Parse(Cfg.NewSeed, CultureInfo.InvariantCulture)))
            throw new InvalidDataException("Generated survival map differs from the launcher settings");
    }

    bool TryCloudLoad()
    {
        if (!CloudImport.Active) return false;
        _replayLoadStarted = true;
        try
        {
            if (!Recording || Coop || Cfg.MaxTicks != 1 || !Cfg.SaveFilter || !SaveFilter.Installed)
                throw new InvalidOperationException("Expected an isolated, filtered cloud import");
            _runDir = Path.GetFullPath(Cfg.Continue);
            // Reuse the desktop seat's redirection for both the engine's load
            // and save calls. Do not touch a user's private Documents folder.
            seatSaves = Directory.CreateDirectory(Path.Combine(Cfg.ModDir, "import-" +
                Guid.NewGuid().ToString("N"))).FullName + Path.DirectorySeparatorChar;
            new Harmony("tabmp.cloud.import").Patch(G.M("Class39::smethod_13"),
                prefix: new HarmonyMethod(typeof(Session), nameof(SeatSaveDirectory)));
            CheckSeatSaveDirectory(SaveDir());
            if (CloudImport.Creating)
            {
                // Remain idle. HostSetupPump waits for the main menu, checks
                // account unlocks via HostNewSurvival and uses the native
                // generation, save and restart path before BeginRecording.
                CloudImport.ConfigureNew(Cfg);
                return true;
            }
            _cloudSlot = CloudImport.Slot(_runDir);
            // Conversion must preserve the original save. Apply quick start
            // only during the final preparation, as in BeginRecording.
            if (_cloudSlot == RecSave)
            {
                string quick = Environment.GetEnvironmentVariable("TABMP_CLOUD_QUICK") ?? "0";
                if (quick != "0" && quick != "1" && quick != "2")
                    throw new InvalidDataException("Invalid quick start setting");
                Cheat.Active = Cfg.QuickStart = quick != "0";
                Cfg.QuickTechs = quick != "2";
            }
            foreach (string ext in new[] { ".zxsav", ".zxcheck" })
                File.Copy(Path.Combine(_runDir, "session" + ext), Path.Combine(seatSaves, _cloudSlot + ext));
            State = SessionState.Loading;
            QueueMenuLoad();
        }
        catch (Exception ex)
        {
            Log.Error("Preparing cloud import failed", ex);
            Environment.Exit(3);
        }
        return true;
    }
}
