using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using TABMP.MP;
using TABMP.Net;
using static TABMP.MP.AuthorityWire;

static partial class Program
{
    // Match Queue.Queue_ and Queue.Execute, including an unknown identity
    // and the -1 sentinel for the order currently in progress.
    static byte[] CancelPayload(int index, string identity)
    {
        using var buffer = new MemoryStream();
        using var writer = new BinaryWriter(buffer);
        writer.Write(0x123456789ABCDEF0UL);
        writer.Write(index);
        writer.Write(identity);
        return buffer.ToArray();
    }

    static (CmdKind Kind, byte[] Data)[] SharedRoomOrders()
    {
        var current = CancelPayload(-1, "");
        const string identity = "Train:游侠";
        var queued = CancelPayload(2, identity);
        var longest = CancelPayload(0, new string('甲', 170) + "AB");
        Require(current.Length == 13 && queued.Length == 13 + Encoding.UTF8.GetByteCount(identity));
        Require(longest.Length == 14 + 512);
        var valid = new[] {
            (CmdKind.RepairAll, Array.Empty<byte>()),
            (CmdKind.CancelOrder, current),
            (CmdKind.CancelOrder, queued),
            (CmdKind.CancelOrder, longest)
        };
        byte[] Frame(CmdKind kind, byte[] data) => Complete(0, 42, new List<NetCommand> {
            new NetCommand { Player = 1, Kind = (ushort)kind, Data = data, Seq = 1, IssueTime = 1 }
        });
        foreach (var (kind, data) in valid)
        {
            Require(ValidRoomOrder(kind, data) && !ValidHud(kind, data));
            Reject(() => Decode(Frame(kind, data)));
            BadClient(w => Submit(w, 1, kind, data));
            BadClient(w => Submit(w, 1, kind, data), verified: false, room: true);
        }
        Require(ValidRoomOrder(CmdKind.HudExecute, new byte[69]));
        Require(ValidRoomOrder(CmdKind.HudRightClick, new byte[69]));
        Require(!ValidRoomOrder(CmdKind.ChooseMayor, MayorPayload())); // Separate ballot path.
        Require(!ValidRoomOrder(CmdKind.RepairAll, null) && !ValidRoomOrder(CmdKind.CancelOrder, null));

        void Invalid(CmdKind kind, byte[] data)
        {
            Require(!ValidRoomOrder(kind, data));
            using var reader = new BinaryReader(new MemoryStream(Frame(kind, data)));
            uint sequence = 0;
            Reject(() => Receive(reader, 0, 1, ref sequence, out _, room: true));
            BadClient(w => Submit(w, 1, kind, data), room: true);
        }
        var malformed = CancelPayload(0, "a");
        malformed[^1] = 0xff;
        var trailing = CancelPayload(0, "a");
        trailing[12] = 0;
        var overlong = CancelPayload(0, "a");
        overlong[12] = 0x80;
        overlong[13] = 0;
        var missingId = CancelPayload(0, "Train");
        Array.Clear(missingId, 0, 8);
        Invalid(CmdKind.CancelOrder, missingId);
        Invalid(CmdKind.CancelOrder, overlong);
        Invalid(CmdKind.CancelOrder, malformed);
        Invalid(CmdKind.CancelOrder, trailing);
        Invalid(CmdKind.CancelOrder, queued[..^1]);
        Invalid(CmdKind.CancelOrder, current[..^1]);
        Invalid(CmdKind.CancelOrder, CancelPayload(-2, ""));
        Invalid(CmdKind.CancelOrder, CancelPayload(0, new string('甲', 171)));
        Invalid(CmdKind.CancelOrder, CancelPayload(0, "Train\u0085"));
        Invalid(CmdKind.CancelOrder, new byte[4096]);
        Invalid(CmdKind.RepairAll, new byte[1]);
        Invalid(CmdKind.TestEnd, new byte[] { 1 });
        Invalid(CmdKind.TestFallCC, BitConverter.GetBytes(123UL));
        foreach (var kind in new[] { CmdKind.Correct, CmdKind.SyncState, CmdKind.DebugDump, CmdKind.Custom,
                                     (CmdKind)ushort.MaxValue })
            Invalid(kind, Array.Empty<byte>());
        return valid;
    }
}
