using System;
using System.Collections;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection.Emit;
using HarmonyLib;
using System.Threading;
using TABMP.Game;
using TABMP.Net;
using TABMP.Sim;

namespace TABMP.MP;

// Only in the isolated cloud assembly. The stock window owns the objects,
// names, and rewards. No client can supply a different mayor from the table.
public static partial class Mayors
{
    internal static int RoomRound => _roundOpen && _latest != null ? _round : 0;

    // Keep the native command body, followed by the room's round number.
    internal static byte[] RoomChoice(int index)
    {
        if (RoomRound < 1) throw new InvalidDataException("No active mayor round");
        string a = Id(_male.GetValue(_latest)), b = Id(_female.GetValue(_latest));
        byte[] data = Encode(index, a, b, index == 0 ? a : b);
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(data);
        writer.Write(_round);
        return buffer.ToArray();
    }

    internal static MayorBallot OpenBallot() => new MayorBallot(RoomChoice(0), RoomChoice(1));

    // The game can draw different pairs in two processes. Keep its original
    // draw on the authority. Bind the desktop's buttons and reward previews
    // to that offer before the native UI reads either closure field.
    static System.Collections.Generic.IEnumerable<CodeInstruction> OfferPatch(CodeInstruction item)
    {
        if (item.opcode != OpCodes.Stfld ||
            (!Equals(item.operand, _male) && !Equals(item.operand, _female))) yield break;
        var index = new CodeInstruction(Equals(item.operand, _male) ? OpCodes.Ldc_I4_0 : OpCodes.Ldc_I4_1);
        index.labels.AddRange(item.labels);
        item.labels.Clear();
        yield return index;
        yield return new CodeInstruction(OpCodes.Call, AccessTools.Method(typeof(Mayors), nameof(OfferedMayor)));
        yield return new CodeInstruction(OpCodes.Castclass, _male.FieldType);
    }

    static object OfferedMayor(object local, int index)
    {
        if (!ReplayClock.Seat || ReplayClock.Display || !Session.LockstepRunning) return local;
        byte[] pair = Session.Instance.SeatOffer;
        if (!AuthorityWire.ValidMayor(pair, out int round) || round != _round)
            throw new InvalidDataException("Missing cloud mayor candidates");
        using var reader = new BinaryReader(new MemoryStream(pair));
        reader.ReadByte();
        string id = reader.ReadString();
        if (index == 1) id = reader.ReadString();
        if (Id(local) == id) return local;
        return ById(id) ?? throw new InvalidDataException("Cloud mayor missing from game data");
    }

    static void RoomClick(object window, object selected)
    {
        if (window != _latest || RoomRound < 1 || selected == null) return;
        int index = selected == _male.GetValue(window) ? 0 : selected == _female.GetValue(window) ? 1 : -1;
        if (index < 0) return;
        Session.Instance.SubmitMayorVote(_round, RoomChoice(index), MayorName(selected));
    }

    internal static int MayorCount()
    {
        object state = Hud.LevelState();
        if (state?.GetType().GetProperty("MayorStates")?.GetValue(state) is IList list) return list.Count;
        throw new InvalidDataException("Missing mayor history");
    }

    internal static string ValidateDecision(byte[] data)
    {
        if (!AuthorityWire.ValidMayor(data, out int round) || round != RoomRound ||
            !data.SequenceEqual(RoomChoice(data[0])))
            throw new InvalidDataException("Mayor result does not match the current candidates");
        return MayorName((data[0] == 0 ? _male : _female).GetValue(_latest));
    }
}

// Preload copies the transport list. Remove the decision from that copy
// before physics so it cannot also be executed as an ordinary HUD order.
public sealed partial class Lockstep
{
    internal NetCommand DetachMayor(long tick)
    {
        lock (_lock)
        {
            if (!_inputs[Me].TryGetValue(tick, out var list)) return null;
            for (int i = 0; i < list.Count; i++)
            {
                var order = list[i];
                if (order.Kind != (ushort)CmdKind.ChooseMayor) continue;
                if (list.Count != 1) throw new InvalidDataException("Expected a separate mayor decision");
                list.RemoveAt(i);
                return order;
            }
            return null;
        }
    }
}

