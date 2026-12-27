using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Reflection;
using System.Text;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// RoomMayors still owns the actual election, candidate binding and voting.
// A native seat must not invoke the winner's button: that path grants all
// rewards again, including physical pickups when the stockpile is full.
public static partial class Mayors
{
    [ThreadStatic] static object nativeWindow;
    [ThreadStatic] static string nativeWinner;
    [ThreadStatic] static long nativeDecisionTick;

    // ShowPrefix opens the round before the candidate closure exists. The
    // close clears that closure before invoking the game's pause setter.
    // A paused seat may never advance another tick until the player resumes.
    internal static bool NativeModalPause => _roundOpen || nativeWindow != null;

    // Validate against both original candidate objects before looking at
    // the state update. Close only after its history confirms the winner.
    internal static string NativeDecision(byte[] data, long tick)
    {
        if (!ReplayClock.NativeSeat || !Session.LockstepRunning || SimContext.InSim ||
            Driver.InTick || tick < 0 || nativeWindow != null || RoomRound < 1)
            throw new InvalidDataException("Unexpected display election result");
        string name = ValidateDecision(data);
        object candidate = (data[0] == 0 ? _male : _female).GetValue(_latest);
        nativeWinner = Id(candidate);
        nativeDecisionTick = tick;
        nativeWindow = _latest;
        return name;
    }

    internal static void ConfirmNativeDecision(long tick, int added, string winner, bool first)
    {
        if (nativeWindow == null)
        {
            if (!first && (added != 0 || RoomRound != 0))
                throw new InvalidDataException("Missing native election decision");
            return;
        }
        if (first || !ReferenceEquals(nativeWindow, _latest) || tick != nativeDecisionTick ||
            RoomRound < 1 || added != 1 || winner != nativeWinner)
            throw new InvalidDataException("Native mayor history disagrees with the decision");

        var window = G.F("Class39+<>c__DisplayClass208_0::zxwindow_0").GetValue(nativeWindow);
        if (window == null) throw new InvalidDataException("Missing native mayor window");
        _suppressPauseUntil = tick;
        _latest = null;
        _roundOpen = false;
        nativeWinner = null;
        // Same close, sound and modal animation as the real button, with
        // no callback. Class54's result message comes via NativeEvents.
        try { G.M("ZX.GUI.ZXWindow::method_15").Invoke(window, new object[] { null }); }
        finally { nativeWindow = null; }
        Log.Info($"NATIVE MAYOR result tick={tick} round={_round} winner={winner}");
    }
}

// An independent first packet can represent an arbitrarily late return.
// Keep the existing save's history and definition modifiers as the base.
// NativeColony carries stockpiles and completed research, NativeWorld the
// actual spawned rewards, and this block the mayor UI and unspent bonuses.
internal sealed class NativeMayors
{
    const int MaxMayors = 64, MaxImages = 256, MaxBonuses = 1024, MaxIdBytes = 120;
    const int History = 1, Portraits = 2, Bonuses = 4, Due = 8, Full = History | Portraits | Bonuses;
    const string State = "ZX.ZXLevelState", Entry = State + "+MayorState";
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    static readonly Type EntryType = G.T(Entry);
    static readonly FieldInfo HistoryField = G.F(State + "::list_5"),
        ImagesField = G.F(State + "::list_4"), BonusField = G.F(State + "::dictionary_3"),
        DueField = G.F(State + "::bool_2"), Definitions = G.F("ZX.ZXMayor::dictionary_0"),
        Modifiers = G.F("ZX.ZXMayor::list_1");
    static readonly MethodInfo GetId = G.M(Entry + "::get_ID"), SetId = G.M(Entry + "::set_ID"),
        GetDay = G.M(Entry + "::get_Day"), SetDay = G.M(Entry + "::set_Day"),
        UpdateParameters = G.M("ZX.ZXDefaultParams::smethod_5");

    [ThreadStatic] static bool parametersOnly;
    internal static bool ParametersOnly => parametersOnly;

    readonly struct Record
    {
        internal readonly string Id;
        internal readonly int Day;
        internal Record(string id, int day)
        {
            Check(!string.IsNullOrEmpty(id) && Utf8.GetByteCount(id) <= MaxIdBytes && day >= -1, "bad record");
            foreach (char ch in id) Check(!char.IsControl(ch), "bad mayor ID");
            Id = id;
            Day = day;
        }
        internal Record(object item) : this((string)GetId.Invoke(item, null), (int)GetDay.Invoke(item, null)) {}
        internal object Create()
        {
            object item = Activator.CreateInstance(EntryType);
            SetId.Invoke(item, new object[] { Id });
            SetDay.Invoke(item, new object[] { Day });
            return item;
        }
    }

