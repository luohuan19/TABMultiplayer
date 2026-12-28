using System;
using System.Collections;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq.Expressions;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text;
using DXVision;
using HarmonyLib;
using TABMP.Game;

namespace TABMP.MP;

// The original frame HUD uses LevelEvents for the next swarm, a separate
// current event for the short countdown, and MiniMapIndicators for arrows.
// These are persistent state, unlike the one-shot messages in NativeEvents.
// Never tick an event, evaluate a script or advance an indicator's unit list.
internal sealed class NativeWarnings
{
    const int Events = 1, Pins = 2, Movement = 4, Full = Events | Pins;
    const int MaxEvents = 2048, MaxPins = 512, MaxText = 2048, TextBudget = 64 * 1024;
    const string Event = "ZX.GameSystems.ZXLevelEvent", Marker = "ZX.ZXMiniMapIndicator",
        Swarm = Marker + "InfectedSwarn", Info = Marker + "Info";
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);
    static readonly char[] LineBreak = { '\r', '\n' };
    static readonly Type EventType = G.T(Event), SwarmType = G.T(Swarm), InfoType = G.T(Info);
    static readonly FieldInfo Schedule = G.F("ZX.ZXLevelState::list_6"),
        Indicators = G.F("ZX.ZXLevelState::dxconcurrentList_0"),
        Current = G.F("Class54::zxlevelEvent_0"),
        Id = G.F(Event + "::int_9"), Visible = G.F(Event + "::bool_3"), Script = G.F(Event + "::string_2"),
        Triggered = G.F(Event + "::int_0"), Start = G.F(Event + "::int_1"),
        Notified = G.F(Event + "::int_8"), Cell = G.F(Marker + "::point_0"),
        Text = G.F(Marker + "::string_0"), Title = G.F(Marker + "::string_1"),
        Image = G.F(Info + "::ulong_0"), Hue = G.F(Info + "::int_0");
    static readonly MethodInfo Add = Indicators.FieldType.GetMethod("Add", new[] { G.T(Marker) }),
        Clear = Indicators.FieldType.GetMethod("Clear", Type.EmptyTypes);
    static readonly Func<object, Clock> Sample;
    static readonly Func<object, int> PinCount;

    static void Check(bool value)
    {
        if (!value) throw new InvalidDataException("Invalid native warning metadata");
    }

    struct Clock
    {
        public int Key, Count, Hour, Notices;
        public bool Shown;
        internal int Slot;
        internal bool Valid => Count >= 0 && Count <= 1000000 && Notices >= 0 && Notices <= 1000000 &&
            Hour >= -1000000 && Hour <= 1000000;
        internal bool Same(Clock c) => Key == c.Key && Count == c.Count && Hour == c.Hour && Notices == c.Notices;
    }

    static NativeWarnings()
    {
        Check(Schedule.FieldType == typeof(List<>).MakeGenericType(EventType) &&
            Current.FieldType == EventType && Add != null && Clear != null &&
            Indicators.FieldType.IsGenericType &&
            Indicators.FieldType.GetGenericTypeDefinition().FullName == "DXVision.DXConcurrentList`1");
        var arg = Expression.Parameter(typeof(object));
        var source = Expression.Convert(arg, EventType);
        MemberBinding Read(string name, FieldInfo field)
        {
            Check(field.DeclaringType == EventType && !field.IsStatic);
            return Expression.Bind(typeof(Clock).GetField(name), Expression.Field(source, field));
        }
        Sample = Expression.Lambda<Func<object, Clock>>(Expression.MemberInit(Expression.New(typeof(Clock)),
            Read(nameof(Clock.Key), Id), Read(nameof(Clock.Count), Triggered), Read(nameof(Clock.Hour), Start),
            Read(nameof(Clock.Notices), Notified), Read(nameof(Clock.Shown), Visible)), arg).Compile();
        PinCount = Expression.Lambda<Func<object, int>>(
            Expression.Property(Expression.Convert(arg, Indicators.FieldType), "Count"), arg).Compile();
    }

    // method_13 can evaluate user-map expressions or pick a random generator.
    // The view always uses a title supplied by the authority. Ordinarily that
    // is the result of the game's own notification for this exact occurrence.
    sealed class Caption
    {
        internal Clock Stamp;
        internal string Value;
    }
    static readonly ConditionalWeakTable<object, Caption> Captions = new ConditionalWeakTable<object, Caption>();
    static bool intercept;

    internal static void Install(Harmony h)
    {
        var method = G.M(Event + "::method_13");
        Check(!method.IsStatic && method.ReturnType == typeof(string) && method.GetParameters().Length == 0);
        if (ReplayClock.NativeSeat)
        {
            h.Patch(method, prefix: new HarmonyMethod(typeof(NativeWarnings), nameof(ViewCaption)));
            intercept = true;
        }
        else h.Patch(method, postfix: new HarmonyMethod(typeof(NativeWarnings), nameof(ObserveCaption)));
    }

    static void ObserveCaption(object __instance, string __result)
    {
        var stamp = Sample(__instance);
        if (!stamp.Shown) return;
        var entry = Captions.GetValue(__instance, _ => new Caption());
        lock (entry)
        {
            entry.Stamp = stamp;
            entry.Value = Bounded(__result);
        }
    }

    // Loading during the countdown restores the active HUD pointer without
    // firing the notification again. Reuse the stock formatter once on a
    // private copy, never on the live event or on a client. Its two impure
    // paths are a nonempty Message (ZXCompiler) and an absent generator list
    // with no saved IDs (method_3, random selection).
    static string RestoredCaption(object item)
    {
        const string fallback = "事件倒计时";
        if (item.GetType() != EventType) return fallback;
        try
        {
            if (!string.IsNullOrEmpty((string)Script.GetValue(item))) return fallback;
            var generators = G.F(Event + "::list_0");
            var ids = G.F(Event + "::list_1");
            if (!generators.FieldType.IsGenericType ||
                generators.FieldType.GetGenericTypeDefinition() != typeof(List<>) ||
                ids.FieldType != typeof(List<string>)) return fallback;
            var copy = typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)
                .Invoke(item, null);
            var names = (List<string>)ids.GetValue(item);
            var cached = (IList)generators.GetValue(item);
            // The getter resolves saved IDs by configuration name into a new
            // list on the copy. If neither list survived, omit the direction.
            ids.SetValue(copy, names == null ? new List<string>() : new List<string>(names));
            if (cached != null || names == null || names.Count == 0)
            {
                var detached = (IList)Activator.CreateInstance(generators.FieldType);
                if (cached != null)
                    foreach (var generator in cached) detached.Add(generator);
                generators.SetValue(copy, detached);
            }
            string value = Bounded((string)G.M(Event + "::method_13").Invoke(copy, null));
            if (!string.IsNullOrWhiteSpace(value)) return value;
        }
        catch (Exception ex) when (ex is TargetInvocationException || ex is MemberAccessException ||
                                   ex is ArgumentException || ex is InvalidCastException)
        {
            Log.Info("NATIVE WARNINGS saved caption unavailable " + ex.GetBaseException().GetType().Name);
        }
        return fallback;
    }

    static string CaptionFor(object item, Clock clock, bool first)
    {
        bool restore = first && clock.Notices > clock.Count;
        if (!Captions.TryGetValue(item, out var entry))
        {
            if (!restore) return "";
            entry = Captions.GetValue(item, _ => new Caption());
        }
        lock (entry)
        {
            if (clock.Same(entry.Stamp)) return entry.Value ?? "";
            if (!restore) return "";
            entry.Stamp = clock;
            return entry.Value = RestoredCaption(item);
        }
    }

    static bool ViewCaption(object __instance, ref string __result)
    {
        if (!Captions.TryGetValue(__instance, out var entry)) return true;
        __result = entry.Value;
        return false;
    }

    static bool Plain(string value)
    {
        foreach (char c in value)
            if ((char.IsControl(c) && c != '\r' && c != '\n' && c != '\t') ||
                (c >= '\u202a' && c <= '\u202e') || (c >= '\u2066' && c <= '\u2069')) return false;
        return true;
    }

    static string Bounded(string value)
    {
        if (string.IsNullOrEmpty(value) || value.Length > MaxText || !Plain(value)) return "";
        try { return Utf8.GetByteCount(value) <= MaxText ? value : ""; }
        catch (EncoderFallbackException) { return ""; }
    }

    static void Put(BinaryWriter w, string value)
    {
        var data = Utf8.GetBytes(value);
        w.Write((ushort)data.Length);
        w.Write(data);
    }

    static string Take(BinaryReader r, ref int budget)
    {
        int n = r.ReadUInt16();
        Check(n <= MaxText && (budget -= n) >= 0);
        var bytes = r.ReadBytes(n);
        if (bytes.Length != n) throw new EndOfStreamException();
        try
        {
            var value = Utf8.GetString(bytes);
            Check(Plain(value));
            return value;
        }
        catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid warning text", e); }
    }

    struct Pin
    {
        internal Point Location;
        internal ulong Icon; // 0 denotes the stock infected arrow, never a resource path.
        internal int Rotation;
        internal string Name, Detail;
        internal bool Same(Pin x) => Icon == x.Icon && Rotation == x.Rotation && Name == x.Name && Detail == x.Detail;
        // The stock minimap projects off-map spawns onto its edge.
        internal bool Valid => Location.X >= -4096 && Location.X <= 4096 &&
            Location.Y >= -4096 && Location.Y <= 4096 && Rotation >= -3600 && Rotation <= 3600;
    }

    sealed class Frame
    {
        internal readonly List<Clock> Clocks = new List<Clock>();
        internal readonly List<Pin> Markers = new List<Pin>();
        internal int Focus = -1;
        internal string Label = "";

        internal void Capture(object level, object hud, bool first)
        {
            Clocks.Clear();
            Focus = -1;
            Label = "";
            var selected = hud == null ? null : Current.GetValue(hud);
            if (Schedule.GetValue(level) is IList list)
                for (int i = 0; i < list.Count && i <= ushort.MaxValue && Clocks.Count < MaxEvents; i++)
                {
                    var item = list[i];
                    if (item == null) continue;
                    var clock = Sample(item);
                    if (!clock.Shown || !clock.Valid) continue;
                    if (ReferenceEquals(item, selected))
                    {
                        Focus = Clocks.Count;
                        Label = CaptionFor(item, clock, first);
                    }
                    clock.Slot = i;
                    Clocks.Add(clock);
                }

            Markers.Clear();
            int budget = TextBudget;
            if (!(Indicators.GetValue(level) is IEnumerable markers) || PinCount(markers) == 0) return;
            foreach (object marker in markers)
            {
                if (marker == null) continue;
                var pin = new Pin();
                if (marker.GetType() == InfoType)
                {
                    pin.Icon = (ulong)Image.GetValue(marker);
                    if (pin.Icon == 0) continue;
                    pin.Rotation = (int)Hue.GetValue(marker);
                }
                else if (marker.GetType() != SwarmType) continue;
                pin.Location = (Point)Cell.GetValue(marker);
                if (!pin.Valid) continue;
                pin.Name = Bounded((string)Title.GetValue(marker));
                pin.Detail = Bounded((string)Text.GetValue(marker));
                int bytes = Utf8.GetByteCount(pin.Name) + Utf8.GetByteCount(pin.Detail);
                if (bytes > budget) pin.Name = pin.Detail = "";
                else budget -= bytes;
                Markers.Add(pin);
                if (Markers.Count == MaxPins) break;
            }
        }

        internal int Changes(Frame old)
        {
            int flags = 0;
            if (Focus != old.Focus || Label != old.Label || Clocks.Count != old.Clocks.Count) flags = Events;
            for (int i = 0; flags == 0 && i < Clocks.Count; i++)
                if (Clocks[i].Slot != old.Clocks[i].Slot || !Clocks[i].Same(old.Clocks[i])) flags = Events;
            if (Markers.Count != old.Markers.Count) return flags | Pins;
            bool moved = false;
            for (int i = 0; i < Markers.Count; i++)
            {
                if (!Markers[i].Same(old.Markers[i])) return flags | Pins;
                moved |= Markers[i].Location != old.Markers[i].Location;
            }
            return moved ? flags | Movement : flags;
        }

        internal void Write(BinaryWriter w, int flags)
        {
            w.Write((byte)flags);
            if ((flags & Events) != 0)
            {
                w.Write((ushort)Clocks.Count);
                foreach (var c in Clocks)
                {
                    w.Write((ushort)c.Slot);
                    w.Write(c.Key);
                    w.Write(c.Count);
                    w.Write(c.Hour);
                    w.Write(c.Notices);
                }
                w.Write((short)Focus);
                if (Focus >= 0) Put(w, Label);
            }
            if ((flags & (Pins | Movement)) == 0) return;
            w.Write((ushort)Markers.Count);
            foreach (var pin in Markers)
            {
                w.Write((short)pin.Location.X);
                w.Write((short)pin.Location.Y);
                if ((flags & Pins) == 0) continue;
                w.Write(pin.Icon);
                if (pin.Icon != 0) w.Write((short)pin.Rotation);
                Put(w, pin.Name);
                Put(w, pin.Detail);
            }
        }
    }

    readonly object level = Hud.LevelState();
    readonly List<(int Index, object Marker)> drawn = new List<(int, object)>();
    Frame published = new Frame(), next = new Frame();
    object selected;
    long last = -1;
    bool reading;

    internal void Write(BinaryWriter w, long tick)
    {
        Check(!reading && tick >= 0 && tick == last + 1);
        next.Capture(level, Hud.Current(), last < 0);
        int flags = last < 0 ? Full : next.Changes(published);
        next.Write(w, flags);
        if ((flags & Full) != 0)
            Report(tick, next.Clocks.Count, next.Markers.Count);
        (next, published) = (published, next);
        last = tick;
    }

    internal void WriteCheckpoint(BinaryWriter w, long tick)
    {
        Check(!reading && last >= 0 && tick == last);
        published.Write(w, Full);
    }

    internal void Read(BinaryReader r, long tick)
    {
        Check(tick >= 0 && (last < 0 || reading && tick == last + 1));
        int flags = r.ReadByte();
        Check((flags & ~(Full | Movement)) == 0 && (flags & (Pins | Movement)) != (Pins | Movement) &&
            (last >= 0 || flags == Full));
        if ((flags & Events) != 0)
        {
            int n = r.ReadUInt16(), previous = -1;
            Check(n <= MaxEvents);
            next.Clocks.Clear();
            for (int i = 0; i < n; i++)
            {
                var c = new Clock { Slot = r.ReadUInt16(), Key = r.ReadInt32(), Count = r.ReadInt32(),
                    Hour = r.ReadInt32(), Notices = r.ReadInt32() };
                Check(c.Slot > previous && c.Valid);
                next.Clocks.Add(c);
                previous = c.Slot;
            }
            next.Focus = r.ReadInt16();
            Check(next.Focus >= -1 && next.Focus < n);
            int limit = MaxText;
            next.Label = next.Focus >= 0 ? Take(r, ref limit) : "";
        }
        if ((flags & (Pins | Movement)) != 0)
        {
            int n = r.ReadUInt16(), budget = TextBudget;
            bool move = (flags & Movement) != 0;
            Check(n <= MaxPins && (!move || (n != 0 && n == next.Markers.Count)));
            if (!move) next.Markers.Clear();
            for (int i = 0; i < n; i++)
            {
                var pin = move ? next.Markers[i] : new Pin();
                pin.Location = new Point(r.ReadInt16(), r.ReadInt16());
                if (!move)
                {
                    pin.Icon = r.ReadUInt64();
                    if (pin.Icon != 0) pin.Rotation = r.ReadInt16();
                    pin.Name = Take(r, ref budget);
                    pin.Detail = Take(r, ref budget);
                }
                Check(pin.Valid);
                if (move) next.Markers[i] = pin;
                else next.Markers.Add(pin);
            }
        }

        if ((flags & Events) != 0) ApplySchedule();
        var markers = Indicators.GetValue(level);
        if (markers != null)
        {
            if ((flags & Pins) != 0 || PinCount(markers) != drawn.Count) ApplyPins(markers);
            else if ((flags & Movement) != 0)
                foreach (var pin in drawn) Cell.SetValue(pin.Marker, next.Markers[pin.Index].Location);
        }
        reading = true;
        if ((flags & Full) != 0) Report(tick, bound, drawn.Count);
        last = tick;
    }

    int bound;
    void Report(long tick, int clocks, int markers)
    {
        Log.Info($"NATIVE WARNINGS tick={tick} clocks={clocks}/{next.Clocks.Count} active={next.Focus} " +
            $"caption={next.Label.Length} markers={markers}/{next.Markers.Count} " +
            $"shown={(reading ? selected != null : next.Focus >= 0)}");
    }

    static string LocalWarning(string value, bool caption = false)
    {
        // The stock formatter writes a heading followed by generator names.
        // Keep those names, the line endings and the authority's directions.
        int end = caption ? value.IndexOfAny(LineBreak) : -1;
        string heading = end < 0 ? value : value.Substring(0, end);
        string local = NativeNoticeText.Local(heading);
        if (local == heading) return value;
        string result = Bounded(end < 0 ? local : local + value.Substring(end));
        return result.Length == 0 ? value : result;
    }

    void ApplySchedule()
    {
        bound = 0;
        if (selected != null) Captions.Remove(selected);
        selected = null;
        // Match the same saved definition only. No event is ever created,
        // removed or selected by a name or script carried in the payload.
        var list = Schedule.GetValue(level) as IList;
        if (list != null)
            for (int i = 0; i < next.Clocks.Count; i++)
            {
                var c = next.Clocks[i];
                if (c.Slot >= list.Count || list[c.Slot] == null) continue;
                object item = list[c.Slot];
                var local = Sample(item);
                if (!local.Shown || c.Key != local.Key) continue;
                bound++;
                Start.SetValue(item, c.Hour);
                Triggered.SetValue(item, c.Count);
                Notified.SetValue(item, c.Notices);
                if (i == next.Focus && intercept)
                {
                    selected = item;
                    Captions.GetValue(item, _ => new Caption()).Value = string.IsNullOrEmpty((string)Script.GetValue(item))
                        ? LocalWarning(next.Label, true) : next.Label;
                }
            }
        var hud = Hud.Current();
        if (hud != null) Current.SetValue(hud, selected);
    }

    void ApplyPins(object markers)
    {
        Clear.Invoke(markers, null);
        drawn.Clear();
        for (int i = 0; i < next.Markers.Count; i++)
        {
            var pin = next.Markers[i];
            bool swarm = pin.Icon == 0;
            if (!swarm)
            {
                try { if (DXProject.Current.ImageGalleryFromID(pin.Icon) == null) continue; }
                catch (KeyNotFoundException) { continue; }
            }
            object marker = Activator.CreateInstance(swarm ? SwarmType : InfoType);
            if (!swarm)
            {
                Image.SetValue(marker, pin.Icon);
                Hue.SetValue(marker, pin.Rotation);
            }
            Cell.SetValue(marker, pin.Location);
            Title.SetValue(marker, swarm ? LocalWarning(pin.Name) : pin.Name);
            Text.SetValue(marker, swarm ? LocalWarning(pin.Detail) : pin.Detail);
            Add.Invoke(markers, new[] { marker });
            drawn.Add((i, marker));
        }
    }
}
