using System;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using Peer = TABMP.MP.AuthorityWire.Peer;

namespace TABMP.MP;

// Authenticated native-room display messages. A writer can queue at most one
// control packet per direction. Neither command IDs, ACKs nor sim ticks are
// consumed here. Unsynchronised display activity must never stop the world.
internal sealed class NativeSocial
{
    internal const byte Message = 6;
    internal const long Header = long.MinValue + 5;
    const byte NameFlag = 1, PingFlag = 2, GhostFlag = 4, PauseFlag = 8, ResumeFlag = 16, RosterFlag = 128;
    const int PauseBits = PauseFlag | ResumeFlag;
    const int NameLength = 24;
    static readonly UTF8Encoding Utf8 = new UTF8Encoding(false, true);

    // Limit UTF-16 code units as the launcher does, without splitting a
    // surrogate pair. Reject multiline names and directional formatting.
    internal static string Clean(string name)
    {
        if (string.IsNullOrEmpty(name)) return "";
        var b = new StringBuilder(NameLength);
        for (int i = 0; i < name.Length && b.Length < NameLength; i++)
        {
            int width = char.IsSurrogatePair(name, i) ? 2 : 1;
            if (width == 1 && char.IsSurrogate(name[i])) continue;
            var kind = CharUnicodeInfo.GetUnicodeCategory(name, i);
            if (kind != UnicodeCategory.Control && kind != UnicodeCategory.Format &&
                kind != UnicodeCategory.LineSeparator && kind != UnicodeCategory.ParagraphSeparator)
            {
                if (b.Length + width > NameLength) break;
                b.Append(name, i, width);
            }
            i += width - 1;
        }
        return b.ToString().Trim();
    }

    static void WriteName(BinaryWriter w, string text)
    {
        byte[] bytes = Utf8.GetBytes(text);
        w.Write((byte)bytes.Length);
        w.Write(bytes);
    }

    // An empty name is valid for a player. Only an authority roster can
    // mark an unassigned guest with a length outside the name alphabet.
    const byte VacantName = 255;
    static string ReadName(BinaryReader r, bool allowVacant = false)
    {
        int length = r.ReadByte();
        if (allowVacant && length == VacantName) return null;
        if (length > NameLength * 3) throw new InvalidDataException("Display name too long");
        var bytes = r.ReadBytes(length);
        if (bytes.Length != length) throw new EndOfStreamException();
        string name;
        try { name = Utf8.GetString(bytes); }
        catch (DecoderFallbackException e) { throw new InvalidDataException("Invalid display name", e); }
        if (name != Clean(name)) throw new InvalidDataException("Invalid display name");
        return name;
    }

    internal sealed class Mark
    {
        internal readonly float X, Y;
        internal Mark(float x, float y) { X = x; Y = y; }
        internal static bool Valid(float x, float y) => Math.Abs(x) <= 1000000 && Math.Abs(y) <= 1000000;
        internal void Write(BinaryWriter w) { w.Write(X); w.Write(Y); }
        internal static Mark Read(BinaryReader r)
        {
            float x = r.ReadSingle(), y = r.ReadSingle();
            if (!Valid(x, y)) throw new InvalidDataException("Invalid ping");
            return new Mark(x, y);
        }
    }

    internal sealed class Preview
    {
        internal static readonly Preview Off = new Preview(RectangleF.Empty, false, 0, 0);
        internal readonly RectangleF Area;
        internal readonly bool Valid;
        internal readonly ulong Bad0, Bad1;
        internal bool On => this != Off;

        internal Preview(RectangleF area, bool valid, ulong bad0, ulong bad1)
        { Area = area; Valid = valid; Bad0 = bad0; Bad1 = bad1; }

        internal static bool Allowed(RectangleF a) =>
            Math.Abs(a.X) <= 4096 && Math.Abs(a.Y) <= 4096 &&
            a.Width > 0 && a.Width <= 20 && a.Height > 0 && a.Height <= 20;

        internal bool Same(Preview other) => other != null && Area == other.Area &&
            Valid == other.Valid && Bad0 == other.Bad0 && Bad1 == other.Bad1;

        internal void Write(BinaryWriter w)
        {
            w.Write((byte)(!On ? 0 : Valid ? 2 : 1));
            if (!On) return;
            w.Write(Area.X); w.Write(Area.Y); w.Write(Area.Width); w.Write(Area.Height);
            w.Write(Bad0); w.Write(Bad1);
        }

