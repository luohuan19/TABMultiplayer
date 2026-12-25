using System;
using System.IO;
using TABMP.Net;

namespace TABMP.MP;

public sealed partial class Session
{
	/// <summary>
	/// Host: sends its current game to the other player(s) again: tells them, ends the running lockstep and makes a new
	/// start state from the current game (<see cref="StartRecordingSave"/>).
	/// </summary>
	private void HostResync(string why, PartyReload cause = PartyReload.Manual)
	{
		if (!HostMode || !InLevel() || EndGame.Active)
		{
			return;
		}
		if (State == SessionState.Saving || State == SessionState.Loading)
		{
			Log.Info("Co-op: resync (" + why + ") ignored: a start state is already being prepared");
			return;
		}
		Resyncs++;
		_partyStats?.Reload(Now, cause, why);
		if (!_resyncClock.IsRunning) _resyncClock.Restart();
		Log.Info($"Co-op: RESYNC #{Resyncs} ({why})" + ResyncT);
		CoopNote("resync (" + why + "): the host's game is sent to the other player again");
		ShowNotice("CO-OP RESYNC: " + why + " - sending the current game to the other player...", 15000,
			zh: $"全员重新同步（{UiText.ResyncReason(why)}），正在发送房主当前进度…");
		SetLocalPaused(paused: true);
		if (_peer != null && _peer.Connected)
		{
			_peer.Send(MsgType.Resync, delegate(BinaryWriter w)
			{
				w.Write(why);
			});
		}
		if (Party)
		{
			PartyBroadcast(MsgType.Resync, delegate(BinaryWriter w)
			{
				w.Write(why);
			}, null, welcomedToo: true);
		}
		if (State == SessionState.Running)
		{
			End("resync: " + why);
		}
		_resync = true;
		StartRecordingSave();
	}

	/// <summary>
	/// Sends a message to every player in the game (except <paramref name="skip"/>, usually its sender);
	/// <paramref name="welcomedToo"/> includes the players connected but not in the current game.
	/// </summary>
	private void PartyBroadcast(MsgType t, Action<BinaryWriter> w, PartyPeer skip = null, bool welcomedToo = false)
	{
		byte[] payload;
		using (MemoryStream memoryStream = new MemoryStream())
		{
			using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
			w(binaryWriter);
			binaryWriter.Flush();
			payload = memoryStream.ToArray();
		}
		foreach (PartyPeer item in _pp)
		{
			if (item != skip && item.P.Connected && (item.InGame || (welcomedToo && item.Welcomed)))
			{
				item.P.Send(t, payload);
			}
		}
	}
}
