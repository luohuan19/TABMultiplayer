using System.Reflection.Emit;
using System.Collections.Generic;
using System;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// The end of a game (won or lost). Once the game has ended the session stops doing session work (repairs, resyncs,
/// pause handling), since each PC shows its own end screen; and an end test (Ctrl+Shift+F11 win, Ctrl+Shift+F12
/// loss, when enabled in the config) ends the game on every PC through a lockstep command.
/// </summary>
public static class EndGame
{
	/// <summary>True once the game has ended in a running session; reset with <see cref="Reset"/> at a new session.</summary>
	public static bool Active;

	/// <summary>Class54::method_75(bool won): the HUD's end-of-game method.</summary>
	private static MethodInfo _end;

	/// <summary>The keys' state in the previous frame, to react to key presses rather than held keys.</summary>
	private static bool _f11;

	private static bool _f12;

	/// <summary>True after an end test ran, so the save deletion that follows is skipped.</summary>
	private static bool _test;

	/// <summary>Hooks the end-of-game method.</summary>
	public static void Patch(Harmony h)
	{
		_end = G.M("Class54::method_75");
		h.Patch(_end, new HarmonyMethod(typeof(EndGame), "EndPrefix"));
		// 0.11.5: the game's end-of-game save deletion (Class39::method_26) and its caller (Class54::method_77) both have
		// "catch when" filters, which Harmony can't patch, so the deletion runs as in the game. It only ever deletes the
		// joining player's copy of the host's start save (TABMP_Rec), which the next resync or game replaces.
		Log.Info("End game: the game's own save deletion is left as it is (it can't be patched)");
	}

	/// <summary>Clears the end state (at the start of a session).</summary>
	public static void Reset()
	{
		Active = false;
		_f11 = (_f12 = (_test = false));
	}

	/// <summary>The game is ending (<paramref name="__0"/> = won): marks the session as ended and tells the co-op partner.</summary>
	private static bool EndPrefix(bool __0)
	{
		// mc37: a command center overrun while another colony stands puts only its player out
		if (Session.LockstepRunning && Fallen.SuppressLoss(__0))
		{
			return false;
		}
		if (Session.LockstepRunning && !Active)
		{
			Active = true;
			Session instance = Session.Instance;
			string arg = (__0 ? "WON" : "LOST");
			Log.Info($"End of the game: {arg}, before tick {instance.Lock?.NextTick} (delays run on real time from now on; the end pause stays on this machine)");
			if (instance.Coop)
			{
				instance.CoopNote($"game {arg} before tick {instance.Lock?.NextTick}");
			}
		}
		return true;
	}

	/// <summary>
	/// Keeps the saves that the game would delete at the end of a game, on a co-op client or after an end test.
	/// Not hooked at present (see <see cref="Patch"/>): the game's methods can't be patched.
	/// </summary>
	private static bool DeleteSavePrefix(string __0)
	{
		Session instance = Session.Instance;
		if (instance == null || (!instance.IsClient && (!_test || !Session.LockstepRunning)))
		{
			return true;
		}
		Log.Info("End of the game: " + (instance.IsClient ? "the co-op client" : "an end test") + " keeps the saves (the game would delete '" + __0 + "' from this PC's save folder)");
		return false;
	}

	/// <summary>Checks the end-test keys once per frame (host or client); a new press queues the test command.</summary>
	public static void Frame()
	{
		Session instance = Session.Instance;
		if (instance == null || !instance.Cfg.EndTest || Active || instance.Replaying || !Session.LockstepRunning)
		{
			return;
		}
		int num;
		int num2;
		if (Replay.IsRealKeyDown(DXKeys.ControlKey))
		{
			num = (Replay.IsRealKeyDown(DXKeys.ShiftKey) ? 1 : 0);
			if (num != 0)
			{
				num2 = (Replay.IsRealKeyDown(DXKeys.F11) ? 1 : 0);
				goto IL_004d;
			}
		}
		else
		{
			num = 0;
		}
		num2 = 0;
		goto IL_004d;
		IL_004d:
		bool flag = (byte)num2 != 0;
		bool num3 = num != 0 && Replay.IsRealKeyDown(DXKeys.F12);
		if (flag && !_f11)
		{
			Issue(instance, won: true);
		}
		if (num3 && !_f12)
		{
			Issue(instance, won: false);
		}
		_f11 = flag;
		_f12 = num3;
	}

	/// <summary>Queues an end test as a <see cref="CmdKind.TestEnd"/> command and tells the player.</summary>
	private static void Issue(Session s, bool won)
	{
		Log.Info("End test: Ctrl+Shift+" + (won ? "F11 - win" : "F12 - loss") + " queued as a command");
		s.ShowNotice("End test: the game will be " + (won ? "WON" : "LOST") + " a few ticks from now (on every player's PC)", 5000,
			zh: "测试将在几帧后让所有玩家" + (won ? "获胜" : "失败"));
		s.QueueCommand(CmdKind.TestEnd, new byte[1] { won ? ((byte)1) : ((byte)0) });
	}

	/// <summary>Runs an end test on every PC: calls the game's end method at the start of the next frame (outside the tick).</summary>
	public static void Execute(byte[] data)
	{
		bool won = data != null && data.Length != 0 && data[0] == 1;
		object hud = Hud.Current();
		if (hud == null)
		{
			Log.Warn("End test: no HUD");
			return;
		}
		Log.Info(string.Format("End test: game {0} at tick {1}", won ? "won" : "lost", SimContext.Tick));
		_test = true;
		DXGame.Current.InvokeOnStartFrame(delegate
		{
			try
			{
				_end.Invoke(hud, new object[1] { won });
			}
			catch (Exception ex)
			{
				Log.Error("End test failed", ex.InnerException ?? ex);
			}
		});
	}
}