public sealed partial class Session
{
    internal byte[] SeatOffer => Volatile.Read(ref seat.Candidates);
    internal void SubmitMayorVote(int round, byte[] data, string name)
    {
        if (!SeatRunning || !(ReplayClock.NativeSeat ? seat.CanVote : !seat.HostPaused)) return;
        if (seat.PendingMayorRound == round)
        {
            ShowNotice("本轮已投票，等待其他玩家。", 3000);
            return;
        }
        if (!seat.Submit(CmdKind.ChooseMayor, data))
        {
            ShowNotice("执政官投票未提交，请重新选择。", 4000);
            return;
        }
        Log.Info($"SEAT MAYOR vote round={round} slot={ticket.Slot}");
        ShowNotice($"你已投给 {name}，等待投票结束。", 5000);
    }

    // Wait between two verified ticks. No simulated time elapses while
    // choosing, and queued HUD orders retain their normal processing order.
    NetCommand WaitMayor(AuthorityWire.Peer[] peers, long tick)
    {
        if (string.IsNullOrEmpty(CloudDirectory)) return CollectMayor(peers, tick);
        string flag = Path.Combine(CloudDirectory, "voting");
        // Management UI failures must not interrupt an in-memory election.
        // Retry alongside the usual polls without blocking votes or returns.
        long nextMark = 0;
        void Publish(long now)
        {
            if (now >= nextMark) nextMark = TryControlMarker(flag, "1") ? long.MaxValue : now + 1000;
        }
        try { return CollectMayor(peers, tick, Publish); }
        finally
        {
            ClearVoteMarker(flag);
            ClearEmptyBallot();
        }
    }

    static void ClearVoteMarker(string path)
    {
        try { File.Delete(path); }
        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
        {
            Log.Warn($"AUTH MAYOR cannot remove {Path.GetFileName(path)}: {ex.GetType().Name}");
        }
    }

    static void ClearEmptyBallot()
    {
        ClearVoteMarker(Path.Combine(CloudDirectory, "voting.empty"));
        ClearVoteMarker(Path.Combine(CloudDirectory, "abandon.request"));
    }

    // A partially decided election is not a valid native save boundary.
    // Keep the original vote open, without simulating or choosing on
    // anyone's behalf. A discard is valid only for this offline interval.
    void EmptyBallot(ref string interval)
    {
        string request = Path.Combine(CloudDirectory, "abandon.request");
        if (interval == null)
        {
            ClearEmptyBallot();
            string fresh = Guid.NewGuid().ToString("N");
            Mark(Path.Combine(CloudDirectory, "voting.empty"), fresh);
            interval = fresh;
        }
        if (!File.Exists(request)) return;
        bool current = File.ReadAllText(request, MarkerEncoding) == interval;
        File.Delete(request);
        // Reserve the empty room exactly as for a final save. If publishing
        // the owner's confirmation fails, let players reclaim their seats.
        if (current && nativeReturns.TryBeginEmptySave())
        {
            bool published = false;
            try { published = TryControlMarker(Path.Combine(CloudDirectory, "abandoned"), "1"); }
            finally { nativeReturns.EndEmptySave(published); }
            if (published) throw new VoteAbandoned();
        }
    }

