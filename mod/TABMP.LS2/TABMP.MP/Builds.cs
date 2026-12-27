using System;
using System.Collections.Generic;
using System.Linq;
using System.Drawing;
using System.Reflection;
using System.Reflection.Emit;
using System.Linq.Expressions;
using DXVision;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Building placement during a replayed command. The game's Build command (ZX.Commands.Build::smethod_6) checks the
/// site against this PC's preview, which can differ from the shared state when two players act in the same tick, so
/// this class watches each replayed placement: it logs why a build wasn't placed, refunds its cost when the game took
/// the resources but placed nothing, and remembers what was placed this tick so overlapping placements can be dropped.
/// </summary>
public static class Builds
{
	[ThreadStatic]
	/// <summary>Nesting depth of the Build placement method on this thread (it can call itself); &gt;0 while placing.</summary>
	private static int _inPlace;

	[ThreadStatic]
	/// <summary>Set when the game played its "can't do that" sound during the placement, i.e. the placement failed.</summary>
	private static bool _failed;

	[ThreadStatic]
	/// <summary>True between <see cref="BeginReplay"/> and <see cref="EndReplay"/>: only replayed placements are checked and refunded.</summary>
	private static bool _replay;

	/// <summary>ZXResourcesCost::smethod_2(Type): the resource cost of a building type.</summary>
	private static MethodInfo _costOf;

	/// <summary>ZXLevelState::method_75(cost): gives a cost back to the colony.</summary>
	private static MethodInfo _refund;

	/// <summary>ZXCommandTarget::method_6: the cell rectangle a build target covers.</summary>
	private static MethodInfo _targetArea;

	/// <summary>ZXEntity::method_22: an entity's parameters object (holds CanBeDestroyed).</summary>
	private static MethodInfo _params;

	/// <summary>The tick <see cref="_placedThisTick"/> belongs to; the list is cleared when the tick changes.</summary>
	private static long _placedTick = -1L;

	/// <summary>Cell areas of the buildings placed by replayed commands in the current tick.</summary>
	private static readonly List<Rectangle> _placedThisTick = new List<Rectangle>();

	/// <summary>ZXEntity.Team, looked up on first use.</summary>
	private static PropertyInfo _team;

	/// <summary>True while the game's Build placement method is running on this thread (used by the Build-command patch in Patches).</summary>
	public static bool InPlace => _inPlace > 0;

	/// <summary>Hooks the placement method, the error sound (to detect failures) and adds finalizers that log exceptions from replayed commands.</summary>
	public static void Patch(Harmony h)
	{
		MethodInfo original = G.M("ZX.Commands.Build::smethod_6");
		h.Patch(original, new HarmonyMethod(typeof(Builds), "PlacePrefix"), new HarmonyMethod(typeof(Builds), "PlacePostfix"));
		h.Patch(G.M("Class51::method_37"), new HarmonyMethod(typeof(Builds), "ErrorSoundPrefix"));
		_costOf = G.M("ZX.ZXResourcesCost::smethod_2", typeof(Type));
		_refund = G.M("ZX.ZXLevelState::method_75");
		h.Patch(G.M("ZX.Commands.ZXCommand::method_19"), null, null, null, new HarmonyMethod(typeof(Builds), "Method19_Finalizer"));
		h.Patch(original, null, null, null, new HarmonyMethod(typeof(Builds), "Place_Finalizer"));
		_targetArea = G.M("ZX.Commands.ZXCommandTarget::method_6");
		_params = G.M("ZX.Entities.ZXEntity::method_22");
		try
		{
			// mc34: Structure.vmethod_7 itself can't be patched (exception filters), so its call in the placement is
			_siteCheck = G.M("ZX.Entities.ZXEntity::vmethod_7");
			ParameterExpression o = Expression.Parameter(typeof(object), "o");
			ParameterExpression x = Expression.Parameter(typeof(int), "x");
			ParameterExpression y = Expression.Parameter(typeof(int), "y");
			_siteCall = Expression.Lambda<Func<object, int, int, bool>>(Expression.Call(Expression.Convert(o, _siteCheck.DeclaringType), _siteCheck, x, y), o, x, y).Compile();
			h.Patch(original, null, null, new HarmonyMethod(typeof(Builds), "Place_Transpiler"));
			Log.Info($"Builds: the placement's site check also sees buildings placed by orders a moment ago ({_siteSites} call)");
		}
		catch (Exception e)
		{
			Log.Error("Builds: patching the site check failed", e);
		}
	}

	private static MethodInfo _siteCheck;

	private static Func<object, int, int, bool> _siteCall;

	private static int _siteSites;

