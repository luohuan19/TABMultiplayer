using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;
using System.Linq;
using DXVision;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// Private, same-build diagnostic files only. No network reader or live session hooks.
public sealed partial class Session
{
    const int ProbeClockVersion = 2;

    void CheckHistory(long first, long end)
    {
        _w.Flush();
        if (_compared != end - first)
            throw new InvalidDataException("Incomplete history");
        using var file = new FileStream(Path.Combine(_runDir, "hashes.bin"), FileMode.Open,
            FileAccess.Read, FileShare.ReadWrite);
        using var reader = new BinaryReader(file);
        for (long i = first; i < end; i++)
        {
            if (reader.ReadInt64() != i || !_refHashes.TryGetValue(i, out var row))
                throw new InvalidDataException($"Missing history at {i}");
            bool matches = reader.ReadUInt64() == row.Hash;
            foreach (ulong bucket in row.Buckets) matches &= reader.ReadUInt64() == bucket;
            if (!matches)
            {
                Log.Warn($"PROBE REJECT mismatch={i} next={end}");
                throw new InvalidDataException($"Checkpoint replay mismatch at tick {i}");
            }
        }
        if (_firstDiff >= 0 || file.Position != file.Length)
            throw new InvalidDataException("Unexpected replay history");
    }

    internal void CaptureContinuation(long tick)
    {
        if (!Replaying || Coop || Lock.NextTick != tick || _lastTick != tick - 1 ||
            _refCmds.Keys.Any(i => i >= tick) || !DXGame.Current.Paused || EndGame.Active)
            throw new InvalidOperationException("Expected an isolated prefix");
        CheckHistory(0, tick);
        if (!Driver.CheckpointSafe(tick) || Deferred.Count != 0 || Paths.Pending != 0 ||
            !Mayors.CanCheckpoint || Ownership.On || Colonies.On)
            throw new InvalidOperationException($"Busy boundary {tick}, deferred={Deferred.Count} paths={Paths.Pending}");
        ProbeRecording.SavePair(DXGame.Current, _recDir, tick, dir =>
        {
            // Same layout as Session.BeginRecording, consumed by BeginReplay.
            var walls = PhysicsRebuild.StaticWalls();
            using (var w = new BinaryWriter(File.Create(Path.Combine(dir, "start.bin"))))
            {
                w.Write(walls.Count);
                foreach (var wall in walls)
                {
                    w.Write(wall.X); w.Write(wall.Y); w.Write(wall.W); w.Write(wall.H);
                    w.Write(wall.Mass); w.Write(wall.Cat); w.Write(wall.Col);
                }
                byte[] state = StateSync.Capture();
                w.Write(state.Length);
                w.Write(state);
                Ownership.Write(w);
                Colonies.Write(w);
                // continuation.py retains the original header. Keep legacy
                // starts unmarked and refresh the image at this exact cut.
                if (Get(NativePower.Key) == NativePower.Version)
                    NativePower.Write(w, SimContext.SessionSeed);
            }
            File.WriteAllBytes(Path.Combine(dir, "grid.bin"), GridSync.Capture());
            File.WriteAllBytes(Path.Combine(dir, "level.bin"), LevelBytes());
            var point = new RollingCheckpoint();
            Driver.SaveClock(point);
            using (var w = new BinaryWriter(File.Create(Path.Combine(dir, "clock.bin"))))
            {
                w.Write(ProbeClockVersion);
                w.Write(tick);
                w.Write(SimContext.SessionSeed);
                w.Write(SimContext.NextId);
                w.Write(Mayors.RoundForCheckpoint);
                w.Write(point.BaseTime); w.Write(point.GameTime);
                w.Write(point.LastAI); w.Write(point.LastPhysics);
                w.Write(point.Iteration); w.Write(point.IterationInt);
                // PhysicsStep.Post also advances the interpolation interval
                // and engine counters, independently of the next step's due time.
                w.Write(DXPhysicWorld.TimeLastBodyPosition);
                w.Write(DXPhysicWorld.TimeBodyPosition);
                w.Write(DXPhysicWorld.FactorTimeForInterpolation);
                w.Write(DXPhysicWorld.Iteration);
                w.Write(DXPhysicWorld.NUpdates);
                WriteRoutes(w);
            }
        });
        if (!Checksum.Serialize(Checksum.Take(-1)).SequenceEqual(File.ReadAllBytes(Path.Combine(_runDir, "probe-replayed.bin"))))
            throw new InvalidDataException("Save changed the checkpoint boundary");
    }

