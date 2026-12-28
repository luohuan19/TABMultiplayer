using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Reflection;
using System.Text;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// Trailing section of an ordered native frame. Capture requests, not the
// result of playing a sound on the silent server. The receiving game's mixer,
// camera, cooldowns and notification settings make the final decision.
internal sealed class NativeEvents
{
    const int MaxCount = 2048, MaxBytes = 128 * 1024, MaxText = 768, MaxVariants = 48;
    const int MaxDuration = 600000, SoundBacklog = MaxCount * 4, MaxBacklog = SoundBacklog + MaxCount;
    enum Kind : byte
    {
        Alert = 1, Message, Marker, Effect, Timed, Variants, Limited, Distant, Subject,
        Veteran, EntityVoice, Wonder, Structure, Trained, Defense
    }
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    static readonly string[] Notifications = {
        "UnitsAttacked", "ResearchCompeted", "NewUnitsAvailable", "NewTechnologiesAvailable",
        "NewBuildingsAvailable", "InfectedAttackingWalls", "InfectedAttackingBuildings",
        "BuildingsInfected", "BuildingCompeted", "TrainArrival"
    };
    static readonly object[] Alerts = Array.ConvertAll(Notifications,
        name => Enum.Parse(G.T("ZX.ZXNotificationType"), name));
    static readonly object Effects = Enum.Parse(G.T("ZX.ZXSoundCategory"), "Effects");
    static readonly object Interface = Enum.Parse(G.T("ZX.ZXSoundCategory"), "Interface"),
        Voices = Enum.Parse(G.T("ZX.ZXSoundCategory"), "UnitVoices"),
        EntityVoice = Enum.Parse(G.T("ZX.ZXUniqueSoundType"), "EntityVoice");
    static readonly FieldInfo Sounds = G.F("Class51::class51_0");
    static readonly MethodInfo Notify = G.M("Class51::method_26"),
        Refusal = G.M("Class51::method_37"),
        Message = G.M("Class54::method_68"), Subject = G.M("Class54::method_69"), Marker = G.M("Class54::method_70"),
        Team = G.M("ZX.Entities.ZXEntity::get_Team"), Selectable = G.M("ZX.Entities.ZXEntity::method_12"),
        CanSelect = G.M("ZX.Components.CSelectable::get_Enabled"),
        Promotion = G.M("ZX.Entities.Human::method_41"), Economy = G.M("ZX.ZXLevelState::method_89"),
        Placement = G.M("ZX.Commands.Build::smethod_6"), Demolition = G.M("ZX.Commands.Destroy::vmethod_13"),
        Training = G.M("ZX.Commands.Train::vmethod_14"), Death = G.M("ZX.Components.CLife::method_2"),
        GroupSound = G.M("Class51::method_22"), Voice = G.M("Class51::method_14"),
        EntityVariants = G.M("Class51::method_16"),
        Effect = G.M("Class51::method_18"), Timed = G.M("Class51::method_19"),
        Variants = G.M("Class51::method_20"), Distant = G.M("Class51::method_21");
    static readonly object Player = Enum.Parse(Team.ReturnType, "Player");
    static volatile NativeEvents publisher;
    [ThreadStatic] static int wrapped;
    [ThreadStatic] static DXEntity speaker;
    static readonly Type Zombie = G.T("ZX.Entities.Zombie"),
        Tower = G.T("ZX.Entities.AttackTower"), Shocking = G.T("ZX.Entities.ShockingTower"),
        Executor = G.T("ZX.Entities.Executor"), Ballista = G.T("ZX.Entities.Ballista"),
        Portable = G.T("ZX.Entities.MachineWeaponPortable"), MachineGun = G.T("ZX.Entities.MachineGun");

    struct Item
    {
        internal Kind Code;
        internal Point? Cell;
        internal PointF Position;
        internal int Number;
        internal ulong Image, Actor, Model;
        internal ulong Single;
        internal byte[] Text;
        internal string LocalText;
        internal ulong[] Names;
        internal bool Sound => Positional || Code == Kind.Veteran || Code == Kind.EntityVoice ||
                               Code == Kind.Structure || Code == Kind.Trained;
        internal bool Positional => Code == Kind.Defense || Code >= Kind.Effect && Code <= Kind.Distant;
        internal int Bytes => Code == Kind.Wonder ? 26 : 24 + (Code == Kind.Subject ? 16 : 0) +
            (Text?.Length ?? 0) + (Names?.Length ?? (Single != 0 ? 1 : 0)) * 8;
    }

    readonly bool publishing;
    readonly Queue<Item> pending = new Queue<Item>();
    readonly List<Item> received = new List<Item>();
    readonly List<Item> shots = new();
    readonly Queue<Item> wonderCues = new();
    Dictionary<ulong, string> names = new(), ui = new(), voices = new();
    bool provisionalEffects = true;
    readonly long[] checkCatalogAt = new long[(int)Kind.EntityVoice + 1];
    readonly Dictionary<(Kind, ulong), (ulong[] Ids, List<string> Files)> groups = new();
    readonly ulong[] sortedIds = new ulong[MaxVariants];
    long last = -1, messages, alerts, effects, unavailable;
    long droppedSounds, droppedNotices;
    // Positional effects only. Count at the wire boundary and again at the
    // original mixer so alerts, voices and HUD cues cannot mask silent weapons.
    long positional, emptyGroups, mixerCalls, mixerAccepted, soundMissing, soundErrors;
    long defenses, defenseAccepted, structures, structureAccepted;
    readonly int[] groupSamples = Environment.GetEnvironmentVariable("TABMP_PROBE_AUDIO") == "1" ? new int[9] : null;