	private static IEnumerable<CodeInstruction> Place_Transpiler(IEnumerable<CodeInstruction> instructions)
	{
		MethodInfo operand = AccessTools.Method(typeof(Builds), "SiteCheck");
		foreach (CodeInstruction instruction in instructions)
		{
			if (instruction.operand is MethodInfo methodInfo && methodInfo.Name == _siteCheck.Name && methodInfo.GetParameters().Length == 2 && methodInfo.DeclaringType.IsAssignableFrom(_siteCheck.DeclaringType))
			{
				instruction.opcode = OpCodes.Call;
				instruction.operand = operand;
				_siteSites++;
			}
			yield return instruction;
		}
	}

	private static readonly AccessTools.FieldRef<DXGame, Dictionary<Type, HashSet<DXEntity>>> _perType = AccessTools.FieldRefAccess<DXGame, Dictionary<Type, HashSet<DXEntity>>>("_EntitiesPerType");

	/// <summary>
	/// mc35: the placement's site check. A building placed by an order goes into the game's entity lists only at the
	/// start of the next frame (InvokeOnStartFrame -> AddToScene), so a second order in the same tick - a drag - was
	/// checked without it (hunter cottages side by side: the margins and resource-area overlap rules look only at listed
	/// buildings). While a replayed placement is checked, the buildings placed by recent orders and not listed yet are
	/// put in the game's per-type lists for the check and taken out again.
	/// </summary>
	public static bool SiteCheck(object e, int x, int y)
	{
		if (_inPlace == 0 || !_replay)
		{
			return _siteCall(e, x, y);
		}
		DXGame current = DXGame.Current;
		List<DXEntity> list = null;
		lock (_recent)
		{
			_recent.RemoveAll(((long tick, DXEntity e) r) => r.e == null || r.e.Disposed || SimContext.Tick - r.tick > 3 || current.GetEntityByID(r.e.ID) != null);
			if (_recent.Count > 0)
			{
				list = _recent.Select(((long tick, DXEntity e) r) => r.e).Where((DXEntity d) => d != e).ToList();
			}
		}
		if (list == null || list.Count == 0 || current == null)
		{
			return _siteCall(e, x, y);
		}
		if (!_siteCall(e, x, y))
		{
			return false;
		}
		Dictionary<Type, HashSet<DXEntity>> dictionary = _perType(current);
		List<(HashSet<DXEntity>, DXEntity)> list2 = new List<(HashSet<DXEntity>, DXEntity)>();
		bool flag;
		try
		{
			foreach (DXEntity item in list)
			{
				Type type = item.GetType();
				while (type != null && type != typeof(DXEntity))
				{
					if (dictionary.TryGetValue(type, out var value) && value.Add(item))
					{
						list2.Add((value, item));
					}
					type = type.BaseType;
				}
			}
			flag = _siteCall(e, x, y);
		}
		finally
		{
			foreach (var (hashSet, item2) in list2)
			{
				hashSet.Remove(item2);
			}
		}
		if (!flag && _marginDrops++ < 30)
		{
			Log.Info($"Build placement: cell ({x}, {y}) refused - too close to a building placed by an order a moment ago, not listed by the game yet");
		}
		return flag;
	}

	/// <summary>Buildings placed by replayed orders in the last few ticks (the game may not list them yet).</summary>
	private static readonly List<(long tick, DXEntity e)> _recent = new List<(long, DXEntity)>();

	private static int _marginDrops;

	/// <summary>Logs an exception thrown by a replayed command and lets it propagate unchanged.</summary>
	private static Exception Method19_Finalizer(Exception __exception)
	{
		if (__exception != null && Replay.Active)
		{
			Log.Error("Exception during replayed command", __exception);
		}
		return __exception;
	}

	/// <summary>Called by <see cref="Replay"/> before it runs a player's command.</summary>
	public static void BeginReplay()
	{
		_replay = true;
	}

	/// <summary>Called by <see cref="Replay"/> after the command has run.</summary>
	public static void EndReplay()
	{
		_replay = false;
	}

	/// <summary>Counts nested placement calls; the outermost one resets the failure flag.</summary>
	private static void PlacePrefix(out int __state)
	{
		__state = _inPlace;
		_inPlace++;
		if (_inPlace == 1)
		{
			_failed = false;
		}
	}

	// Harmony skips the postfix when a placement throws. Restore this call's
	// entry depth even if an outer placement catches the error and retries.
	private static Exception Place_Finalizer(Exception __exception, int __state)
	{
		_inPlace = __state;
		if (_inPlace == 0) _failed = false;
		return Method19_Finalizer(__exception);
	}