    internal long ArmContinuation(bool resume)
    {
        long cut = long.Parse(File.ReadAllText(Path.Combine(_recDir, "cut.txt")));
        if (!Replaying || Coop || !(Lock is Lockstep ls) || !ls.ReplayMode ||
            cut <= 0 || cut > _lastTick - CatchUpAttempt.RequiredMatches || _lastTick != Cfg.MaxTicks - 1 ||
            _refCmds.Keys.Any(i => i < 0 || i >= cut) || (resume && _refCmds.Count != 0))
            throw new InvalidOperationException("Expected a split offline recording");
        if (resume)
        {
            using (var r = new BinaryReader(File.OpenRead(Path.Combine(_recDir, "clock.bin"))))
            {
                if (r.ReadInt32() != ProbeClockVersion || r.ReadInt64() != cut || r.ReadUInt64() != SimContext.SessionSeed)
                    throw new InvalidDataException("Wrong checkpoint version, tick or seed");
                var point = new RollingCheckpoint {
                    NextTick = cut, NextId = r.ReadInt64(), MayorRound = r.ReadInt32(),
                    BaseTime = r.ReadDouble(), GameTime = r.ReadDouble(),
                    LastAI = r.ReadDouble(), LastPhysics = r.ReadDouble(),
                    Iteration = r.ReadInt64(), IterationInt = r.ReadInt32()
                };
                ApplyLevel(File.ReadAllBytes(Path.Combine(_recDir, "level.bin")));
                if (SimContext.NextId != point.NextId)
                    throw new InvalidDataException("Wrong checkpoint counter");
                Driver.RestoreClock(point);
                Mayors.RestoreRound(point.MayorRound);
                DXPhysicWorld.TimeLastBodyPosition = r.ReadDouble();
                DXPhysicWorld.TimeBodyPosition = r.ReadDouble();
                DXPhysicWorld.FactorTimeForInterpolation = r.ReadDouble();
                DXPhysicWorld.Iteration = r.ReadUInt32();
                DXPhysicWorld.NUpdates = r.ReadUInt32();
                ReadRoutes(r);
                if (r.BaseStream.Position != r.BaseStream.Length)
                    throw new InvalidDataException("Unexpected checkpoint data");
            }
            Lock = new Lockstep(ls.Me, ls.Delay, cut, solo: true, replay: true);
        }
        // Keep any prefix commands, but stop before physics and input for tick N.
        Lock.Preload(new Dictionary<long, List<NetCommand>>(), cut - 1);
        return cut;
    }

    void StopBefore(long tick)
    {
        SetLocalPaused(true);
        Driver.SettlePhysics();
        if (Lock.NextTick != tick || Lock.CanRun(tick) || !DXGame.Current.Paused || EndGame.Active)
            throw new InvalidOperationException("Replay did not stop at the handoff");
    }

    internal long BeginVerification(long tick, bool resume)
    {
        StopBefore(tick);
        if (!resume) CheckHistory(0, tick);
        byte[] actual = Checksum.Serialize(Checksum.Take(-1));
        File.WriteAllBytes(Path.Combine(_runDir, "probe-joined.bin"), actual);
        if (!actual.SequenceEqual(File.ReadAllBytes(Path.Combine(_recDir, "expected.bin"))))
            throw new InvalidDataException($"Boundary mismatch before tick {tick}");

        // A matching snapshot alone can hide drift on the very next frame.
        // Admit only the historical commands needed to verify this checkpoint.
        long end = tick + CatchUpAttempt.RequiredMatches;
        var history = ReadOrders("proof", tick, end);
        Lock.Preload(history, end - 1);
        Log.Info($"PROBE BOUNDARY next={tick} verifyThrough={end - 1}");
        SetLocalPaused(false);
        return end;
    }