        internal static Preview Read(BinaryReader r)
        {
            int status = r.ReadByte();
            if (status == 0) return Off;
            if (status > 2) throw new InvalidDataException("Invalid placement preview");
            var area = new RectangleF(r.ReadSingle(), r.ReadSingle(), r.ReadSingle(), r.ReadSingle());
            if (!Allowed(area)) throw new InvalidDataException("Invalid preview coordinates");
            return new Preview(area, status == 2, r.ReadUInt64(), r.ReadUInt64());
        }
    }

    // One wake-up in the existing seat FIFO. While its writer is busy we
    // replace the cursor in place. ReadSocial flushes a throttled final move.
    internal sealed class Outbox
    {
        readonly object gate = new object();
        readonly Func<bool> schedule;
        bool queued, named;
        int pause;
        string name;
        Mark ping;
        Preview ghost, sent;
        long nextPing, nextGhost, refresh, pauseBudget;

        internal Outbox(Func<bool> schedule) { this.schedule = schedule; }

        bool Wake()
        {
            if (!queued) queued = schedule();
            return queued;
        }

        internal bool SetName(string value)
        {
            lock (gate)
            {
                if (named) return false;
                name = Clean(value);
                if (Wake()) return named = true;
                name = null;
                return false;
            }
        }

        internal bool Ping(float x, float y)
        {
            if (!Mark.Valid(x, y)) return false;
            lock (gate)
            {
                long now = Stopwatch.GetTimestamp();
                if (now < nextPing) return false;
                ping = new Mark(x, y);
                if (!Wake()) { ping = null; return false; }
                nextPing = now + Stopwatch.Frequency * 2 / 5;
                return true;
            }
        }

        // Always send the desired state, never a toggle. Allow a short
        // burst of immediate clicks, then coalesce held-key autorepeats.
        bool PauseDue(long now) => pause != 0 && pauseBudget < now + Stopwatch.Frequency / 2;

        internal bool Pause(bool paused)
        {
            lock (gate)
            {
                pause = paused ? PauseFlag : ResumeFlag;
                if (!PauseDue(Stopwatch.GetTimestamp()) || Wake()) return true;
                pause = 0;
                return false;
            }
        }

        internal bool Ghost(bool on, RectangleF area, bool valid, ulong bad0, ulong bad1)
        {
            if (on && !Preview.Allowed(area)) return false;
            lock (gate)
            {
                long now = Stopwatch.GetTimestamp();
                var next = on ? new Preview(area, valid, bad0, bad1) : Preview.Off;
                if (!queued && next.Same(sent) && now < refresh) { ghost = null; return true; }
                ghost = next;
                return now < nextGhost || Wake();
            }
        }

        internal void Flush()
        {
            lock (gate)
            {
                if (queued || (ghost == null && pause == 0)) return;
                long now = Stopwatch.GetTimestamp();
                if (PauseDue(now) || (ghost != null && now >= nextGhost)) Wake();
            }
        }

        internal void Write(BinaryWriter w)
        {
            string display;
            int state;
            Mark point;
            Preview cursor;
            lock (gate)
            {
                display = name; name = null;
                point = ping; ping = null;
                long now = Stopwatch.GetTimestamp();
                state = PauseDue(now) ? pause : 0;
                if (state != 0)
                {
                    pause = 0;
                    pauseBudget = Math.Max(pauseBudget, now) + Stopwatch.Frequency / 8;
                }
                cursor = now >= nextGhost ? ghost : null;
                if (cursor != null)
                {
                    ghost = null;
                    sent = cursor;
                    nextGhost = now + Stopwatch.Frequency / 10;
                    refresh = now + Stopwatch.Frequency * 4 / 5;
                }
                queued = false;
            }
            w.Write(Message);
            w.Write((byte)(state | (display != null ? NameFlag : 0) | (point != null ? PingFlag : 0) |
                           (cursor != null ? GhostFlag : 0)));
            if (display != null) WriteName(w, display);
            point?.Write(w);
            cursor?.Write(w);
        }
    }

    // One authenticated peer per process. No client-supplied seat number.
    // Permit an entire short-recovery burst, but stop a persistent flood
    // before it can accumulate work for the authority thread.
    internal sealed class Source
    {
        internal string Name;
        internal Mark Ping;
        internal Preview Ghost;
        internal long NextPing, NextGhost;
        int pause;
        long budget;

        internal bool? TakePause()
        {
            int requested = Interlocked.Exchange(ref pause, 0);
            return requested == 0 ? (bool?)null : requested == PauseFlag;
        }

