using System;
using System.Collections.Generic;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

// The simulation decides *when*. Only the desktop asks its original sound
// manager for music. The wire carries neither file names nor audio data.
internal sealed class NativeMusic
{
    // The three stock event variants and the final wave, in MusicCue order.
    // These parameterless getters return game-local identifiers. Resolve once
    // without opening files or evaluating event scripts on a mirror.
    static readonly int[] getters = { 2, 3, 4, 39, 58, 59, 60, 41, 55, 56, 57, 40 };
    static string[] names;
    static MethodInfo countdown, battle, end, stop;
    static FieldInfo current, countdownId, battleId;
    static Func<int, bool> playing;
    static Action<int, Action> originalDelay;
    static volatile bool installed, started;
    [ThreadStatic] static NativeMusic scheduling;

    internal static void Install(Harmony h, bool publishing)
    {
        installed = started = false;
        NativeScore.Reset();
        if (!publishing && ReplayClock.TestSeat) return;
        try
        {
            names = new string[getters.Length + 1];
            for (int i = 0; i < getters.Length; ++i)
            {
                names[i + 1] = (string)G.M("GClass149+GClass152::smethod_" + getters[i]).Invoke(null, null);
                if (string.IsNullOrEmpty(names[i + 1])) throw new MissingMemberException("Music identifier");
            }
            countdown = G.M("Class51::method_28");
            battle = G.M("Class51::method_27");
            end = G.M("Class51::method_29");
            HarmonyMethod Patch(string name) => new HarmonyMethod(typeof(NativeMusic), name);
            if (publishing)
            {
                // A silent server can return zero even when the event is active.
                // Capture the request before the mixer decides whether to play.
                h.Patch(countdown, prefix: Patch(nameof(ObserveCountdown)));
                h.Patch(battle, prefix: Patch(nameof(ObserveBattle)));
                h.Patch(end, prefix: Patch(nameof(ObserveEnd)));
            }
            else
            {
                current = G.F("Class51::class51_0");
                battleId = G.F("Class51::int_3");
                countdownId = G.F("Class51::int_4");
                stop = G.M("Class51::method_31");
                playing = (Func<int, bool>)typeof(DXGame).Assembly.GetType("DXVision.DXSoundSystem", true)
                    .GetMethod("IsSoundPlaying", G.All, null, new[] { typeof(int) }, null)
                    .CreateDelegate(typeof(Func<int, bool>));
                h.Patch(battle, prefix: Patch(nameof(AllowLocal)), transpiler: Patch(nameof(OwnDelay)));
                h.Patch(end, transpiler: Patch(nameof(OwnDelay)));
                h.Patch(countdown, prefix: Patch(nameof(AllowLocal)));
            }
            installed = true;
            Log.Info("NATIVE MUSIC ready source=" + publishing);
        }
        catch (Exception ex)
        {
            // Leave the original level-load behavior intact on an unknown build.
            Log.Warn("NATIVE MUSIC unavailable " + ex.GetType().Name);
        }
    }

    static MusicCue Resolve(string name, MusicCue first)
    {
        for (int i = (int)first; i < (int)first + 4; ++i)
            if (string.Equals(names[i], name, StringComparison.OrdinalIgnoreCase)) return (MusicCue)i;
        // The stock null/default cue is the first variant of its own phase.
        return first;
    }

    static void ObserveCountdown(string __0)
    {
        if (installed) NativeScore.Observe(Resolve(__0, MusicCue.Countdown1));
    }
    static void ObserveBattle(string __0)
    {
        if (installed) NativeScore.Observe(Resolve(__0, MusicCue.Battle1));
    }
    static void ObserveEnd(string __0)
    {
        // The only null caller is method_35, which stops the countdown
        // first and stops all remaining sounds immediately afterwards.
        if (installed) NativeScore.Observe(__0 == null ? MusicCue.Ambient : Resolve(__0, MusicCue.End1));
    }

    // The boot save may belong to an earlier wave than the reconnect frame.
    // Defer its local restoration until the first authoritative state arrives.
    static bool AllowLocal() => !installed || started;

    // Redirect only these two original calls, never the general game scheduler.
    // The game's actions still own fading, mixer IDs and the local volume.
    static IEnumerable<CodeInstruction> OwnDelay(IEnumerable<CodeInstruction> source)
    {
        var code = new List<CodeInstruction>(source);
        int found = 0;
        foreach (var op in code)
        {
            if (op.opcode != OpCodes.Call || !(op.operand is MethodInfo m) ||
                m.DeclaringType?.FullName != "DXVision.DXHelper_Task" || m.Name != "ExecuteWithDelay") continue;
            var args = m.GetParameters();
            if (!m.IsStatic || m.ReturnType != typeof(void) || args.Length != 2 ||
                args[0].ParameterType != typeof(int) || args[1].ParameterType != typeof(Action))
                throw new InvalidOperationException("Unknown music delay");
            originalDelay = (Action<int, Action>)m.CreateDelegate(typeof(Action<int, Action>));
            op.operand = AccessTools.Method(typeof(NativeMusic), nameof(QueueDelay));
            ++found;
        }
        if (found != 1) throw new InvalidOperationException("Unexpected music delay count");
        return code;
    }

