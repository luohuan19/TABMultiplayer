using System.Collections.Generic;
using TABMP.Net;

namespace TABMP.MP;

public sealed partial class Session
{
	// Called after this frame's receive pump and run decision. Measuring at the
	// start of the next frame would miss the first interval of a long stall.
	internal void ObservePartyFrame(LockstepN party, bool paused, bool stalled)
	{
		if (Lock != party) return;
		_partyStats?.Frame(Now, paused, stalled ? party.WaitingMask(party.NextTick) : 0);
	}

	private void BroadcastTick(byte[] frame, PartyPeer skip = null)
	{
		foreach (var recipient in _pp)
			if (recipient != skip && recipient.InGame && recipient.P.Connected)
				recipient.P.SendFrame(frame);
	}

	private void SendPartyInput(long tick, List<NetCommand> commands)
	{
		var frame = PartyFrame.Input(Me, tick, commands);
		if (HostMode) BroadcastTick(frame);
		else _peer?.SendFrame(frame);
	}

	private void RelayPartyInput(PartyPeer sender, byte[] payload)
	{
		if (!sender.InGame) return;
		var commands = PartyFrame.ReadInput(payload, out _, out long tick);
		if (!AdmitRecoveryInput(sender, tick)) return;
		// Use the slot assigned by the host, including on the empty-input path.
		(Lock as LockstepN)?.ReceiveFrom(sender.Slot, tick, commands);
		BroadcastTick(PartyFrame.Input(sender.Slot, tick, commands), sender);
	}

	private void ReceivePartyInput(byte[] payload)
	{
		var commands = PartyFrame.ReadInput(payload, out int player, out long tick);
		var live = LiveParty;
		if (live != null && live.IsIn(player) && tick > live.Committed(player) + 1)
		{
			_journal?.Invalidate();
			if (CatchingUp) { FailClientRecovery("input gap"); return; }
		}
		live?.ReceiveFrom(player, tick, commands);
	}
}