        internal void Read(BinaryReader r)
        {
            long now = Stopwatch.GetTimestamp();
            if (budget > now + 16L * Stopwatch.Frequency)
                throw new InvalidDataException("Excess room display traffic");
            // 10 previews + 2.5 pings + 8 pause changes/s with headroom.
            budget = Math.Max(now, budget) + Stopwatch.Frequency / 24;
            byte flags = r.ReadByte();
            if (flags == 0 || (flags & PauseBits) == PauseBits ||
                (flags & ~(NameFlag | PingFlag | GhostFlag | PauseBits)) != 0)
                throw new InvalidDataException("Invalid display message");
            if ((flags & NameFlag) != 0 && Name != null) throw new InvalidDataException("Repeated display name");
            string display = (flags & NameFlag) != 0 ? ReadName(r) : null;
            var point = (flags & PingFlag) != 0 ? Mark.Read(r) : null;
            var ghost = (flags & GhostFlag) != 0 ? Preview.Read(r) : null;
            if (display != null) Volatile.Write(ref Name, display);
            if (point != null) Interlocked.Exchange(ref Ping, point);
            if (ghost != null) Interlocked.Exchange(ref Ghost, ghost);
            if ((flags & PauseBits) != 0) Interlocked.Exchange(ref pause, flags & PauseBits);
        }
    }

    sealed class Roster
    {
        internal int Online;
        internal readonly string[] Names;
        internal Roster(int players)
        {
            Names = new string[players];
            for (int i = 0; i < players; i++) Names[i] = "";
        }
    }

    // The socket reader coalesces updates. Only the UI thread invokes the
    // callbacks, and it never waits on the reader or the simulation.
    internal sealed class Inbox
    {
        readonly int slot, players;
        readonly Mark[] points;
        readonly Preview[] cursors;
        Roster pending, shown;
        int online;

        internal Inbox(int slot, int players)
        {
            this.slot = slot;
            this.players = players;
            points = new Mark[players];
            cursors = new Preview[players];
        }

        internal void Read(BinaryReader r)
        {
            int flags = r.ReadByte();
            if (flags != 0)
            {
                int active = flags & ~RosterFlag;
                if ((flags & RosterFlag) == 0 || active >= (1 << players) || (active & (1 << (slot - 1))) == 0)
                    throw new InvalidDataException("Invalid active seats");
                var roster = new Roster(players) { Online = active };
                for (int i = 0; i < players; i++)
                {
                    roster.Names[i] = ReadName(r, allowVacant: i != 0 && (active & (1 << i)) == 0);
                    if ((active & (1 << i)) == 0)
                    {
                        Interlocked.Exchange(ref points[i], null);
                        Interlocked.Exchange(ref cursors[i], null);
                    }
                }
                online = active;
                Interlocked.Exchange(ref pending, roster);
            }
            int pings = r.ReadByte(), ghosts = r.ReadByte();
            if (((pings | ghosts) & ~online) != 0 || (flags | pings | ghosts) == 0)
                throw new InvalidDataException("Invalid display source");
            for (int i = 0; i < players; i++)
            {
                if ((pings & (1 << i)) != 0) Interlocked.Exchange(ref points[i], Mark.Read(r));
                if ((ghosts & (1 << i)) != 0) Interlocked.Exchange(ref cursors[i], Preview.Read(r));
            }
        }

        internal void Drain(Action<int, string, bool> player, Action<int, float, float> ping,
                            Action<int, bool, RectangleF, bool, ulong, ulong> ghost)
        {
            var roster = Interlocked.Exchange(ref pending, null);
            if (roster != null)
            {
                for (int i = 0; i < players; i++)
                {
                    int bit = 1 << i;
                    bool active = (roster.Online & bit) != 0;
                    if (shown == null || roster.Names[i] != shown.Names[i] || ((roster.Online ^ shown.Online) & bit) != 0)
                        player?.Invoke(i + 1, roster.Names[i], active);
                }
                shown = roster;
            }
            if (shown == null) return;
            for (int i = 0; i < players; i++)
            {
                var mark = Interlocked.Exchange(ref points[i], null);
                var cursor = Interlocked.Exchange(ref cursors[i], null);
                if ((shown.Online & (1 << i)) == 0) continue;
                if (mark != null) ping?.Invoke(i + 1, mark.X, mark.Y);
                if (cursor != null) ghost?.Invoke(i + 1, cursor.On, cursor.Area, cursor.Valid, cursor.Bad0, cursor.Bad1);
            }
        }
    }

    readonly Peer[] peers;
    readonly Source[] previous;
    readonly Roster roster;
    readonly Mark[] points;
    readonly Preview[] cursors;
    readonly int[] pendingPings;
    readonly long[] pingExpires;
    int fresh;

