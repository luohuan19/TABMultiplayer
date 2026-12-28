using System;
using System.IO;

namespace TABMP.MP;

// Fixed wire IDs. The client resolves its own assets and mixer settings.
internal enum MusicCue : byte
{
    Ambient = 0,
    Countdown1, Countdown2, Countdown3, CountdownFinal,
    Battle1, Battle2, Battle3, BattleFinal,
    End1, End2, End3, EndFinal
}

internal sealed class NativeScore
{
    // Stock restoration can request a track before the authority creates
    // NativeWorld. Keep that request until the first frame is published.
    static readonly object gate = new object();
    static volatile MusicCue observed;
    MusicCue? published;
    internal MusicCue Cue { get; private set; }

    internal static void Reset()
    {
        lock (gate) observed = MusicCue.Ambient;
    }

    internal static void Observe(MusicCue cue)
    {
        if (cue > MusicCue.EndFinal) return;
        lock (gate)
        {
            // The stock level can ask to end the swarm every quiet tick.
            // Only the first actual ending counts. A quiet tick cannot
            // interrupt the countdown or overwrite the chosen ending.
            if (cue < MusicCue.End1 || (observed >= MusicCue.Battle1 && observed <= MusicCue.BattleFinal))
                observed = cue;
        }
    }

    internal void Write(BinaryWriter w)
    {
        var cue = observed;
        w.Write((byte)cue);
        published = cue;
    }

    internal void WriteCheckpoint(BinaryWriter w)
    {
        // Do not sample a newer, unpublished request or replay an ending
        // to someone who was absent when the battle ended.
        var cue = published ?? throw new InvalidOperationException("No published music state");
        w.Write((byte)(cue >= MusicCue.End1 ? MusicCue.Ambient : cue));
    }

    internal void Read(BinaryReader r, bool returning)
    {
        var cue = (MusicCue)r.ReadByte();
        if (cue > MusicCue.EndFinal || (returning && cue >= MusicCue.End1))
            throw new InvalidDataException("Invalid native music state");
        Cue = cue;
    }
}
