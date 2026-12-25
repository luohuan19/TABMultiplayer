using System;
using System.Linq;
using System.Reflection;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// mc37 (step 6): a fallen command center puts only that player out.
///
/// The game ends a colony game when its command center is overrun: a zombie's hit that gets past the building's
/// defences adds CInfected to it (ZXCommand.method_24), and CInfected.method_1 sees the CC's EndGameIfInfected and
/// calls the HUD's end (Class54.method_75(false)) at the next frame. With several colonies:
/// - while another command center still stands, method_1 runs with EndGameIfInfected off for that call, so the
///   fallen CC becomes an ordinary infected building (its energy area goes, it stops blocking, zombies come out of it)
///   and the game goes on;
/// - when the last one falls the game ends as usual (lost for everyone);
/// - a loss from a CC's infection that runs while another CC stands (a CC infected in a loaded game is set up again as
///   the level loads, maybe before the other CC is listed) is dropped in <see cref="SuppressLoss"/>.
/// Colonies marks a player whose command center is infected or gone as out (<see cref="Colonies.IsOut"/>): their orders
/// are dropped on every PC, no more mayors, and the zombies' "nearest command center" skips them. They keep watching.
///
/// Test key (multi-colony, quick start or --end-test): Ctrl+Shift+K infects the selected command center as a zombie's
/// hit would (a lockstep command, so on every PC at the same tick).
/// </summary>
public static class Fallen
{
	private static PropertyInfo _endIfInfected;

	private static PropertyInfo _infected;

	private static Type _cc;

	private static Type _cinfected;

	private static MethodInfo _params;

	private static bool _lossPending;

	private static bool _key;