    internal static void Install(Harmony h, bool publishing)
    {
        publisher = null;
        if (!publishing) return;
        // The cell/entity wrappers both call method_67. Capture the outer
        // request once. A delegate, selected entity or command never crosses.
        void Hook(MethodInfo m, string name, bool wrapper = false) =>
            h.Patch(m, prefix: new HarmonyMethod(typeof(NativeEvents), name),
                finalizer: wrapper ? new HarmonyMethod(typeof(NativeEvents), nameof(Unwrap)) : null);
        Hook(Message, nameof(CellMessage), true);
        Hook(Subject, nameof(EntityMessage), true);
        Hook(G.M("Class54::method_67"), nameof(PlainMessage));
        Hook(Marker, nameof(MapMarker));
        Hook(Notify, nameof(Notification));
        // The two entity overloads forward to these positional ones.
        Hook(Effect, nameof(At));
        Hook(Timed, nameof(AtTimed));
        h.Patch(EntityVariants, prefix: new HarmonyMethod(typeof(NativeEvents), nameof(EnterSpeaker)),
            finalizer: new HarmonyMethod(typeof(NativeEvents), nameof(LeaveSpeaker)));
        Hook(Variants, nameof(AtVariants));
        Hook(Distant, nameof(AtDistant));
        Hook(GroupSound, nameof(GroupCue));
        Hook(Voice, nameof(VoiceCue));
        try
        {
            h.Patch(G.M("Class54::method_71"), prefix: new HarmonyMethod(typeof(NativeEvents), nameof(BeginWonder)),
                finalizer: new HarmonyMethod(typeof(NativeEvents), nameof(EndWonder)));
            Hook(G.M("Class51::method_24"), nameof(WonderCue));
        }
        catch (Exception ex)
        {
            Log.Warn("Native wonder details unavailable: " + ex.GetType().Name);
        }
    }

    internal NativeEvents(bool publishing)
    {
        this.publishing = publishing;
        if (publishing) publisher = this;
        else
        {
            LoadCatalog();
            NativeNoticeText.Prepare();
        }
    }

    // No filename, folder or path is accepted from another machine. IDs
    // resolve only to basenames from the matching local sound category.
    static string Leaf(string path)
    {
        if (string.IsNullOrEmpty(path)) return null;
        int start = Math.Max(path.LastIndexOf('/'), path.LastIndexOf('\\')) + 1;
        return start == 0 ? path : path.Substring(start);
    }

    static ulong Id(string path)
    {
        string name = Leaf(path);
        if (string.IsNullOrEmpty(name) || name.Length > 256 || name == "." || name == "..") return 0;
        ulong id = 14695981039346656037UL;
        foreach (char c in name)
        {
            if (char.IsControl(c) || c == ':') return 0;
            id = unchecked((id ^ char.ToUpperInvariant(c)) * 1099511628211UL);
        }
        return id;
    }

    static Dictionary<string, List<string>> ManagerCatalog() =>
        G.F("Class51::dictionary_2")?.GetValue(null) as Dictionary<string, List<string>>;

    Dictionary<ulong, string> Bank(Kind kind) =>
        kind == Kind.Veteran ? ui : kind == Kind.EntityVoice ? voices : names;

    static bool Index(ref Dictionary<ulong, string> bank, List<string> entries,
                      Dictionary<ulong, string> previous = null)
    {
        bool logical = false;
        foreach (string path in entries)
        {
            string leaf = Leaf(path);
            ulong id = Id(leaf);
            if (id == 0) continue;
            if (!leaf.EndsWith(".dxsound", StringComparison.OrdinalIgnoreCase)) logical = true;
            if (bank.TryGetValue(id, out var other))
            {
                if (other == null || string.Equals(other, leaf, StringComparison.OrdinalIgnoreCase)) continue;
                leaf = null; // ambiguous local ID
            }
            // A genuinely missing sound may keep being requested. Copy the
            // live index only on a change, and publish after enumeration.
            if (ReferenceEquals(bank, previous)) bank = new Dictionary<ulong, string>(previous);
            bank[id] = leaf;
        }
        return logical;
    }

    void LoadCatalog()
    {
        // Class51.smethod_3 initially takes SoundListPerFolder, but can replace
        // it with SoundsFilesCache.zxsounds. On packaged GOG installs that is
        // the game's logical name list, while the directory can contain only
        // numbered .dxsound files. Read the same resolved list as the weapon
        // commands, without invoking the loader or modifying its cache.
        Dictionary<string, List<string>> catalog = null;
        try
        {
            catalog = ManagerCatalog();
        }
        catch (Exception error)
        {
            Log.Warn("NATIVE EVENTS sound manager catalog unavailable: " + error.GetType().Name);
        }
        bool fromManager = catalog != null && catalog.Count != 0;
        if (!fromManager)
        {
            // The directory getter can fail on a machine without audio.
            // The player must still be able to join and receive HUD events.
            try
            {
                var property = typeof(DXProject).GetProperty("SoundListPerFolder", G.All);
                catalog = property?.GetValue(DXProject.Current) as Dictionary<string, List<string>>;
            }
            catch (TargetInvocationException error)
            {
                Log.Warn("NATIVE EVENTS sound catalog unavailable: " + (error.InnerException ?? error).GetType().Name);
                return;
            }
        }
        if (catalog != null) IndexCatalog(catalog, fromManager);
        Log.Info($"NATIVE EVENTS localEffects={names.Count} interface={ui.Count} voices={voices.Count} " +
                 $"managerCatalog={(fromManager ? 1 : 0)}");
    }