    NetCommand CollectMayor(AuthorityWire.Peer[] peers, long tick, Action<long> publish = null)
    {
        var ballot = Mayors.OpenBallot();
        var elapsed = Stopwatch.StartNew();
        int lastActive = 0, lastVotes = -1;
        long nextUpdate = 0, emptySince = -1, nextCheck = 0, nextVacancy = 0;
        string interval = null;
        Log.Info($"AUTH MAYOR open round={ballot.Round} before={tick}");
        while (true)
        {
            if (elapsed.ElapsedMilliseconds >= nextCheck)
            {
                publish?.Invoke(elapsed.ElapsedMilliseconds);
                RejectVoteSave();
                nextCheck = elapsed.ElapsedMilliseconds + 200;
            }
            if (nativeReturns?.Pending == true)
                ApplyReturns(false, Mayors.RoomChoice(0), ballot.Voted);
            nativeSocial?.Pump();
            ReadSeatPause(peers, discard: true);
            int active = 0;
            bool canDecide = nativeReturns == null;
            for (int i = 0; i < peers.Length; i++)
            {
                var peer = peers[i];
                if (peer.Failure != null) continue;
                var vote = peer.TakeVote();
                if (vote != null && !ballot.Cast(vote))
                {
                    peer.RejectMayorVote();
                    continue;
                }
                active |= 1 << i;
                // Keep the seat and its vote through recovery. A retained
                // vote alone must not resume an empty world before any
                // connected display has acknowledged its first frame.
                if (peer.VerifiedTick >= 0 && !peer.Reconnecting) canDecide = true;
            }
            if (active == 0)
            {
                if (emptySince < 0) emptySince = elapsed.ElapsedMilliseconds;
                if (nativeReturns != null && !string.IsNullOrEmpty(CloudDirectory))
                {
                    if (elapsed.ElapsedMilliseconds >= nextVacancy && peers.All(peer => peer.Failure != null))
                    {
                        try { EmptyBallot(ref interval); }
                        catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
                        {
                            // Never act on an old discard request after a failed read or cleanup.
                            interval = null;
                            nextVacancy = elapsed.ElapsedMilliseconds + 1000;
                            Log.Warn("AUTH MAYOR cannot publish empty ballot: " + ex.GetType().Name);
                        }
                    }
                }
                else if (nativeReturns == null || elapsed.ElapsedMilliseconds - emptySince >= EmptyGraceMs)
                    throw new IOException("All voters disconnected");
                Thread.Sleep(50);
                continue;
            }
            if (interval != null)
            {
                ClearEmptyBallot();
                interval = null;
            }
            emptySince = -1;
            nextVacancy = 0;
            var winner = canDecide ? ballot.Decide(active, () => new Random().Next(2)) : null;
            if (winner != null)
            {
                Log.Info($"AUTH MAYOR result round={ballot.Round} votes={ballot.FirstCount}/{ballot.SecondCount} " +
                    $"tie={ballot.FirstCount == ballot.SecondCount} index={winner.Data[0]} waitedMs={elapsed.ElapsedMilliseconds}");
                if (ReplayClock.Native)
                    NativeEvents.ElectionResult(ballot.FirstCount, ballot.SecondCount);
                return winner;
            }
            if (active != lastActive || ballot.Voted != lastVotes || elapsed.ElapsedMilliseconds >= nextUpdate)
            {
                for (int i = 0; i < peers.Length; i++)
                    if ((active & (1 << i)) != 0)
                        peers[i].VoteHeartbeat(ballot.Round, ballot.Voted & active, active);
                lastActive = active;
                lastVotes = ballot.Voted;
                nextUpdate = elapsed.ElapsedMilliseconds + 2000;
            }
            Thread.Sleep(10);
        }
    }

    internal void RoomBetweenTicks(long tick, Lockstep queue)
    {
        var order = queue.DetachMayor(tick);
        if (order == null) return;
        try
        {
            string name = Mayors.ValidateDecision(order.Data);
            int before = Mayors.MayorCount();
            // Same phase, shared-colony player, RNG sequence, and deferred
            // flush as Session.RecordBetweenTicks, independent of vote order.
            ExecuteBetween(new NetCommand { Kind = order.Kind, Player = 0, Seq = _betweenSeq++,
                Data = order.Data.Take(order.Data.Length - sizeof(int)).ToArray() });
            if (Mayors.RoomRound != 0 || Mayors.MayorCount() != before + 1)
                throw new InvalidDataException("Mayor reward was not applied exactly once");
            Log.Info($"PROBE HUD tick={tick} player={order.Player} kind={order.Kind} seq={order.Seq}");
            Log.Info($"ROOM MAYOR applied before={tick} count={before + 1}");
            if (ReplayClock.Seat) ShowNotice("新任执政官为 " + name, 6000);
        }
        catch (Exception error)
        {
            if (ReplayClock.Seat) FailSeat(error);
            throw;
        }
    }
}