	public static void Patch(Harmony h)
	{
		try
		{
			_cc = G.T("ZX.Entities.CommandCenter");
			_cinfected = G.T("ZX.Components.CInfected");
			_params = G.M("ZX.Entities.ZXEntity::method_22");
			_infected = G.T("ZX.Entities.Building").GetProperty("Infected", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			h.Patch(G.M("ZX.Components.CInfected::method_1"), new HarmonyMethod(typeof(Fallen), "Infect_Prefix"), null, null, new HarmonyMethod(typeof(Fallen), "Infect_Finalizer"));
			Log.Info("Fallen colonies: a command center overrun while another stands puts only its player out");
		}
		catch (Exception e)
		{
			Log.Error("Fallen colonies: patching failed - a fallen command center ends the game for everyone", e);
		}
	}

	public static bool IsInfected(DXEntity e)
	{
		try
		{
			return e != null && _infected != null && _infected.DeclaringType.IsInstanceOfType(e) && (bool)_infected.GetValue(e);
		}
		catch
		{
			return false;
		}
	}

	/// <summary>A command center other than <paramref name="except"/> that isn't infected or gone.</summary>
	private static bool AnotherStanding(DXEntity except)
	{
		DXGame current = DXGame.Current;
		if (current == null || _cc == null)
		{
			return false;
		}
		if (current.EntitiesOfType(_cc).Any((DXEntity c) => c != except && c != null && !c.Disposed && !IsInfected(c)))
		{
			return true;
		}
		// a loading level: the other command center may not be in the game's lists yet
		try
		{
			return DXLevel.Current?.Entities?.Any((DXEntity c) => c != except && c != null && _cc.IsInstanceOfType(c) && !c.Disposed && !IsInfected(c) && !c.Components.Any((DXComponent k) => _cinfected.IsInstanceOfType(k))) ?? false;
		}
		catch
		{
			return false;
		}
	}

	/// <summary>CInfected.method_1 (a building becomes infected): a command center while another stands doesn't end the game.</summary>
	private static void Infect_Prefix(object __instance, out object __state)
	{
		__state = null;
		try
		{
			if (!(__instance is DXComponent { Entity: var entity }) || entity == null || _cc == null || !_cc.IsInstanceOfType(entity))
			{
				return;
			}
			object obj = _params.Invoke(entity, null);
			_endIfInfected = _endIfInfected ?? obj?.GetType().GetProperty("EndGameIfInfected");
			if (obj == null || _endIfInfected == null || !(bool)_endIfInfected.GetValue(obj))
			{
				return;
			}
			if (AnotherStanding(entity))
			{
				_endIfInfected.SetValue(obj, false);
				__state = obj;
				int num = Ownership.Of(entity);
				Log.Info($"Fallen colonies: player {num}'s command center #{entity.ID:X} at ({entity.CellX}, {entity.CellY}) is overrun at tick {SimContext.Tick} - only that player is out, the game goes on");
			}
			else
			{
				_lossPending = true;
				Log.Info($"Fallen colonies: the last command center #{entity.ID:X} is overrun - the game is lost");
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Fallen colonies: " + (ex.InnerException ?? ex).Message);
		}
	}

	private static Exception Infect_Finalizer(Exception __exception, object __state)
	{
		if (__state != null)
		{
			try
			{
				_endIfInfected.SetValue(__state, true);
			}
			catch
			{
			}
		}
		return __exception;
	}

	/// <summary>EndGame's prefix on the HUD's end: true drops a loss that came from a CC's infection while another CC stands.</summary>
	public static bool SuppressLoss(bool won)
	{
		if (won || !_lossPending)
		{
			return false;
		}
		_lossPending = false;
		if (AnotherStanding(null))
		{
			Log.Info("Fallen colonies: a loss from a command center's infection while another command center stands - dropped");
			return true;
		}
		return false;
	}

	public static void Reset()
	{
		_lossPending = false;
	}

	/// <summary>The test key, every frame.</summary>
	public static void KeyFrame()
	{
		Session instance = Session.Instance;
		if (instance == null || !Colonies.On || !Session.LockstepRunning || instance.Replaying || (!Cheat.Active && !instance.Cfg.EndTest))
		{
			_key = false;
			return;
		}
		bool flag = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.K);
		if (flag && !_key)
		{
			try
			{
				DXEntity dXEntity = Hud.SelectedEntities().FirstOrDefault((DXEntity e) => _cc != null && _cc.IsInstanceOfType(e));
				if (dXEntity == null)
				{
					instance.ShowNotice("Fallen test (Ctrl+Shift+K): select a command center first", 4000, zh: "陷落测试（Ctrl+Shift+K）请先选择指挥中心。");
				}
				else
				{
					instance.ShowNotice("Fallen test: the selected command center will be overrun a few ticks from now", 5000,
						zh: "陷落测试已触发，所选指挥中心将在几帧后被攻陷。");
					Log.Info($"Fallen test key: command center #{dXEntity.ID:X} queued to be overrun");
					instance.QueueCommand(CmdKind.TestFallCC, BitConverter.GetBytes(dXEntity.ID));
				}
			}
			catch (Exception ex)
			{
				Log.Warn("Fallen test key: " + ex.Message);
			}
		}
		_key = flag;
	}

	/// <summary>The test command, on every PC: infects the command center as a zombie's hit would.</summary>
	public static void Execute(byte[] data)
	{
		try
		{
			if (data == null || data.Length < 8)
			{
				return;
			}
			DXEntity entityByID = DXGame.Current?.GetEntityByID(BitConverter.ToUInt64(data, 0));
			if (entityByID == null || entityByID.Disposed || _cc == null || !_cc.IsInstanceOfType(entityByID) || IsInfected(entityByID))
			{
				Log.Info("Fallen test: no standing command center with that id");
				return;
			}
			MethodInfo methodInfo = typeof(DXEntity).GetMethods().First((MethodInfo m) => m.Name == "AddComponent" && m.IsGenericMethodDefinition && m.GetParameters().Length == 0).MakeGenericMethod(_cinfected);
			methodInfo.Invoke(entityByID, null);
			Log.Info($"Fallen test: command center #{entityByID.ID:X} overrun at tick {SimContext.Tick}");
		}
		catch (Exception ex)
		{
			Log.Error("Fallen test failed", ex.InnerException ?? ex);
		}
	}
}