	/// <summary>
	/// True if a build target overlaps a building placed earlier this tick or an existing structure of the builder's
	/// team. <see cref="Replay"/> drops such placements: two players can place on the same spot in the same tick, and the
	/// game (which checks only this PC's preview) would place both.
	/// </summary>
	/// <param name="boxedTarget">The command's ZXCommandTarget (boxed).</param>
	/// <param name="builder">The entity giving the order; its team decides which structures count.</param>
	/// <param name="what">A description of the overlapping structure, for the log.</param>
	public static bool SiteHasPlayerStructure(object boxedTarget, DXEntity builder, out string what)
	{
		what = null;
		Rectangle rectangle = (Rectangle)_targetArea.Invoke(boxedTarget, null);
		if (_placedTick != SimContext.Tick)
		{
			_placedTick = SimContext.Tick;
			_placedThisTick.Clear();
		}
		foreach (Rectangle item in _placedThisTick)
		{
			if (item.IntersectsWith(rectangle))
			{
				what = $"a building placed earlier this tick {item} (target {rectangle})";
				return true;
			}
		}
		if (_team == null)
		{
			_team = Hud.ZXEntityType.GetProperty("Team");
		}
		object obj = ((builder != null) ? _team.GetValue(builder) : null);
		foreach (DXEntity item2 in DXWorldGrid.EntitiesAtCellArea(rectangle, 2048u))
		{
			if (Hud.ZXEntityType.IsInstanceOfType(item2) && !item2.Disposed && obj != null && object.Equals(_team.GetValue(item2), obj))
			{
				what = $"{G.ReadableTypeName(item2.GetType())}#{item2.ID:X} {item2.CellArea} (target {rectangle})";
				return true;
			}
		}
		return false;
	}

	/// <summary>
	/// The first game entity on a build site, and whether it "can be destroyed" (e.g. trees or rubble: the game clears
	/// the site and retries the placement later, so it's not a failure).
	/// </summary>
	private static (DXEntity blocker, bool retries) SiteBlocker(object boxedTarget)
	{
		foreach (DXEntity item2 in DXWorldGrid.EntitiesAtCellArea((Rectangle)_targetArea.Invoke(boxedTarget, null), 2048u))
		{
			if (Hud.ZXEntityType.IsInstanceOfType(item2))
			{
				object obj = _params.Invoke(item2, null);
				bool item = (bool)obj.GetType().GetProperty("CanBeDestroyed").GetValue(obj);
				return (blocker: item2, retries: item);
			}
		}
		return (blocker: null, retries: false);
	}

	/// <summary>The game's error sound (Class51::method_37) during a placement means the placement failed.</summary>
	private static void ErrorSoundPrefix()
	{
		if (_inPlace > 0)
		{
			_failed = true;
		}
	}

	/// <summary>
	/// After the outermost placement of a replayed command: logs the outcome, records a placed building's area for this
	/// tick, and refunds the cost of a build that failed or was blocked.
	/// </summary>
	/// <param name="__result">The placed entity, or null.</param>
	/// <param name="__1">The build target (boxed ZXCommandTarget).</param>
	/// <param name="__2">The building type.</param>
	/// <param name="__3">True when the game doesn't charge for this placement, so there's nothing to refund.</param>
	private static void PlacePostfix(object __result, object __1, Type __2, bool __3)
	{
		_inPlace--;
		if (_inPlace != 0)
		{
			return;
		}
		// flag: the site is occupied by something that won't be cleared, so the build won't happen and must be refunded.
		bool flag = false;
		if (_replay && __result == null && !_failed)
		{
			try
			{
				(DXEntity blocker, bool retries) tuple = SiteBlocker(__1);
				DXEntity item = tuple.blocker;
				bool item2 = tuple.retries;
				flag = item != null && !item2;
				Log.Info("Build placement " + __2?.Name + ": " + ((item == null) ? "not placed" : (item2 ? "site being cleared, retried later" : $"site occupied by {G.ReadableTypeName(item.GetType())}#{item.ID:X} {item.CellArea} (target {_targetArea.Invoke(__1, null)})")));
			}
			catch (Exception ex)
			{
				Log.Warn("Placement check: " + (ex.InnerException ?? ex).Message);
			}
		}
		else if (_replay)
		{
			Log.Info("Build placement " + __2?.Name + ": " + ((__result != null) ? "placed" : "invalid site"));
		}
		if (_replay && __result is DXEntity dXEntity)
		{
			if (_placedTick != SimContext.Tick)
			{
				_placedTick = SimContext.Tick;
				_placedThisTick.Clear();
			}
			_placedThisTick.Add(dXEntity.CellArea);
			lock (_recent)
			{
				_recent.Add((SimContext.Tick, dXEntity));
			}
		}
		if (_replay && (_failed || flag) && __result == null && !__3)
		{
			try
			{
				object obj = _costOf.Invoke(null, new object[1] { __2 });
				_refund.Invoke(Hud.LevelState(), new object[1] { obj });
				Log.Info("Build of " + __2.Name + " not placed; refunded");
			}
			catch (Exception ex2)
			{
				Log.Error("Build refund failed", ex2.InnerException ?? ex2);
			}
		}
		_failed = false;
	}
}