    readonly object level;
    readonly IList history;
    readonly List<ulong> portraits;
    readonly Dictionary<ulong, int> bonuses;
    ulong[] oldPortraits;
    KeyValuePair<ulong, int>[] oldBonuses;
    long last = -1;
    int oldCount = -1;

    internal NativeMayors()
    {
        level = Hud.LevelState();
        history = HistoryField.GetValue(level) as IList;
        portraits = ImagesField.GetValue(level) as List<ulong>;
        bonuses = BonusField.GetValue(level) as Dictionary<ulong, int>;
        Check(level != null && history != null && portraits != null && bonuses != null &&
            EntryType.IsValueType && HistoryField.FieldType == typeof(List<>).MakeGenericType(EntryType) &&
            DueField.FieldType == typeof(bool), "unsupported history layout");
    }

    static void Check(bool valid, string message)
    {
        if (!valid) throw new InvalidDataException("Native mayors: " + message);
    }

    void Begin(long tick, bool publishing)
    {
        Check(publishing != ReplayClock.NativeSeat && tick >= 0 && (last < 0 || tick == last + 1),
            "invalid frame sequence");
        Check(ReferenceEquals(level, Hud.LevelState()) && ReferenceEquals(history, HistoryField.GetValue(level)) &&
            ReferenceEquals(portraits, ImagesField.GetValue(level)) && ReferenceEquals(bonuses, BonusField.GetValue(level)),
            "level changed");
        Check(history.Count <= MaxMayors && portraits.Count <= MaxImages && bonuses.Count <= MaxBonuses,
            "oversized mayor history");
    }

    bool SamePortraits()
    {
        if (oldPortraits == null || oldPortraits.Length != portraits.Count) return false;
        for (int i = 0; i < oldPortraits.Length; i++) if (oldPortraits[i] != portraits[i]) return false;
        return true;
    }

    // ZXLevelState.method_11 addresses rewards by dictionary iteration
    // index. Preserve the authority's order even when two counts match.
    bool SameBonuses()
    {
        if (oldBonuses == null || oldBonuses.Length != bonuses.Count) return false;
        int i = 0;
        foreach (var pair in bonuses)
        {
            var old = oldBonuses[i++];
            if (old.Key != pair.Key || old.Value != pair.Value) return false;
        }
        return true;
    }

    internal void Write(BinaryWriter writer, long tick)
    {
        Begin(tick, true);
        // Original history grows by appending one immutable (ID, day)
        // pair when the real authority callback commits a mayor.
        int flags = (history.Count != oldCount ? History : 0) |
            (!SamePortraits() ? Portraits : 0) | (!SameBonuses() ? Bonuses : 0) |
            ((bool)DueField.GetValue(level) ? Due : 0);
        writer.Write((byte)flags);
        if ((flags & History) != 0)
        {
            writer.Write((byte)history.Count);
            foreach (object item in history)
            {
                var record = new Record(item);
                byte[] id = Utf8.GetBytes(record.Id);
                writer.Write((byte)id.Length);
                writer.Write(id);
                writer.Write(record.Day);
            }
            oldCount = history.Count;
        }
        if ((flags & Portraits) != 0)
        {
            oldPortraits = portraits.ToArray();
            writer.Write((ushort)oldPortraits.Length);
            foreach (ulong id in oldPortraits) writer.Write(id);
        }
        if ((flags & Bonuses) != 0)
        {
            oldBonuses = new KeyValuePair<ulong, int>[bonuses.Count];
            writer.Write((ushort)oldBonuses.Length);
            int i = 0;
            foreach (var pair in bonuses)
            {
                oldBonuses[i++] = pair;
                writer.Write(pair.Key);
                writer.Write(pair.Value);
            }
        }
        last = tick;
    }

    static object Definition(string id)
    {
        object value = (Definitions.GetValue(null) as IDictionary)?[id];
        Check(value != null && Modifiers.DeclaringType.IsInstanceOfType(value), "unknown mayor");
        return value;
    }

    Record[] ReadHistory(BinaryReader reader, out IList[] adjustments)
    {
        int count = reader.ReadByte();
        Check(count >= history.Count && count <= MaxMayors, "invalid history length");
        var records = new Record[count];
        adjustments = new IList[count - history.Count];
        for (int i = 0; i < count; i++)
        {
            int size = reader.ReadByte();
            Check(size > 0 && size <= MaxIdBytes, "invalid ID length");
            var data = reader.ReadBytes(size);
            if (data.Length != size) throw new EndOfStreamException("Truncated mayor ID");
            string id;
            try { id = Utf8.GetString(data); }
            catch (DecoderFallbackException ex) { throw new InvalidDataException("Invalid mayor ID", ex); }
            records[i] = new Record(id, reader.ReadInt32());
            var definition = Definition(id);
            if (i < history.Count)
            {
                var original = new Record(history[i]);
                Check(original.Id == id && original.Day == records[i].Day, "changed mayor history");
            }
            else adjustments[i - history.Count] = CheckedModifiers(definition);
        }
        return records;
    }