    void IndexCatalog(IEnumerable<KeyValuePair<string, List<string>>> catalog, bool fromManager)
    {
        var effects = new Dictionary<ulong, string>();
        var controls = new Dictionary<ulong, string>();
        var units = new Dictionary<ulong, string>();
        bool logical = false;
        try
        {
            foreach (var pair in catalog)
            {
                if (pair.Value == null) continue;
                string folder = Leaf(pair.Key.TrimEnd('/', '\\'));
                if (string.Equals(folder, "Effects", StringComparison.OrdinalIgnoreCase))
                    logical |= Index(ref effects, pair.Value);
                else if (string.Equals(folder, "Interface", StringComparison.OrdinalIgnoreCase))
                    Index(ref controls, pair.Value);
                else if (string.Equals(folder, "UnitVoices", StringComparison.OrdinalIgnoreCase))
                    Index(ref units, pair.Value);
            }
        }
        catch (Exception error)
        {
            // Either dictionary or a category's list can still be loading.
            Log.Warn("NATIVE EVENTS sound index deferred: " + error.GetType().Name);
            return;
        }
        names = effects;
        ui = controls;
        voices = units;
        provisionalEffects = !fromManager || !logical;
    }

    // Class51 may finish each category independently. Retry a missing
    // name at most once per second of simulation per category. Existing
    // manager names remain valid while the next batch is being populated.
    void ResolveBank(Kind kind)
    {
        checkCatalogAt[(int)kind] = last + 30;
        try
        {
            var catalog = ManagerCatalog();
            if (catalog == null) return;
            string folder = kind == Kind.Veteran ? "Interface" : kind == Kind.EntityVoice ? "UnitVoices" : "Effects";
            var previous = Bank(kind);
            var resolved = kind == Kind.Effect && provisionalEffects ? new Dictionary<ulong, string>() : previous;
            bool logical = false;
            foreach (var pair in catalog)
                if (pair.Value != null && string.Equals(Leaf(pair.Key.TrimEnd('/', '\\')), folder,
                                                        StringComparison.OrdinalIgnoreCase))
                    logical |= Index(ref resolved, pair.Value, previous);
            if ((kind == Kind.Effect && !logical) || ReferenceEquals(resolved, previous)) return;
            // Keep shuffled lists and cooldowns for unchanged local names.
            // Never combine a stale inventory with the manager's whitelist.
            foreach (var key in new List<(Kind, ulong)>(groups.Keys))
            {
                if (key.Item1 != kind) continue;
                foreach (var leaf in groups[key].Files)
                    if (!resolved.TryGetValue(Id(leaf), out string current) || current != leaf)
                    {
                        groups.Remove(key);
                        break;
                    }
            }
            if (kind == Kind.Veteran) ui = resolved;
            else if (kind == Kind.EntityVoice) voices = resolved;
            else { names = resolved; provisionalEffects = false; }
            Log.Info($"NATIVE EVENTS localEffects={names.Count} managerCatalog=1 refreshed=1 bank={folder} entries={resolved.Count}");
        }
        catch (Exception)
        {
            // The game may still be populating its catalog. Retain the
            // working local index and try again at the next boundary.
        }
    }

    // Called from concurrent server tile workers. Never perform network or
    // disk I/O, touch the client's HUD or hold this lock while replaying.
    void Push(Item item)
    {
        lock (pending)
        {
            // An unusually dense battle can emit more cosmetic requests
            // than the mixer could play. Keep accepted events in FIFO order,
            // reserve a further batch for HUD messages and never tear down
            // the simulation because the presentation queue is saturated.
            if (pending.Count >= SoundBacklog && item.Sound) droppedSounds++;
            else if (pending.Count >= MaxBacklog) droppedNotices++;
            else pending.Enqueue(item);
        }
    }

    static NativeEvents Source => SimContext.InSim || Driver.InTick ? publisher : null;