    static void QueueDelay(int ms, Action play)
    {
        var owner = scheduling;
        if (owner == null) { originalDelay(ms, play); return; }
        owner.pending = play;
        owner.due = owner.now + ms;
    }

    readonly NativeAmbience ambience = new NativeAmbience();
    MusicCue phase;
    MusicCue failedCue;
    Action pending;
    double due, now, nextCheck, retry, tryAfter;
    bool cleanup, confirmed;
    int errors;

    static bool Quiet(MusicCue cue) => cue == MusicCue.Ambient || cue >= MusicCue.End1;

    void Switch(object player, MusicCue cue)
    {
        // Replacing the pending action prevents a late battle loop or victory
        // sting after a second transition, a reconnect or a fast drain.
        pending = null;
        var old = phase;
        phase = cue;
        confirmed = false;
        retry = 0;
        nextCheck = now + 4000;
        scheduling = this;
        try
        {
            if (Quiet(cue))
            {
                if (old >= MusicCue.Battle1 && old <= MusicCue.BattleFinal && cue >= MusicCue.End1)
                    end.Invoke(player, new object[] { names[(int)cue] });
                else if (!Quiet(old)) stop.Invoke(player, new object[] { 1000 });
            }
            else
            {
                if (!Quiet(old)) stop.Invoke(player, new object[] { 1000 });
                var start = cue >= MusicCue.Battle1 ? battle : countdown;
                start.Invoke(player, new object[] { names[(int)cue] });
            }
        }
        finally { scheduling = null; }
        Log.Info($"NATIVE MUSIC phase={phase} pending={pending != null}");
    }

    internal void Update(MusicCue cue, double nowMs, bool result = false)
    {
        if (!ReplayClock.NativeSeat || ReplayClock.TestSeat || Driver.InTick || SimContext.InSim) return;
        // On the result panel, cancel live loops but allow the genuine end
        // action to finish. A loss has no implied victory sound.
        if (result && !Quiet(cue)) cue = MusicCue.Ambient;
        if (!result) ambience.Update(Quiet(cue), nowMs);
        if (!installed) return;
        now = nowMs;
        if (cue == failedCue && now < tryAfter) return;
        tryAfter = 0;
        try
        {
            if (cleanup || !started || phase != cue)
            {
                var player = current.GetValue(null);
                if (player == null)
                {
                    failedCue = cue;
                    tryAfter = now + 1000;
                    return;
                }
                if (cleanup)
                {
                    // A failed end callback can leave the old loop alive.
                    // Retry only its fade, never replay the one-shot ending.
                    stop.Invoke(player, new object[] { 1000 });
                    cleanup = false;
                }
                if (!started || phase != cue)
                {
                    started = true;
                    Switch(player, cue);
                }
            }
            if (pending != null && now >= due)
            {
                var action = pending;
                pending = null;
                action();
                // A blocked display can resume after both the action and
                // the first health check fell due. Give the newly submitted
                // loop time to register, even then. Preserve longer backoffs.
                nextCheck = Math.Max(nextCheck, now + 3000);
                Log.Info("NATIVE MUSIC dispatched=" + phase);
            }
            if (Quiet(phase) || now < nextCheck || pending != null) return;
            // Poll only during a loop, not on the audio thread. Preserve
            // paused handles and back off if the local device is unavailable.
            var mixer = current.GetValue(null);
            if (mixer == null) return;
            var field = phase >= MusicCue.Battle1 ? battleId : countdownId;
            int id = (int)field.GetValue(mixer);
            if (id != 0 && playing(id))
            {
                if (!confirmed) Log.Info("NATIVE MUSIC playing=" + phase);
                confirmed = true;
                nextCheck = now + 4000;
                retry = 0;
                return;
            }
            double interval = Math.Min(60000, Math.Max(12000, retry * 2));
            Log.Info($"NATIVE MUSIC inactive={phase} retryMs={interval}");
            Switch(mixer, phase);
            retry = interval;
            nextCheck = now + interval;
        }
        catch (Exception ex)
        {
            pending = null;
            failedCue = cue;
            cleanup |= Quiet(phase);
            tryAfter = nextCheck = now + (cleanup ? 3000 : 30000);
            if (++errors <= 3)
                Log.Warn("NATIVE MUSIC skipped " + (ex.InnerException ?? ex).GetType().Name);
        }
    }
}