    static ulong[] ReadImages(BinaryReader reader)
    {
        int count = reader.ReadUInt16();
        Check(count <= MaxImages, "too many portraits");
        var images = new ulong[count];
        for (int i = 0; i < count; i++)
        {
            ulong id = reader.ReadUInt64();
            Check(id != 0 && DXProject.Current.ImageGalleryFromID(id) != null, "unknown portrait");
            images[i] = id;
        }
        return images;
    }

    static KeyValuePair<ulong, int>[] ReadBonuses(BinaryReader reader)
    {
        int count = reader.ReadUInt16();
        Check(count <= MaxBonuses, "too many bonus templates");
        var values = new KeyValuePair<ulong, int>[count];
        var keys = new HashSet<ulong>();
        for (int i = 0; i < count; i++)
        {
            ulong id = reader.ReadUInt64();
            int n = reader.ReadInt32();
            Check(id != 0 && keys.Add(id) && DXProject.Current.EntityTemplates.TryGetValue(id, out var template) &&
                template != null && n >= 0 && n <= 1000000, "invalid bonus template");
            values[i] = new KeyValuePair<ulong, int>(id, n);
        }
        return values;
    }

    static IList CheckedModifiers(object definition)
    {
        // Only the installed mayor table supplies the modifiers. Nothing
        // from the wire can select a parameter, property or operation.
        var mods = Modifiers.GetValue(definition) as IList;
        if (mods == null || mods.Count == 0) return null;
        // ColonyParams rewrites the two live-entity enumerations in the
        // original modifier code. The private build supplies empty results
        // here only, so refreshing stats cannot heal actors or recompute
        // building production. Verify those guards BEFORE closing the vote
        // window or appending any records, including a multi-mayor return.
        var sites = typeof(ColonyParams).GetField("_transpiled", G.All);
        Check(!parametersOnly && sites?.GetValue(null) is int n && n >= 2, "missing entity refresh guards");
        return mods;
    }

    static void DisplayModifiers(IList mods)
    {
        if (mods == null) return;
        parametersOnly = true;
        try { UpdateParameters.Invoke(null, new object[] { mods }); }
        finally { parametersOnly = false; }
    }

    void DisplayBonuses(KeyValuePair<ulong, int>[] values)
    {
        // The same command object can point to a different reward while
        // the player is still aiming it. Only end this exact local preview.
        var hud = Hud.Current();
        var command = hud == null ? null : Hud.F_Command.GetValue(hud);
        ulong before = NativeSlot.PreviewBonusId(command);
        bonuses.Clear();
        foreach (var pair in values) bonuses.Add(pair.Key, pair.Value);
        if (command == null || NativeSlot.PreviewBonusId(command) == before ||
            !ReferenceEquals(hud, Hud.Current()) || !ReferenceEquals(command, Hud.F_Command.GetValue(hud))) return;

        // Use the same exit and refresh as Patches.LocalCommandUiTail.
        G.M("Class54::method_59").Invoke(hud, null);
        G.M("Class54::method_56").Invoke(hud, null);
        Session.Instance?.ShowNotice(NativeDispatch.SlotChanged, 3500);
    }

    internal void Read(BinaryReader reader, long tick)
    {
        Begin(tick, false);
        Check(!SimContext.InSim && !Driver.InTick, "unexpected simulation");
        int flags = reader.ReadByte();
        bool first = last < 0;
        Check((flags & ~(Full | Due)) == 0 && (!first || (flags & Full) == Full), "bad history mask");
        IList[] adjustments = null;
        var records = (flags & History) != 0 ? ReadHistory(reader, out adjustments) : null;
        var images = (flags & Portraits) != 0 ? ReadImages(reader) : null;
        var values = (flags & Bonuses) != 0 ? ReadBonuses(reader) : null;

        int count = records?.Length ?? history.Count;
        int original = history.Count, added = count - original;
        SimContext.EnterVisual();
        try
        {
            Mayors.ConfirmNativeDecision(tick, added, added > 0 ? records[count - 1].Id : null, first);
            if (records != null)
                for (int i = original; i < records.Length; i++)
                {
                    history.Add(records[i].Create());
                    DisplayModifiers(adjustments[i - original]);
                }
            if (images != null)
            {
                portraits.Clear();
                portraits.AddRange(images);
            }
            if (values != null) DisplayBonuses(values);
            bool due = (flags & Due) != 0;
            if ((bool)DueField.GetValue(level) != due) DueField.SetValue(level, due);
        }
        finally { SimContext.ExitVisual(); }
        if (records != null)
            Log.Info($"NATIVE MAYORS tick={tick} count={history.Count} added={added} bonuses={bonuses.Count}");
        last = tick;
    }
}