    // The vote ends between ticks. Use its final, active-seat counts once
    // and let the next ordinary HUD batch carry the outcome to the players.
    internal static void ElectionResult(int first, int second)
    {
        var source = publisher;
        if (source == null || first + second <= 1) return;
        string message = first == second
            ? $"执政官投票 {first} 比 {second} 平票，已随机选出。"
            : Math.Min(first, second) == 0
                ? $"执政官投票全票通过，共 {first + second} 票。"
                : $"执政官投票 {Math.Max(first, second)} 比 {Math.Min(first, second)}，多数票当选。";
        source.Push(new Item { Code = Kind.Message, Number = Color.Gold.ToArgb(), Text = Utf8.GetBytes(message) });
    }
    static bool ValidCell(Point? p) => !p.HasValue ||
        ((uint)p.Value.X < 4096 && (uint)p.Value.Y < 4096);
    static bool ValidPosition(PointF p) => Math.Abs(p.X) <= 1000000f && Math.Abs(p.Y) <= 1000000f;
    static bool Plain(string text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > MaxText) return false;
        foreach (char c in text)
            if ((char.IsControl(c) && c != '\r' && c != '\n' && c != '\t') ||
                (c >= '\u202a' && c <= '\u202e') || (c >= '\u2066' && c <= '\u2069')) return false;
        return true;
    }

    static void Notification(object __0, Point? __1)
    {
        var source = Source;
        if (source == null || !ValidCell(__1)) return;
        int index = Array.IndexOf(Alerts, __0);
        if (index >= 0) source.Push(new Item { Code = Kind.Alert, Number = index, Cell = __1 });
    }

    static void Text(Kind kind, Point? cell, string message, int number, DXProjectImage image, DXEntity actor = null)
    {
        var source = Source;
        if (source == null || !ValidCell(cell) || !Plain(message)) return;
        byte[] bytes;
        try { bytes = Utf8.GetBytes(message); }
        catch (EncoderFallbackException) { return; }
        if (bytes.Length > MaxText) return;
        var item = new Item { Code = kind, Cell = cell, Number = number, Image = image?.ID ?? 0, Text = bytes };
        if (actor != null && !actor.Disposed && actor.ID != 0 && actor.Template?.ID is ulong model && model != 0 &&
            Hud.ZXEntityType.IsInstanceOfType(actor))
        {
            item.Code = Kind.Subject;
            item.Actor = actor.ID;
            item.Model = model;
        }
        source.Push(item);
    }

    static void CellMessage(Point? __0, string __1, Color __2, DXProjectImage __3, out bool __state)
    {
        __state = true;
        if (wrapped++ == 0) Text(Kind.Message, __0, __1, __2.ToArgb(), __3);
    }

    static void EntityMessage(DXEntity __0, string __1, Color __2, DXProjectImage __3, out bool __state)
    {
        __state = true;
        if (wrapped++ == 0) Text(Kind.Message, __0?.Cell, __1, __2.ToArgb(), __3, __0);
    }

    static void Unwrap(bool __state) { if (__state) wrapped--; }

    static void PlainMessage(string __0, Color __1, DXProjectImage __2)
    {
        if (wrapped == 0) Text(Kind.Message, null, __0, __1.ToArgb(), __2);
    }

    static void MapMarker(Point __0, string __1, DXProjectImage __2, int __3)
    {
        if (__3 > 0 && __3 <= MaxDuration) Text(Kind.Marker, __0, __1, __3, __2);
    }

    static void Audio(Kind kind, object category, PointF pos, string single, List<string> variants, int ms = 0)
    {
        var source = Source;
        if (source == null || !Effects.Equals(category) || !ValidPosition(pos) || ms < 0 || ms > MaxDuration) return;
        if (kind <= Kind.Timed)
        {
            ulong id = Id(single);
            if (id != 0) source.Push(new Item { Code = kind, Position = pos, Number = ms, Single = id });
            return;
        }
        if (source.groupSamples != null) source.SampleGroup(kind == Kind.Defense ? Kind.Variants : kind, variants);
        if (variants == null || variants.Count == 0)
        {
            // The silent authority may have only empty sound directories.
            // No mixer call or sound playback is needed to diagnose that.
            System.Threading.Interlocked.Increment(ref source.emptyGroups);
            return;
        }
        source.Group(kind, variants, pos);
    }

    // Offline probes only. Identify empty requests by their stock call sites.
    // Do not log paths, sound names, positions or any player-provided data.
    void SampleGroup(Kind kind, List<string> variants)
    {
        int status = variants == null ? 0 : variants.Count == 0 ? 1 : 2;
        int n = System.Threading.Interlocked.Increment(ref groupSamples[3 * ((int)kind - (int)Kind.Variants) + status]);
        if (n > 4 && (n & (n - 1)) != 0) return;
        try
        {
            var trace = new StackTrace(1, false);
            string callers = "";
            for (int i = 0, count = 0; i < Math.Min(20, trace.FrameCount) && count < 4; i++)
            {
                var frame = trace.GetFrame(i);
                var method = frame?.GetMethod();
                if (frame != null && method?.DeclaringType == null)
                    method = Harmony.GetOriginalMethodFromStackframe(frame);
                var owner = method?.DeclaringType;
                if (owner == null || owner.Assembly != Team.DeclaringType.Assembly || owner == typeof(NativeEvents)) continue;
                callers += (count++ == 0 ? "" : "/") + owner.Name + "." + method.Name;
            }
            Log.Info($"NATIVE AUDIO kind={kind} choices={variants?.Count ?? -1} sample={n} callers={callers}");
        }
        catch (Exception) { } // Optional sampling must not interrupt the game.
    }

    void Group(Kind kind, List<string> variants, PointF pos = default)
    {
        int n = variants?.Count ?? 0;
        if (n < 1 || n > MaxVariants) return;
        var ids = new ulong[n];
        for (int i = 0; i < n; i++)
            if ((ids[i] = Id(variants[i])) == 0) return;
        Push(new Item { Code = kind, Position = pos, Names = ids });
    }

    static void At(object __0, PointF __1, string __2) => Audio(Kind.Effect, __0, __1, __2, null);
    static void AtTimed(object __0, PointF __1, string __2, int __3) => Audio(Kind.Timed, __0, __1, __2, null, __3);
    // The entity overload forwards synchronously to the positional one.
    // Carry the source down that call only, including nested and failed calls.
    static void EnterSpeaker(DXEntity __1, out DXEntity __state)
    {
        __state = speaker;
        speaker = __1;
    }
    static void LeaveSpeaker(DXEntity __state) => speaker = __state;
    static bool Defense(DXEntity e) => e != null && (Tower.IsInstanceOfType(e) ||
        Shocking.IsInstanceOfType(e) || Executor.IsInstanceOfType(e) || Ballista.IsInstanceOfType(e) ||
        Portable.IsInstanceOfType(e) || MachineGun.IsInstanceOfType(e));

    static void AtVariants(object __0, PointF __1, List<string> __2, bool __3)
    {
        // Only the camera-gated moans are reconstructed on each desktop.
        // Death, giant footsteps and weapon hits still belong to the server.
        if (__3 && Zombie.IsInstanceOfType(speaker)) return;
        Audio(__3 ? Kind.Limited : Defense(speaker) ? Kind.Defense : Kind.Variants, __0, __1, null, __2);
    }
    static void AtDistant(object __0, PointF __1, List<string> __2) => Audio(Kind.Distant, __0, __1, null, __2);

    // Observe the outer list request before the manager shuffles it. Only
    // the nearest game caller counts. In particular, Class51's exclusive
    // voice method can itself call its regular list method. Never echo a
    // HUD click or a unit's acknowledgement of another player's command.
    // Human.method_41 and CLife.method_2 have unpatchable exception filters.
    static bool From(MethodInfo hook, MethodInfo expected, MethodInfo alternative = null)
    {
        try
        {
            var trace = new StackTrace(1, false);
            for (int i = 0; i < Math.Min(trace.FrameCount, 8); i++)
            {
                var frame = trace.GetFrame(i);
                var method = frame?.GetMethod();
                if (frame != null && method?.DeclaringType == null)
                    method = Harmony.GetOriginalMethodFromStackframe(frame);
                if (method == null || method == hook || method.DeclaringType == typeof(NativeEvents)) continue;
                if (method == expected || method == alternative) return true;
                if (method.DeclaringType?.Assembly == Team.DeclaringType.Assembly) return false;
            }
        }
        catch (Exception) { } // Unsupported runtime: leave local playback alone.
        return false;
    }

    static void GroupCue(object __0, List<string> __1)
    {
        var source = Source;
        if (source == null || __1 == null || __1.Count == 0) return;
        if (Interface.Equals(__0) && From(GroupSound, Promotion))
            source.Group(Kind.Veteran, __1);
        // A successful Build can request both creation and selection, in
        // that order. A failed placement requests neither. Capture actual
        // requests, including a deferred retry after clearing the site.
        else if (Effects.Equals(__0) && From(GroupSound, Placement, Demolition))
            source.Group(Kind.Structure, __1);
        else if (Voices.Equals(__0) && From(GroupSound, Training))
            source.Group(Kind.Trained, __1);
    }

    static void VoiceCue(object __0, object __1, List<string> __2)
    {
        var source = Source;
        if (source != null && Voices.Equals(__0) && EntityVoice.Equals(__1) && __2?.Count > 0 &&
            From(Voice, Economy, Death))
            source.Group(Kind.EntityVoice, __2);
    }

    // Class55.method_7 uses a detached telescope template. The other
    // wonders schedule their window from Wonder.method_54 at frame start,
    // outside InSim. Observe the actual window calls, including repeated
    // constructions, rather than inferring them from a building's state.
    static readonly string[] WonderTypes = {
        "TheAcademy", "TheCrystalPalace", "TheGreatTelescope",
        "TheSpire", "TheTransmutator", "TheVictorious"
    };
    sealed class Wonder
    {
        internal readonly NativeEvents Stream;
        internal Item Item;
        internal Wonder(NativeEvents stream, Item item) { Stream = stream; Item = item; }
        internal static readonly Type[] Types = Array.ConvertAll(WonderTypes, name => G.T("ZX.Entities." + name));
    }
    [ThreadStatic] static Wonder opening;

    static void BeginWonder(DXEntity __0, out Wonder __state)
    {
        __state = opening;
        opening = null;
        var stream = publisher;
        if (stream == null || __0 == null) return;
        try
        {
            int index = Array.IndexOf(Wonder.Types, __0.GetType());
            if (index < 0 || !(__0.Template?.ID is ulong model) || model == 0) return;
            opening = new Wonder(stream, new Item {
                Code = Kind.Wonder, Number = index, Model = model, Actor = __0.InScene ? __0.ID : 0
            });
        }
        catch (Exception ex) { Log.Warn("Native wonder not recognized: " + ex.GetType().Name); }
    }

    static void WonderCue(object __0, string __1, bool __2)
    {
        // The first interface request is the wonder sting. The window's
        // own open/close clicks are intentionally local to its controls.
        if (opening != null && opening.Item.Single == 0 && !__2 && Interface.Equals(__0))
            opening.Item.Single = Id(__1);
    }

    static void EndWonder(Wonder __state, Exception __exception)
    {
        var item = opening;
        opening = __state;
        if (__exception == null && item != null && ReferenceEquals(item.Stream, publisher))
            item.Stream.Push(item.Item);
    }

    // A rejoining peer gets the current world without historical sounds
    // and notifications. This doesn't consume any live publisher events.
    internal static void WriteEmpty(BinaryWriter w, long tick)
    {
        if (tick < 0) throw new InvalidDataException("Invalid native event baseline");
        w.Write((ushort)0);
    }

    internal void Write(BinaryWriter w, long tick)
    {
        if (!publishing || tick != last + 1) throw new InvalidDataException("Discontinuous native event publication");
        lock (pending)
        {
            int bytes = sizeof(ushort), count = 0;
            foreach (var e in pending)
            {
                if (count == MaxCount || (bytes += e.Bytes) > MaxBytes) break;
                count++;
            }
            w.Write((ushort)count);
            for (int i = 0; i < count; i++)
            {
                var e = pending.Dequeue();
                w.Write((byte)e.Code);
                if (e.Code == Kind.Wonder)
                {
                    w.Write((byte)e.Number);
                    w.Write(e.Model);
                    w.Write(e.Actor);
                    w.Write(e.Single);
                    messages++;
                    continue;
                }
                if (e.Sound)
                {
                    if (e.Positional) { w.Write(e.Position.X); w.Write(e.Position.Y); positional++; }
                    if (e.Code == Kind.Timed) w.Write(e.Number);
                    w.Write((byte)(e.Names?.Length ?? 1));
                    if (e.Names == null) w.Write(e.Single);
                    else foreach (var id in e.Names) w.Write(id);
                    effects++;
                    continue;
                }
                w.Write(e.Cell.HasValue ? e.Cell.Value.X : -1);
                w.Write(e.Cell.HasValue ? e.Cell.Value.Y : -1);
                if (e.Code == Kind.Alert) { w.Write((byte)e.Number); alerts++; continue; }
                if (e.Code == Kind.Subject) { w.Write(e.Actor); w.Write(e.Model); }
                w.Write(e.Number);
                w.Write(e.Image);
                w.Write((ushort)e.Text.Length);
                w.Write(e.Text);
                messages++;
            }
        }
        last = tick;
        Report(tick);
    }

    static Item Parse(BinaryReader r)
    {
        var e = new Item { Code = (Kind)r.ReadByte() };
        if (e.Code < Kind.Alert || e.Code > Kind.Defense) throw new InvalidDataException("Unknown native event");
        if (e.Code == Kind.Wonder)
        {
            e.Number = r.ReadByte();
            e.Model = r.ReadUInt64();
            e.Actor = r.ReadUInt64();
            e.Single = r.ReadUInt64();
            if (e.Number >= WonderTypes.Length || e.Model == 0)
                throw new InvalidDataException("Invalid native wonder");
            return e;
        }
        if (e.Sound)
        {
            if (e.Positional) e.Position = new PointF(r.ReadSingle(), r.ReadSingle());
            if (e.Code == Kind.Timed) e.Number = r.ReadInt32();
            int count = r.ReadByte();
            if (!ValidPosition(e.Position) || e.Number < 0 || e.Number > MaxDuration ||
                count < 1 || count > MaxVariants || (e.Code <= Kind.Timed && count != 1))
                throw new InvalidDataException("Invalid native effect");
            if (e.Code <= Kind.Timed)
            {
                if ((e.Single = r.ReadUInt64()) == 0) throw new InvalidDataException("Empty effect ID");
                return e;
            }
            e.Names = new ulong[count];
            for (int i = 0; i < count; i++)
                if ((e.Names[i] = r.ReadUInt64()) == 0) throw new InvalidDataException("Empty effect ID");
            return e;
        }
        int x = r.ReadInt32(), y = r.ReadInt32();
        if (x != -1 || y != -1) e.Cell = new Point(x, y);
        if (!ValidCell(e.Cell)) throw new InvalidDataException("Invalid native message cell");
        if (e.Code == Kind.Alert)
        {
            e.Number = r.ReadByte();
            if (e.Number >= Alerts.Length) throw new InvalidDataException("Unknown native notification");
            return e;
        }
        if (e.Code == Kind.Subject)
        {
            e.Actor = r.ReadUInt64();
            e.Model = r.ReadUInt64();
            if (!e.Cell.HasValue || e.Actor == 0 || e.Model == 0)
                throw new InvalidDataException("Invalid native notification target");
        }
        e.Number = r.ReadInt32();
        e.Image = r.ReadUInt64();
        int n = r.ReadUInt16();
        if (n == 0 || n > MaxText || (e.Code == Kind.Marker &&
            (!e.Cell.HasValue || e.Number <= 0 || e.Number > MaxDuration)))
            throw new InvalidDataException("Invalid native message");
        var bytes = r.ReadBytes(n);
        if (bytes.Length != n) throw new EndOfStreamException("Truncated native message");
        try { e.LocalText = Utf8.GetString(bytes); }
        catch (DecoderFallbackException ex) { throw new InvalidDataException("Malformed native text", ex); }
        if (!Plain(e.LocalText)) throw new InvalidDataException("Invalid native text");
        return e;
    }

    internal void Read(BinaryReader r, long tick)
    {
        if (publishing || tick < 0 || (last >= 0 && tick > last + 1) || SimContext.InSim || Driver.InTick)
            throw new InvalidDataException("Invalid native event boundary");
        int count = r.ReadUInt16();
        if (count > MaxCount || r.BaseStream.Length - r.BaseStream.Position > MaxBytes)
            throw new InvalidDataException("Native event section too large");
        received.Clear();
        shots.Clear();
        // During a wave, impacts may fill all mixer channels before a tower
        // shot is considered. Let the local mixer consider those shots first
        // within this tick, retaining its camera, volume and cooldown rules.
        for (int i = 0; i < count; i++)
        {
            var item = Parse(r);
            (item.Code == Kind.Defense ? shots : received).Add(item);
        }
        if (r.BaseStream.Position != r.BaseStream.Length) throw new InvalidDataException("Unexpected event data");
        if (tick <= last) return;
        last = tick;
        int retries = tick >= checkCatalogAt[(int)Kind.Veteran] ? wonderCues.Count : 0;
        if (count == 0 && retries == 0) { Report(tick); return; }
        SimContext.EnterVisual();
        try
        {
            for (int i = 0; i < retries + count; i++)
            {
                int index = i - retries;
                var e = index < 0 ? wonderCues.Dequeue() : index < shots.Count ? shots[index] : received[index - shots.Count];
                if (e.Positional) positional++;
                try { Play(e, i < retries); }
                catch (Exception ex)
                {
                    var error = ex.InnerException ?? ex;
                    if (e.Positional)
                    {
                        if (error is FileNotFoundException || error is DirectoryNotFoundException) soundMissing++;
                        else soundErrors++;
                    }
                    if (++unavailable <= 3)
                        Log.Warn($"NATIVE EVENTS skipped {e.Code}: {error.GetType().Name}");
                }
            }
        }
        finally { SimContext.ExitVisual(); }
        Report(tick);
    }

    void Report(long tick)
    {
        if (tick == 0 || tick % 300 == 299)
        {
            if (!publishing)
                Log.Info($"NATIVE AUDIO defense={defenses} defenseAccepted={defenseAccepted} " +
                         $"structures={structures} structureAccepted={structureAccepted}");
            Log.Info($"NATIVE EVENTS tick={tick} messages={messages} alerts={alerts} effects={effects} unavailable={unavailable} " +
                     $"droppedSounds={droppedSounds} droppedNotices={droppedNotices} " +
                     $"positional={positional} emptyGroups={emptyGroups} mixerCalls={mixerCalls} " +
                     $"mixerAccepted={mixerAccepted} soundMissing={soundMissing} soundErrors={soundErrors}");
        }
    }

    // Class51 returns zero for declined requests (e.g. outside the local
    // camera or within a cooldown). A sound ID is not proof of audible output.
    void Mixed(object result)
    {
        mixerCalls++;
        if (result is int id && id != 0) mixerAccepted++;
    }

    // This non-positional UI sound belongs only to the issuing player.
    // It is deliberately excluded from the shared events and checkpoints.
    internal static void OrderRefused()
    {
        if (SimContext.InSim || Driver.InTick) return;
        SimContext.EnterVisual();
        try
        {
            object player = Sounds.GetValue(null);
            if (player != null) Refusal.Invoke(player, null);
        }
        catch (Exception) { } // A missing audio device must not end a seat.
        finally { SimContext.ExitVisual(); }
    }

    void Play(Item e, bool retryCue)
    {
        if (e.Code == Kind.Wonder) { ShowWonder(e, retryCue); return; }
        if (e.Cell.HasValue && !DXWorldGrid.ExistCell(e.Cell.Value)) { unavailable++; return; }
        if (e.Code == Kind.Alert)
        {
            Notify.Invoke(Sounds.GetValue(null), new object[] { Alerts[e.Number], e.Cell });
            alerts++;
            return;
        }
        if (e.Code == Kind.Message || e.Code == Kind.Marker || e.Code == Kind.Subject)
        {
            DXProjectImage icon = null;
            if (e.Image != 0)
            {
                try { icon = DXProject.Current.ImageGalleryFromID(e.Image); }
                catch (KeyNotFoundException) { } // Keep the notice even if this build lacks its icon.
            }
            // Map labels can be user-supplied. Only stock HUD notices use
            // the local game table, after validating the entire wire batch.
            string text = e.Code == Kind.Marker ? e.LocalText : NativeNoticeText.Local(e.LocalText);
            if (text != e.LocalText)
            {
                try { if (!Plain(text) || Utf8.GetByteCount(text) > MaxText) text = e.LocalText; }
                catch (EncoderFallbackException) { text = e.LocalText; }
            }
            if (e.Code == Kind.Marker) Marker.Invoke(Hud.Current(), new object[] { e.Cell.Value, text, icon, e.Number });
            else if (e.Code == Kind.Subject && SubjectActor(e) is DXEntity actor)
                Subject.Invoke(Hud.Current(), new object[] { actor, text, Color.FromArgb(e.Number), icon });
            else Message.Invoke(Hud.Current(), new object[] { e.Cell, text, Color.FromArgb(e.Number), icon });
            messages++;
            return;
        }
        if (e.Positional && !DXWorldGrid.ExistCell(DXWorldGrid.CellFromPoint(e.Position))) { unavailable++; return; }
        // Check a provisional directory once when playback actually starts.
        var kind = e.Positional || e.Code == Kind.Structure ? Kind.Effect :
                   e.Code == Kind.Trained ? Kind.EntityVoice : e.Code;
        if (kind == Kind.Effect && provisionalEffects && checkCatalogAt[(int)kind] == 0) ResolveBank(kind);
        if (e.Code <= Kind.Timed)
        {
            if (!names.TryGetValue(e.Single, out string single) && last >= checkCatalogAt[(int)Kind.Effect])
            {
                ResolveBank(Kind.Effect);
                names.TryGetValue(e.Single, out single);
            }
            if (single == null)
            {
                soundMissing++;
                unavailable++;
                return;
            }
            if (e.Code == Kind.Effect) Mixed(Effect.Invoke(Sounds.GetValue(null), new object[] { Effects, e.Position, single }));
            else Mixed(Timed.Invoke(Sounds.GetValue(null), new object[] { Effects, e.Position, single, e.Number }));
            effects++;
            return;
        }
        // Class51.method_5 shuffles its playback list in place and indexes
        // cooldowns by list identity. Keep that mutable list separate from
        // the whitelist key. Either engine may reorder the same variations.
        // Compare an exact multiset so repeated entries retain their weight.
        int count = e.Names.Length;
        Array.Copy(e.Names, sortedIds, count);
        Array.Sort(sortedIds, 0, count);
        ulong key = 14695981039346656037UL;
        for (int i = 0; i < count; i++)
            key = unchecked((key ^ sortedIds[i]) * 1099511628211UL);
        var groupKey = (kind, key);
        if (!groups.TryGetValue(groupKey, out var group))
        {
            if (groups.Count >= 4096) { unavailable++; return; }
            var bank = Bank(kind);
            if (last >= checkCatalogAt[(int)kind])
                foreach (var id in e.Names)
                    if (!bank.ContainsKey(id))
                    {
                        ResolveBank(kind);
                        bank = Bank(kind);
                        break;
                    }
            foreach (var id in e.Names)
                if (!bank.TryGetValue(id, out string file) || file == null)
                {
                    if (e.Positional) soundMissing++;
                    unavailable++;
                    return;
                }
            group = (new ulong[count], new List<string>(count));
            Array.Copy(sortedIds, group.Ids, count);
            foreach (var id in e.Names) group.Files.Add(bank[id]);
            groups.Add(groupKey, group);
        }
        else
        {
            if (group.Ids.Length != count || group.Files.Count != count) { unavailable++; return; }
            for (int i = 0; i < count; i++)
                if (group.Ids[i] != sortedIds[i]) { unavailable++; return; }
        }
        var list = group.Files;
        object player = Sounds.GetValue(null);
        if (e.Code == Kind.Veteran) GroupSound.Invoke(player, new object[] { Interface, list });
        else if (e.Code == Kind.Structure)
        {
            structures++;
            if (GroupSound.Invoke(player, new object[] { Effects, list }) is int id && id != 0) structureAccepted++;
        }
        else if (e.Code == Kind.Trained) GroupSound.Invoke(player, new object[] { Voices, list });
        else if (e.Code == Kind.EntityVoice) Voice.Invoke(player, new object[] { Voices, EntityVoice, list });
        else if (e.Code == Kind.Distant) Mixed(Distant.Invoke(player, new object[] { Effects, e.Position, list }));
        else
        {
            object result = Variants.Invoke(player, new object[] { Effects, e.Position, list, e.Code == Kind.Limited });
            if (e.Code == Kind.Defense)
            {
                defenses++;
                if (result is int id && id != 0) defenseAccepted++;
            }
            Mixed(result);
        }
        effects++;
    }

    // The stock modal manipulates the pause state on opening and again
    // after its closing animation. It can pop a newer election dialog.
    // Share its presentation and dedicated cue only. No template
    // entity may be constructed, initialized or edited for a notification.
    static class WonderText
    {
        static readonly FieldInfo cached = typeof(DXEntityTemplate).GetField("_Entity", G.All),
            definitions = G.F("Class39::dictionary_0");
        static readonly MethodInfo current = G.M("Class39::smethod_2"),
            parameters = G.M("ZX.Entities.ZXEntity::method_22"),
            bonus = G.M("ZX.Entities.Wonder::get_WonderBonusText"),
            title = G.M("ZX.ZXEntityDefaultParams::get_Name"),
            description = G.M("ZX.ZXEntityDefaultParams::get_Description");

        internal static (string Line, string Name, string Description, string Bonus) Local(Item e, DXEntityTemplate model)
        {
            Type type = Wonder.Types[e.Number];
            var actor = e.Actor != 0 ? DXGame.Current.GetEntityByID(e.Actor) : null;
            if (actor == null || actor.Disposed || !actor.InScene || actor.ID != e.Actor ||
                actor.GetType() != type || actor.Template?.ID != e.Model)
                actor = cached?.GetValue(model) as DXEntity;
            object values = actor?.GetType() == type && !actor.Disposed && actor.Template?.ID == e.Model
                ? parameters.Invoke(actor, null) : null;
            string reward = null;
            if (values != null) reward = bonus.Invoke(actor, null) as string;
            else if (!string.IsNullOrEmpty(model.Name) && definitions.GetValue(current.Invoke(null, null)) is IDictionary table)
                values = table[model.Name];
            if (values == null) return default;
            string name = title.Invoke(values, null) as string;
            string info = description.Invoke(values, null) as string;
            if (!Plain(info)) info = null;
            if (!Plain(reward)) reward = null;
            string detail = reward ?? info;
            if (!Plain(name) || detail == null || name == detail) return default;
            string line = name + " · " + detail;
            return Plain(line) ? (line, name, info == reward ? null : info, reward) : default;
        }
    }

    void ShowWonder(Item e, bool retryCue)
    {
        if (!DXProject.Current.EntityTemplates.TryGetValue(e.Model, out var model) ||
            model?.ID != e.Model || model.ClassType != Wonder.Types[e.Number]) { unavailable++; return; }
        var text = retryCue ? default : WonderText.Local(e, model);
        if (text.Line != null)
        {
            // The normal completion notice and its map location arrive
            // separately through Class54.method_68. Never send a second
            // success alert or point the camera at an unplaced telescope.
            bool duplicate = false;
            foreach (var other in received)
                if (other.LocalText == text.Line) { duplicate = true; break; }
            if (!duplicate)
            {
                if (!NativeWonder.TryShow(WonderTypes[e.Number], text.Name, text.Description, text.Bonus))
                    Message.Invoke(Hud.Current(), new object[] { null, text.Line, Color.Gold, null });
                messages++;
            }
        }
        if (e.Single == 0) return;
        // A completion is emitted only once. Share the Interface scan budget
        // with promotions and allow one retry, even on an otherwise idle tick.
        // The notification itself is never repeated or saved in a checkpoint.
        if (!FindCue(e.Single, out var file))
        {
            var before = ui;
            if (last >= checkCatalogAt[(int)Kind.Veteran]) ResolveBank(Kind.Veteran);
            if (ReferenceEquals(before, ui) || !FindCue(e.Single, out file))
            {
                if (!retryCue && wonderCues.Count < WonderTypes.Length) wonderCues.Enqueue(e);
                return;
            }
        }
        if (file == null) return;
        G.M("Class51::method_24").Invoke(Sounds.GetValue(null), new object[] { Interface, file, false });
        effects++;
    }

    // The game may omit a file extension. A known ambiguous name is final
    // (true with null), never a reason to guess between local files.
    bool FindCue(ulong id, out string file)
    {
        if (ui.TryGetValue(id, out file)) return true;
        foreach (string leaf in ui.Values)
        {
            int dot = leaf?.LastIndexOf('.') ?? -1;
            if (dot < 1 || Id(leaf.Substring(0, dot)) != id) continue;
            if (file != null) { file = null; return true; }
            file = leaf;
        }
        return file != null;
    }

    // The original entity wrapper centres on the unit's current cell and
    // selects it when the player clicks. A stale, converted or unselectable
    // target can still show a normal notice centred on the original cell.
    static DXEntity SubjectActor(Item item)
    {
        var actor = DXGame.Current.GetEntityByID(item.Actor);
        if (actor == null || actor.Disposed || !actor.InScene || actor.ID != item.Actor ||
            actor.Template?.ID != item.Model || !Hud.ZXEntityType.IsInstanceOfType(actor) ||
            !Player.Equals(Team.Invoke(actor, null))) return null;
        // Boarding a tower disables the selector but leaves it on the unit.
        var selector = Selectable.Invoke(actor, null);
        return selector != null && (bool)CanSelect.Invoke(selector, null) ? actor : null;
    }
}
