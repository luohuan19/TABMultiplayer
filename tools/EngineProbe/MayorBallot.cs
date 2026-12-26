using System;
using System.Linq;
using TABMP.Net;

namespace TABMP.MP;

// The room's game thread owns the ballot. The transport has already bound
// each request to a seat. Only a single final decision enters the journal.
internal sealed class MayorBallot
{
    readonly NetCommand[] votes = new NetCommand[AuthorityWire.MaxPlayers];
    readonly byte[][] offered;
    internal int Voted { get; private set; }
    internal int Round { get; }
    internal int FirstCount { get; private set; }
    internal int SecondCount { get; private set; }
    bool decided;

    internal MayorBallot(byte[] first, byte[] second)
    {
        if (!AuthorityWire.ValidMayor(first, out int round) || first[0] != 0 ||
            !AuthorityWire.ValidMayor(second, out int other) || second[0] != 1 || other != round)
            throw new ArgumentException("Invalid mayor candidates");
        Round = round;
        offered = new[] { first, second };
    }

    internal bool Cast(NetCommand vote)
    {
        if (decided || vote == null || vote.Kind != (ushort)CmdKind.ChooseMayor ||
            vote.Player < 1 || vote.Player > votes.Length ||
            !AuthorityWire.ValidMayor(vote.Data, out int round) || round != Round) return false;
        int seat = vote.Player - 1;
        var canonical = offered[vote.Data[0]];
        if (!vote.Data.SequenceEqual(canonical)) return false;
        if (votes[seat] != null) return true; // First valid vote is final.
        votes[seat] = new NetCommand { Player = vote.Player, Seq = vote.Seq,
            Kind = vote.Kind, Data = canonical };
        Voted |= 1 << seat;
        return true;
    }

    internal NetCommand Decide(int active, Func<int> coin)
    {
        if (decided || active == 0 || (Voted & active) != active) return null;
        for (int i = 0; i < votes.Length; i++)
        {
            if ((active & (1 << i)) == 0) continue;
            if (votes[i].Data[0] == 0) FirstCount++;
            else SecondCount++;
        }
        int winner = FirstCount == SecondCount ? coin() : FirstCount > SecondCount ? 0 : 1;
        decided = true;
        for (int i = 0; i < votes.Length; i++)
            if ((active & (1 << i)) != 0 && votes[i].Data[0] == winner) return votes[i];
        throw new InvalidOperationException("Invalid mayor tiebreak");
    }
}