    internal void ReleaseContinuation(long end, bool resume)
    {
        StopBefore(end);
        long cut = end - CatchUpAttempt.RequiredMatches;
        CheckHistory(resume ? cut : 0, end);
        var tail = ReadOrders("tail", end, _lastTick + 1);
        if (tail.Count == 0) throw new InvalidDataException("Missing continuation orders");
        Lock.Preload(tail, _lastTick);
        Log.Info($"PROBE JOIN verified next={end} prefix={_compared} orders={tail.Values.Sum(v => v.Count)}");
        SetLocalPaused(false);
    }

    Dictionary<long, List<NetCommand>> ReadOrders(string part, long first, long end)
    {
        // The standard reader tolerates a partial final batch in a live recording.
        // Here all batches must be complete before advancing the commit horizon.
        using var file = File.OpenRead(Path.Combine(_recDir, part, "commands.bin"));
        using var r = new BinaryReader(file);
        var orders = new Dictionary<long, List<NetCommand>>();
        while (file.Position < file.Length)
        {
            long tick = r.ReadInt64();
            if (tick < first || tick >= end || r.ReadByte() != 0)
                throw new InvalidDataException("Unexpected command tick or phase");
            ushort count = r.ReadUInt16();
            if (count == 0) throw new InvalidDataException("Empty order batch");
            if (!orders.TryGetValue(tick, out var list)) orders.Add(tick, list = new List<NetCommand>());
            for (int i = 0; i < count; i++)
            {
                var order = new NetCommand {
                    Player = r.ReadByte(), Kind = r.ReadUInt16(), IssueTime = r.ReadInt64(), Seq = r.ReadUInt32()
                };
                int length = r.ReadInt32();
                bool mayor = order.Kind == (ushort)CmdKind.ChooseMayor;
                if ((!mayor && order.Kind != (ushort)CmdKind.HudExecute && order.Kind != (ushort)CmdKind.HudRightClick) ||
                    length <= 0 || length > file.Length - file.Position || length > CheckpointSave.Limit)
                    throw new InvalidDataException("Invalid HUD order");
                order.Data = r.ReadBytes(length);
                if (mayor && !AuthorityWire.ValidMayor(order.Data, out _))
                    throw new InvalidDataException("Invalid mayor decision");
                list.Add(order);
            }
            first = tick;
        }
        return orders;
    }

    static void WriteRoutes(BinaryWriter w)
    {
        var routes = Paths.CaptureRoutes(out long bytes);
        if (bytes > CheckpointSave.Limit) throw new InvalidDataException("Route cache too large");
        w.Write(routes.Length);
        foreach (var route in routes)
        {
            w.Write(route.CellSize);
            w.Write(route.Origin.X); w.Write(route.Origin.Y);
            w.Write(route.Destiny.X); w.Write(route.Destiny.Y);
            w.Write(route.Mask);
            w.Write(route.Path.Count);
            foreach (var p in route.Path) { w.Write(p.X); w.Write(p.Y); }
        }
        Log.Info($"PROBE checkpoint routes={routes.Length}");
    }

    static void ReadRoutes(BinaryReader r)
    {
        int count = r.ReadInt32();
        if (count < 0 || count > 2000 || r.BaseStream.Length > CheckpointSave.Limit)
            throw new InvalidDataException("Invalid route cache");
        Point ReadPoint() => new Point(r.ReadInt32(), r.ReadInt32());
        var routes = new DXWorldGrid.PathFindingRequest[count];
        for (int i = 0; i < count; i++)
        {
            var route = new DXWorldGrid.PathFindingRequest(r.ReadInt32(), ReadPoint(), ReadPoint(),
                r.ReadUInt32(), false, null, null, null, false);
            int length = r.ReadInt32();
            if (length < 0 || length > (r.BaseStream.Length - r.BaseStream.Position) / 8)
                throw new InvalidDataException("Invalid route length");
            route.Path = new List<Point>(length);
            for (int j = 0; j < length; j++) route.Path.Add(ReadPoint());
            routes[i] = route;
        }
        Paths.RestoreRoutes(routes);
    }
}
