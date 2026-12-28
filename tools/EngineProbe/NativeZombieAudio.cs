using System;
using System.Collections.Generic;
using System.Drawing;
using System.Linq.Expressions;
using System.Reflection;
using DXVision;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

internal sealed partial class NativeWorld
{
    // GOG's Zombie.OnUpdate gates both calls on the local camera. A server
    // camera cannot serve five different listeners. Only mirror those two
    // presentation decisions, never the AI or the writes to the zombie.
    sealed class ZombieVoice
    {
        internal DXEntity Entity;
        internal int LastTime;
    }

    static class ZombieMixer
    {
        internal static readonly Func<DXEntity, bool> IsZombie =
            EntityChecks.TypeTest<DXEntity>(G.T("ZX.Entities.Zombie"));
        internal static readonly FieldInfo Sight = G.F("Class52::class52_0"),
            Player = G.F("Class51::class51_0");
        internal static readonly MethodInfo Watched = G.M("Class52::method_16"),
            Play = G.M("Class51::method_16"), Data = G.M("ZX.Entities.ZXEntity::method_22"),
            Choices = G.M("ZX.ZXEntityDefaultParams::get_SoundsOnSelected");
        internal static readonly object Effects = Enum.Parse(G.T("ZX.ZXSoundCategory"), "Effects");
        internal static readonly Func<DXEntity, int> Action = Bind();

        static Func<DXEntity, int> Bind()
        {
            var enabled = G.M("ZX.Entities.ZXEntity::get_Enabled");
            var sprite = G.M("ZX.Entities.ZXEntity::method_4");
            var action = G.M("ZX.Components.CSprite::get_CurrentAnimationType");
            var e = Expression.Parameter(typeof(DXEntity));
            var actor = Expression.Convert(e, enabled.DeclaringType);
            var current = Expression.Variable(sprite.ReturnType);
            var read = Expression.Block(new[] { current },
                Expression.Assign(current, Expression.Call(actor, sprite)),
                Expression.Condition(Expression.ReferenceEqual(current, Expression.Constant(null, current.Type)),
                    Expression.Constant(0), Expression.Convert(Expression.Call(current, action), typeof(int))));
            return Expression.Lambda<Func<DXEntity, int>>(Expression.Condition(Expression.Call(actor, enabled),
                read, Expression.Constant(0)), e).Compile();
        }
    }

    // DXEntity.IsIAFrameModule(n) tests (IAIterationInt + HashCode) % (n >> 1).
    // Partition once per lifetime instead of scanning every zombie per frame.
    const int VoicePeriod = 60 >> 1, RarePeriod = 300 >> 1;
    readonly Dictionary<ulong, ZombieVoice>[] zombieVoices = new Dictionary<ulong, ZombieVoice>[VoicePeriod];
    readonly Dictionary<List<string>, List<string>> zombieGroups = new();
    int zombieErrors, zombieRequests, zombieAccepted;
    bool voicesUnavailable;

    void ZombieError(Exception ex)
    {
        if (++zombieErrors <= 3)
            Log.Warn("NATIVE AUDIO zombie skipped: " + (ex.InnerException ?? ex).GetType().Name);
    }

    partial void TrackZombie(DXEntity entity, bool retired)
    {
        if (voicesUnavailable || !ReplayClock.NativeSeat || ReplayClock.TestSeat) return;
        try
        {
            if (!ZombieMixer.IsZombie(entity)) return;
            int slot = (VoicePeriod - entity.HashCode % VoicePeriod) % VoicePeriod;
            var bucket = zombieVoices[slot];
            if (retired)
            {
                if (bucket != null && bucket.TryGetValue(entity.ID, out var old) && old.Entity == entity)
                    bucket.Remove(entity.ID);
                return;
            }
            if (bucket == null) zombieVoices[slot] = bucket = new();
            bucket[entity.ID] = new ZombieVoice { Entity = entity };
        }
        catch (Exception ex) { voicesUnavailable = true; ZombieError(ex); }
    }

    partial void PlayZombies(int iteration, int time, bool returning)
    {
        if (returning || iteration < 1 || !ReplayClock.NativeSeat ||
            ReplayClock.TestSeat || SimContext.InSim || Driver.InTick) return;
        // The driver advances IAIterationInt after updating the entities.
        if (!voicesUnavailable) PlayZombieBucket(iteration - 1, time);
        // Every report lands on the same bucket. An empty bucket or a
        // missing device must not hide the results of the other 299 frames.
        if (iteration % 300 == 0)
            Log.Info($"NATIVE AUDIO zombies={zombieRequests} accepted={zombieAccepted} errors={zombieErrors}");
    }

    void PlayZombieBucket(int phase, int time)
    {
        var bucket = zombieVoices[phase % VoicePeriod];
        var camera = DXWorldGrid.VisibleCells;
        if (bucket == null || bucket.Count == 0 || camera == null) return;
        SimContext.EnterVisual();
        try
        {
            object sight = ZombieMixer.Sight.GetValue(null), player = ZombieMixer.Player.GetValue(null);
            if (sight == null || player == null) return;
            foreach (var pair in bucket)
            {
                var voice = pair.Value;
                var e = voice.Entity;
                if (e.Disposed || !e.InScene || e.ID != pair.Key || (long)time - voice.LastTime < 3000) continue;
                var cell = e.Cell;
                if (!DXWorldGrid.ExistCell(cell) ||
                    (uint)cell.X >= camera.GetLength(0) || (uint)cell.Y >= camera.GetLength(1) ||
                    !camera[cell.X, cell.Y]) continue;
                try
                {
                    int action = ZombieMixer.Action(e);
                    if (action != 2 && (action != 16 || unchecked(phase + e.HashCode) % RarePeriod != 0)) continue;
                    if (!(bool)ZombieMixer.Watched.Invoke(sight, new object[] { cell })) continue;
                    object data = ZombieMixer.Data.Invoke(e, null);
                    if (data == null) continue;
                    if (ZombieMixer.Choices.Invoke(data, null) is List<string> files && files.Count > 0)
                    {
                        // Class51 shuffles the supplied list and keys the group
                        // cooldown by reference. Keep one local copy per group.
                        if (!zombieGroups.TryGetValue(files, out var local))
                            zombieGroups.Add(files, local = new List<string>(files));
                        zombieRequests++;
                        if (ZombieMixer.Play.Invoke(player, new object[] { ZombieMixer.Effects, e, local, true })
                            is int id && id != 0) zombieAccepted++;
                    }
                    // OnUpdate advances its cooldown after the call, even
                    // for an empty list or a declined cue, but not on error.
                    voice.LastTime = time;
                }
                catch (Exception ex) { ZombieError(ex); }
            }
        }
        catch (Exception ex) { voicesUnavailable = true; ZombieError(ex); }
        finally { SimContext.ExitVisual(); }
    }
}