    internal NativeSocial(Peer[] peers)
    {
        if (peers == null || peers.Length < 1 || peers.Length > AuthorityWire.MaxPlayers)
            throw new ArgumentException("Invalid room");
        this.peers = peers;
        previous = new Source[peers.Length];
        roster = new Roster(peers.Length);
        points = new Mark[peers.Length];
        cursors = new Preview[peers.Length];
        pendingPings = new int[peers.Length];
        pingExpires = new long[peers.Length];
    }

    byte[] Batch(bool names, int pings, int ghosts)
    {
        using var bytes = new MemoryStream(128);
        using var w = new BinaryWriter(bytes);
        w.Write(Header);
        w.Write((byte)(names ? RosterFlag | roster.Online : 0));
        if (names)
            foreach (var name in roster.Names)
                if (name == null) w.Write(VacantName);
                else WriteName(w, name);
        w.Write((byte)pings);
        w.Write((byte)ghosts);
        for (int i = 0; i < peers.Length; i++)
        {
            if ((pings & (1 << i)) != 0) points[i].Write(w);
            if ((ghosts & (1 << i)) != 0) cursors[i].Write(w);
        }
        return bytes.ToArray();
    }

    // Called by the authority between frames and during intentional pauses.
    // Preserve names during disconnections, but never carry a previous process's
    // unconsumed cursor into a new generation. An idle pump allocates nothing.
    internal void Pump()
    {
        int active = 0, pings = 0, ghosts = 0;
        long now = Stopwatch.GetTimestamp();
        bool changed = false;
        for (int i = 0; i < peers.Length; i++)
        {
            var peer = peers[i];
            var source = peer.Social;
            if (peer.Vacant)
            {
                // A new owner must not inherit another player's nickname,
                // even when that guest supplies no display name.
                if (roster.Names[i] != null) { roster.Names[i] = null; changed = true; }
                previous[i] = null;
                continue;
            }
            if (source == null || peer.Failure != null || peer.VerifiedTick < 0 || peer.Ending || peer.Reconnecting)
                continue;
            int bit = 1 << i;
            active |= bit;
            if (previous[i] != source)
            {
                roster.Names[i] = "";
                previous[i] = source;
                pendingPings[i] = 0;
                for (int sender = 0; sender < peers.Length; sender++) pendingPings[sender] &= ~bit;
                changed = true;
            }
            var name = Volatile.Read(ref source.Name);
            if (name != null && name != roster.Names[i]) { roster.Names[i] = name; changed = true; }
            if (now >= source.NextPing && Interlocked.Exchange(ref source.Ping, null) is Mark point)
            {
                points[i] = point;
                pingExpires[i] = now + Stopwatch.Frequency;
                source.NextPing = now + Stopwatch.Frequency / 3;
                pings |= bit;
            }
            if (now >= source.NextGhost && (cursors[i] = Interlocked.Exchange(ref source.Ghost, null)) != null)
            {
                source.NextGhost = now + Stopwatch.Frequency / 10;
                ghosts |= bit;
            }
        }
        if (changed || roster.Online != active) fresh = active;
        roster.Online = active;
        // A ping can arrive just as the previous roster is being written.
        // Retain only the latest point per sender for up to one second.
        int waiting = 0;
        for (int i = 0; i < peers.Length; i++)
        {
            int bit = 1 << i;
            if ((pings & bit) != 0) pendingPings[i] = active;
            else if ((active & bit) == 0 || now >= pingExpires[i]) pendingPings[i] = 0;
            else pendingPings[i] &= active;
            waiting |= pendingPings[i];
        }
        if ((fresh | waiting | ghosts) == 0) return;
        byte[] packet = null;
        int included = -1;
        bool names = fresh != 0;
        for (int i = 0; i < peers.Length; i++)
        {
            int bit = 1 << i;
            if ((active & bit) == 0 || (((fresh | waiting) & bit) == 0 && ghosts == 0)) continue;
            if (!peers[i].CanSendSocial) continue;
            int send = 0;
            for (int sender = 0; sender < peers.Length; sender++)
                if ((pendingPings[sender] & bit) != 0) send |= 1 << sender;
            if (send != included) { packet = Batch(names, send, ghosts); included = send; }
            // Under pressure cursor updates are expendable. The current
            // roster is retried until every connected seat is up to date.
            if (!peers[i].SendSocial(packet)) continue;
            fresh &= ~bit;
            for (int sender = 0; sender < peers.Length; sender++) pendingPings[sender] &= ~bit;
        }
    }
}
