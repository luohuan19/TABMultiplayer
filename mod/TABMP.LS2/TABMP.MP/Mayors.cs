using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Reflection.Emit;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMP.Game;
using TABMP.Sim;

namespace TABMP.MP;

/// <summary>
/// Choosing a mayor. When the colony grows, the game pauses and offers two mayors; the choice changes the game, so
/// it must be made the same way on every PC.
/// <list type="bullet">
/// <item>Co-op: each player votes in their own window. The votes are exchanged over the co-op channel; when all
/// players have voted, the host picks the winner (most votes, a tie by coin flip) and sends it as a
/// <see cref="CmdKind.ChooseMayor"/> command, which every PC applies at the same tick.</item>
/// <item>Single player with recording: the choice is recorded as a command and applied when it runs.</item>
/// </list>
/// The command carries the candidates and the chosen mayor's id, so the right mayor is applied even if the candidates
/// offered differ (which would itself mean a desync).
/// </summary>
public static class Mayors
{
	/// <summary>The game's mayor window closure (Class39+&lt;&gt;c__DisplayClass208_0): holds the two candidates.</summary>
	private static Type _closure;

	/// <summary>The closure's method_2(mayor): applies the chosen mayor and closes the window.</summary>
	private static MethodInfo _apply;

	/// <summary>The two candidates (zxmayor_0 and zxmayor_1).</summary>
	private static FieldInfo _male;

	private static FieldInfo _female;

	/// <summary>The closure of the mayor window open now (null once the choice is applied).</summary>
	private static object _latest;

	/// <summary>The vote round: one per mayor window in this session.</summary>
	private static int _round;

	/// <summary>True from the window opening until the result is applied.</summary>
	private static bool _roundOpen;

	/// <summary>The tick until which pause changes aren't sent to the other player (the window's own unpause).</summary>
	private static long _suppressPauseUntil = -1L;

	/// <summary>The round this player last voted in (one vote per round).</summary>
	private static int _myVoteRound;

	/// <summary>Votes by round, then by player: the mayor id voted for.</summary>
	private static readonly Dictionary<int, Dictionary<int, string>> _votes = new Dictionary<int, Dictionary<int, string>>();

	/// <summary>Mayor display names by id, for the notices.</summary>
	private static readonly Dictionary<string, string> _names = new Dictionary<string, string>();

	/// <summary>Rounds the host has already decided.</summary>
	private static readonly HashSet<int> _decided = new HashSet<int>();

	/// <summary>A result that arrived on a client before its own window opened; applied when it opens.</summary>
	private static byte[] _pendingResult;

	/// <summary>Votes needed to decide a round.</summary>
	public static int Players => Session.Instance?.PlayerCount ?? 2;

	internal static bool CanCheckpoint => !_roundOpen && _pendingResult == null && !_myShowPending &&
		!SuppressPauseBroadcast && !_votes.Keys.Any(n => n > _round);
	internal static int RoundForCheckpoint => _round;
	internal static void RestoreRound(int round) => _round = round;

	/// <summary>
	/// True while the mayor window's own pause and unpause shouldn't be sent to the other player: each PC pauses for its
	/// own window, so sending those would pause or unpause the partner.
	/// </summary>
	public static bool SuppressPauseBroadcast
	{
		get
		{
			Session instance = Session.Instance;
			if (instance == null || !instance.Coop)
			{
				return false;
			}
			if (_roundOpen)
			{
				return true;
			}
			long num = instance.Lock?.NextTick ?? (-1);
			if (num >= 0)
			{
				return num <= _suppressPauseUntil;
			}
			return false;
		}
	}

	/// <summary>A HUD status line during a co-op vote ("you voted X, other player choosing"), or null.</summary>
	public static string Status
	{
		get
		{
			Session s = Session.Instance;
			if (s == null || !s.Coop || !_roundOpen || Colonies.On)
			{
				return null;
			}
			_votes.TryGetValue(_round, out var value);
			string value2;
			string text = ((value != null && value.TryGetValue(s.Me, out value2)) ? NameOf(value2) : (UiText.Chinese ? "未投票" : "not yet"));
			int num = value?.Keys.Count((int k) => k != s.Me) ?? 0;
			if (UiText.Chinese) return $"市长投票 · 你 {text} · 队友已投 {num} 票";
			return "MAYOR VOTE: you " + text + ", other player " + ((num > 0) ? "voted" : "choosing");
		}
	}

	/// <summary>A mayor's display name, or the id if unknown.</summary>
	private static string NameOf(string id)
	{
		if (!_names.TryGetValue(id, out var value) || string.IsNullOrEmpty(value))
		{
			return id;
		}
		return value;
	}

	private static string MayorName(object mayor)
	{
		try
		{
			return (mayor?.GetType().GetProperty("Name")?.GetValue(mayor) as string) ?? "";
		}
		catch
		{
			return "";
		}
	}

	/// <summary>Hooks the window closure (constructor and apply) and the window's show method (Class39::method_31).</summary>
	public static void Patch(Harmony h)
	{
		_closure = G.T("Class39+<>c__DisplayClass208_0");
		_apply = G.M("Class39+<>c__DisplayClass208_0::method_2");
		_male = G.F("Class39+<>c__DisplayClass208_0::zxmayor_0");
		_female = G.F("Class39+<>c__DisplayClass208_0::zxmayor_1");
		h.Patch(AccessTools.Constructor(_closure), null, new HarmonyMethod(typeof(Mayors), "CtorPostfix"));
		h.Patch(_apply, new HarmonyMethod(typeof(Mayors), "ApplyPrefix"));
		h.Patch(AccessTools.PropertySetter(typeof(DXGame), "Paused"), new HarmonyMethod(typeof(Mayors), "PausePrefix"));
		try
		{
			MethodInfo original = G.M("Class39::method_31");
			h.Patch(original, new HarmonyMethod(typeof(Mayors), "ShowPrefix"), new HarmonyMethod(typeof(Mayors), "ShowPostfix"), new HarmonyMethod(typeof(Mayors), "ShowTranspiler"));
		}
		catch (Exception e)
		{
			Log.Error("Mayor window patch (co-op vote rounds) failed", e);
		}
	}

	/// <summary>
	/// Replaces the show method's DXModalScreen.IsInModal checks with <see cref="IsInModalForMayor"/>: the game won't
	/// show a mayor window while another modal is open, which in a session could make PCs disagree on whether it opened.
	/// </summary>
	private static IEnumerable<CodeInstruction> ShowTranspiler(IEnumerable<CodeInstruction> code)
	{
		MethodInfo getter = AccessTools.PropertyGetter(typeof(DXModalScreen), "IsInModal");
		MethodInfo mine = AccessTools.Method(typeof(Mayors), "IsInModalForMayor");
		int i = 0;
		foreach (CodeInstruction item in code)
		{
			if (item.Calls(getter))
			{
				item.opcode = OpCodes.Call;
				item.operand = mine;
				i++;
			}
			yield return item;
		}
		Log.Info($"Mayor window: {i} modal check(s) replaced");
	}

	/// <summary>In a session the window always opens; otherwise the game's modal check applies.</summary>
	public static bool IsInModalForMayor()
	{
		if (!Session.LockstepRunning)
		{
			return DXModalScreen.IsInModal;
		}
		return false;
	}

	/// <summary>A mayor window is opening: starts a new round.</summary>
	private static bool _showBlocked;

	private static bool ShowPrefix()
	{
		_showBlocked = false;
		// mc18: a colony's mayor window opens only on that player's PC
		if (Colonies.On && Session.LockstepRunning)
		{
			if (_myShowPending)
			{
				_myShowPending = false;
			}
			else if ((Session.Instance?.Me ?? 0) != 0)
			{
				Log.Info("Mayor window for player 0's colony: not shown on this PC");
				_showBlocked = true;
				return false;
			}
		}
		if (Session.LockstepRunning)
		{
			_round++;
			_roundOpen = true;
			Session instance = Session.Instance;
			Log.Info($"Mayor window {_round} opening before tick {instance?.Lock?.NextTick}" + ((instance != null && instance.Coop) ? (Colonies.On ? " (this colony's own mayor)" : " (co-op vote)") : ""));
		}
		return true;
	}

	/// <summary>Co-op: records the candidates' names, tells the player how the vote works, and shows any vote that came in early.</summary>
	private static void ShowPostfix()
	{
		if (!Session.LockstepRunning || _showBlocked)
		{
			return;
		}
		Session instance = Session.Instance;
		if (instance == null || !instance.Coop)
		{
			return;
		}
		try
		{
			_names[Id(_male.GetValue(_latest))] = MayorName(_male.GetValue(_latest));
			_names[Id(_female.GetValue(_latest))] = MayorName(_female.GetValue(_latest));
		}
		catch
		{
		}
		if (Colonies.On)
		{
			// mc16: multi-colony - every colony chooses its own mayor
			instance.ShowNotice("Choose your colony's mayor", 6000, zh: "请为你的基地选择市长");
			return;
		}
		instance.ShowNotice("Choose your mayor: both players vote. Most votes wins; a tie is decided by a coin flip.", 8000,
			zh: "请投票选出市长。得票最多者当选，平票时随机决定。");
		if (!_votes.TryGetValue(_round, out var value))
		{
			return;
		}
		foreach (KeyValuePair<int, string> item in value)
		{
			if (item.Key != instance.Me)
			{
				instance.ShowNotice("The other player voted for " + NameOf(item.Value), zh: "队友投给了 " + NameOf(item.Value));
			}
		}
	}

	/// <summary>Called every frame in a co-op session: applies a result that arrived early; the host checks if the round can be decided.</summary>
	public static void Frame()
	{
		Session instance = Session.Instance;
		if (instance == null || !instance.Coop || !Session.LockstepRunning)
		{
			return;
		}
		if (_pendingResult != null && _latest != null)
		{
			byte[] pendingResult = _pendingResult;
			_pendingResult = null;
			Log.Warn("Mayor: applying the host's result that arrived before this window opened");
			using (SimContext.Enter())
			{
				Apply(pendingResult, own: false);
				return;
			}
		}
		if (instance.HostMode && !Colonies.On)
		{
			TryDecide();
		}
	}

	/// <summary>This player clicked a mayor: records and sends the vote (once per round) instead of applying it.</summary>
	private static void LocalVote(object inst, object mayor)
	{
		Session instance = Session.Instance;
		if (!_roundOpen || inst != _latest)
		{
			Log.Warn("Mayor vote click on a window that isn't the open round");
			return;
		}
		if (_myVoteRound == _round)
		{
			instance.ShowNotice("You voted for " + NameOf(_votes[_round][instance.Me]) + " - waiting for the other player", 4000,
				zh: "你已投给 " + NameOf(_votes[_round][instance.Me]) + "，等待队友投票。");
			return;
		}
		string text = Id(mayor);
		_names[text] = MayorName(mayor);
		_myVoteRound = _round;
		AddVote(_round, instance.Me, text);
		Log.Info($"Mayor vote round {_round}: this player ({instance.Me}) votes {text}");
		instance.CoopSendMayorVote(_round, instance.Me, text, _names[text]);
		bool flag = _votes[_round].Count >= Players;
		instance.ShowNotice("You voted for " + NameOf(text) + (flag ? "" : " - waiting for the other player's vote"),
			zh: "你已投给 " + NameOf(text) + (flag ? "" : "，等待队友投票。"));
		if (instance.HostMode)
		{
			TryDecide();
		}
	}

	/// <summary>0.15.1: the test bot (--bot) votes for a random candidate when a mayor round is open and it hasn't voted.</summary>
	public static void BotVote(Random r)
	{
		if (!_roundOpen || _latest == null || _myVoteRound == _round || _male == null)
		{
			return;
		}
		object mayor = (r.Next(2) == 0) ? _male.GetValue(_latest) : _female.GetValue(_latest);
		if (mayor != null)
		{
			Log.Info("Bot: votes in the mayor window");
			LocalVote(_latest, mayor);
		}
	}

	/// <summary>Another player's vote (from the co-op channel).</summary>
	public static void OnRemoteVote(int round, int player, string id, string name)
	{
		Session instance = Session.Instance;
		// mc16: multi-colony - the other player chose their own colony's mayor ("MC|male|female")
		if (Colonies.On && name != null && name.StartsWith("MC|", StringComparison.Ordinal))
		{
			string[] array = name.Split('|');
			if (instance != null && instance.HostMode && array.Length >= 3)
			{
				Log.Info($"Mayor: player {player} chose {id} for their colony (candidates {array[1]} / {array[2]})");
				instance.RecordBetweenTicks(CmdKind.ChooseMayor, Encode((id == array[1]) ? 0 : 1, array[1], array[2], id), player);
			}
			return;
		}
		if (!string.IsNullOrEmpty(name))
		{
			_names[id] = name;
		}
		AddVote(round, player, id);
		Log.Info(string.Format("Mayor vote round {0}: player {1} votes {2} (this machine is at round {3}, window {4})", round, player, id, _round, _roundOpen ? "open" : "closed"));
		if (instance != null)
		{
			instance.ShowNotice("The other player voted for " + NameOf(id), zh: "队友投给了 " + NameOf(id));
			if (instance.HostMode)
			{
				TryDecide();
			}
		}
	}

	/// <summary>Records a vote; a player's first vote in a round counts.</summary>
	private static void AddVote(int round, int player, string id)
	{
		if (!_votes.TryGetValue(round, out var value))
		{
			value = (_votes[round] = new Dictionary<int, string>());
		}
		if (!value.ContainsKey(player))
		{
			value[player] = id;
		}
	}

	/// <summary>
	/// Host only: when all votes for the open round are in, picks the mayor with most votes (ties by coin flip; the
	/// random choice is fine because only the host makes it) and sends it as a ChooseMayor command.
	/// </summary>
	private static void TryDecide()
	{
		Session instance = Session.Instance;
		if (instance != null && instance.HostMode && _roundOpen && _latest != null && !_decided.Contains(_round) && _votes.TryGetValue(_round, out var value) && value.Count >= Players)
		{
			// A voter may have started catching up after casting a vote. Count only the active roster.
			var votes = value.Values.AsEnumerable();
			if (instance.Lock is LockstepN party)
			{
				var active = party.Players;
				if (active.Any(p => !value.ContainsKey(p))) return;
				votes = active.Select(p => value[p]);
			}
			var tally = (from x in votes
				group x by x into g
				select new
				{
					Id = g.Key,
					N = g.Count()
				} into x
				orderby x.N descending
				select x).ThenBy(x => x.Id, StringComparer.Ordinal).ToList();
			List<string> list = (from x in tally
				where x.N == tally[0].N
				select x.Id).ToList();
			string text = ((list.Count == 1) ? list[0] : list[new Random().Next(list.Count)]);
			Log.Info($"Mayor vote round {_round}: " + string.Join(", ", tally.Select(x => $"{x.Id} x{x.N}")) + ((list.Count > 1) ? (" - tie, coin flip: " + text) : (" - " + text + " wins")));
			_decided.Add(_round);
			object latest = _latest;
			object value2 = _male.GetValue(latest);
			object value3 = _female.GetValue(latest);
			int idx = ((!(Id(value2) == text)) ? 1 : 0);
			instance.RecordBetweenTicks(CmdKind.ChooseMayor, Encode(idx, Id(value2), Id(value3), text));
		}
	}

	/// <summary>Co-op: shows how the mayor was chosen (both voted, won the vote, or coin flip).</summary>
	private static void AnnounceResult(string chosen)
	{
		Session instance = Session.Instance;
		if (instance != null && instance.Coop)
		{
			Dictionary<int, string> value;
			string text = ((!_votes.TryGetValue(_round, out value) || value.Count <= 0) ? (NameOf(chosen) + " was chosen") : ((value.Values.Distinct().ToList().Count == 1) ? ("both players voted for " + NameOf(chosen)) : ((value.Values.Count((string x) => x == chosen) * 2 > value.Count) ? (NameOf(chosen) + " won the vote") : ("the vote was tied - the coin flip chose " + NameOf(chosen)))));
			instance.ShowNotice("New mayor: " + text, 8000, zh: "新任市长为 " + text);
			instance.CoopNote($"Mayor round {_round}: {text}");
		}
	}

	/// <summary>A mayor window closure was created: remember it as the current window.</summary>
	private static void CtorPostfix(object __instance)
	{
		_latest = __instance;
	}

	/// <summary>
	/// The player clicked a mayor. In a session the game's apply is skipped: co-op turns it into a vote, recording turns
	/// it into a command. The command, when it runs, applies it through <see cref="Apply"/> (with Replay.Active set,
	/// so this prefix lets it through).
	/// </summary>
	private static bool ApplyPrefix(object __instance, object __0)
	{
		if (!Session.LockstepRunning || Replay.Active)
		{
			return true;
		}
		if (Session.Instance.CatchingUp) return false;
		if (Session.Instance.Coop && Colonies.On)
		{
			ColonyChoice(__instance, __0);
			return false;
		}
		if (Session.Instance.Coop)
		{
			LocalVote(__instance, __0);
			return false;
		}
		if (Session.Instance.Recording || Session.Instance.Replaying)
		{
			int idx = ((__0 != _male.GetValue(__instance)) ? 1 : 0);
			if (Session.Instance.Recording)
			{
				Session.Instance.RecordBetweenTicks(CmdKind.ChooseMayor, Encode(idx, Id(_male.GetValue(__instance)), Id(_female.GetValue(__instance)), Id(__0)));
			}
			return false;
		}
		return false;
	}

	/// <summary>
	/// mc17, multi-colony: a colony's mayor window doesn't pause the game (the other player keeps playing; with a pause
	/// the two games got out of step around the choice). The other player's pause still applies.
	/// </summary>
	private static bool PausePrefix(bool value)
	{
		if (!value || !Colonies.On || !_roundOpen || !Session.LockstepRunning)
		{
			return true;
		}
		Session instance = Session.Instance;
		if (instance == null || instance.ApplyingRemotePause)
		{
			return true;
		}
		Log.Info("  (the mayor window's own pause: skipped in multi-colony - the game goes on)");
		return false;
	}

	/// <summary>mc18: this PC's colony reached a mayor milestone (ColonyTick) and its window is due; consumed by ShowPrefix.</summary>
	private static bool _myShowPending;

	private static MethodInfo _m3, _m4, _m23, _need, _ext, _campaign;

	private static PropertyInfo _allow, _states;

	/// <summary>
	/// mc18, multi-colony: the game checks for a new mayor in the HUD system's update, which runs in the simulation
	/// and so sees player 0's colony on every PC (both players got player 0's window). Player 0's check stays the game's;
	/// this does the same check for every other player's colony, every 60 ticks on both PCs (the same result), and
	/// opens the window only on that player's PC. ShowPrefix lets player 0's window open only on player 0's PC.
	/// </summary>
	private static bool _forceKey;

	/// <summary>
	/// mc30 test key, multi-colony with quick start or the test keys (--end-test): Ctrl+Shift+M opens this PC's
	/// colony's mayor window now (the next mayor level, up to 4), to try the mayors' bonuses. Only the window is local;
	/// the choice is an ordinary ChooseMayor command, so both PCs apply it as usual.
	/// </summary>
	public static void ForceKeyFrame()
	{
		Session instance = Session.Instance;
		if (instance == null || !Colonies.On || !Session.LockstepRunning || instance.Replaying || (!Cheat.Active && !instance.Cfg.EndTest))
		{
			_forceKey = false;
			return;
		}
		bool flag = Replay.IsRealKeyDown(DXKeys.ControlKey) && Replay.IsRealKeyDown(DXKeys.ShiftKey) && Replay.IsRealKeyDown(DXKeys.M);
		if (flag && !_forceKey)
		{
			if (_latest != null || _myShowPending)
			{
				Log.Info("Mayor test key: a mayor window is already open or due");
			}
			else
			{
				try
				{
					_myShowPending = true;
					Log.Info($"Mayor test key (Ctrl+Shift+M): player {instance.Me}'s mayor window opened");
					G.M("Class39::method_31").Invoke(G.M("Class39::smethod_2").Invoke(null, null), null);
				}
				catch (Exception ex)
				{
					_myShowPending = false;
					Log.Warn("Mayor test key: " + (ex.InnerException ?? ex).Message);
				}
			}
		}
		_forceKey = flag;
	}

	public static void ColonyTick(long tick)
	{
		if (!Colonies.On || tick % 60 != 0L || !Session.LockstepRunning)
		{
			return;
		}
		try
		{
			if (_m3 == null)
			{
				_m3 = G.M("ZX.ZXLevelState::method_3");
				_m4 = G.M("ZX.ZXLevelState::method_4");
				_m23 = G.M("ZX.ZXLevelState::method_23");
				_need = G.M("ZX.ZXMayor::smethod_0");
				_ext = G.M("ZX.GameSystems.ZXLevelExtension::smethod_0");
				_campaign = G.M("ZX.ZXCampaign::smethod_0");
				_allow = _ext.ReturnType.GetProperty("AllowMayors");
				_states = Hud.LevelStateCurrent.ReturnType.GetProperty("MayorStates");
			}
			object obj = _ext.Invoke(null, null);
			if (obj == null || !(bool)_allow.GetValue(obj) || _campaign.Invoke(null, null) != null)
			{
				return;
			}
			int me = Session.Instance?.Me ?? 0;
			for (int p = 1; p < Colonies.Players; p++)
			{
				if (Colonies.IsOut(p))
				{
					continue;
				}
				object obj2 = Colonies.StateOf(p);
				int saved = Ownership.Enter(p);
				try
				{
					if ((bool)_m3.Invoke(obj2, null))
					{
						continue;
					}
					int num = ((IList)_states.GetValue(obj2)).Count;
					int num2 = (int)_m23.Invoke(obj2, null);
					for (int i = num + 1; i <= 4; i++)
					{
						if (num2 < (int)_need.Invoke(null, new object[1] { i }))
						{
							continue;
						}
						_m4.Invoke(obj2, new object[1] { true });
						Log.Info($"Mayor: player {p}'s colony reached {num2} colonists - mayor {i} due" + ((p == me) ? " (window on this PC in 6 s)" : ""));
						if (p == me)
						{
							_myShowPending = true;
							DXHelper_Task.ExecuteWithDelay(6000, delegate
							{
								G.M("Class39::method_31").Invoke(G.M("Class39::smethod_2").Invoke(null, null), null);
							});
						}
						break;
					}
				}
				finally
				{
					Ownership.Restore(saved);
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Mayor check for the other colonies: " + (ex.InnerException ?? ex).Message);
		}
	}

	/// <summary>The local choice already sent for the open window (one per window).</summary>
	private static object _chosenFor;

	/// <summary>
	/// mc16, multi-colony: this player chose their own colony's mayor. The host runs it as a between-ticks ChooseMayor
	/// command for this player (a client sends it to the host first), so it applies to this player's colony state on
	/// every PC.
	/// </summary>
	private static void ColonyChoice(object inst, object mayor)
	{
		Session instance = Session.Instance;
		if (inst != _latest || _chosenFor == inst)
		{
			return;
		}
		_chosenFor = inst;
		string text = Id(_male.GetValue(inst));
		string text2 = Id(_female.GetValue(inst));
		string text3 = Id(mayor);
		_names[text3] = MayorName(mayor);
		Log.Info($"Mayor: this player ({instance.Me}) chooses {text3} for their colony");
		// mc17: an ordinary lockstep command from this player (the game isn't paused), applied at the same tick everywhere
		instance.QueueCommand(CmdKind.ChooseMayor, Encode((mayor == _male.GetValue(inst)) ? 0 : 1, text, text2, text3));
		instance.ShowNotice("You chose " + NameOf(text3) + " - taking office...", 3000, zh: "你选择了 " + NameOf(text3) + "，正在就任…");
	}

	/// <summary>
	/// mc16, multi-colony: another player's ChooseMayor, applied straight to their colony state (this PC's own mayor
	/// window, if one is open, is for this PC's colony and stays as it is): the mayor's own apply (its mayor record,
	/// bonus technologies and buildings, extra resources), the window flag cleared, and the other candidate's portrait
	/// marked used - what the window's button does.
	/// </summary>
	private static void ApplyToColony(byte[] data, int player)
	{
		BinaryReader binaryReader = new BinaryReader(new MemoryStream(data));
		binaryReader.ReadByte();
		string id = binaryReader.ReadString();
		string id2 = binaryReader.ReadString();
		string text = binaryReader.ReadString();
		object obj = ById(text);
		object obj2 = ById((text == id) ? id2 : id);
		object obj3 = Colonies.StateOf(player);
		if (obj == null || obj3 == null)
		{
			Log.Error($"ChooseMayor for player {player}: mayor {text} or the colony state not found");
			return;
		}
		G.M("ZX.ZXMayor::method_1").Invoke(obj, new object[1] { obj3 });
		G.M("ZX.ZXLevelState::method_4").Invoke(obj3, new object[1] { false });
		try
		{
			object obj4 = obj2?.GetType().GetProperty("Image")?.GetValue(obj2);
			object value = obj4?.GetType().GetProperty("ID")?.GetValue(obj4);
			if (value != null && obj3.GetType().GetProperty("IDImagesUsedByMayors")?.GetValue(obj3) is IList list)
			{
				list.Add(value);
			}
		}
		catch (Exception ex)
		{
			Log.Warn("ChooseMayor: other candidate's portrait: " + ex.Message);
		}
		Log.Info($"ChooseMayor: player {player}'s colony takes mayor {text}");
		Session.Instance?.ShowNotice("The other player chose a mayor: " + (MayorName(obj) ?? text), 5000,
			zh: "队友选出的市长为 " + (MayorName(obj) ?? text));
	}

	/// <summary>A mayor's id ("" if none).</summary>
	private static string Id(object mayor)
	{
		try
		{
			return (mayor?.GetType().GetProperty("ID")?.GetValue(mayor) as string) ?? "";
		}
		catch
		{
			return "";
		}
	}

	/// <summary>The ChooseMayor command body: candidate index (0 male, 1 female), both candidates' ids, the chosen id.</summary>
	private static byte[] Encode(int idx, string male, string female, string chosen)
	{
		using MemoryStream memoryStream = new MemoryStream();
		using BinaryWriter binaryWriter = new BinaryWriter(memoryStream);
		binaryWriter.Write((byte)idx);
		binaryWriter.Write(male);
		binaryWriter.Write(female);
		binaryWriter.Write(chosen);
		binaryWriter.Flush();
		return memoryStream.ToArray();
	}

	/// <summary>Finds a mayor by id in the game's mayor tables (static dictionaries on ZX.ZXMayor).</summary>
	private static object ById(string id)
	{
		Type type = G.T("ZX.ZXMayor");
		FieldInfo[] fields = type.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic);
		for (int i = 0; i < fields.Length; i++)
		{
			if (!(fields[i].GetValue(null) is IDictionary dictionary))
			{
				continue;
			}
			foreach (DictionaryEntry item in dictionary)
			{
				if (item.Value != null && type.IsInstanceOfType(item.Value) && Id(item.Value) == id)
				{
					return item.Value;
				}
			}
		}
		return null;
	}

	/// <summary>
	/// Runs a ChooseMayor command: applies the chosen mayor to the open window and logs the bonus entities the colony
	/// now gets. A client whose window isn't open yet keeps the result until it opens (<see cref="Frame"/>).
	/// </summary>
	public static void Apply(byte[] data, bool own, int player = -1)
	{
		if (Colonies.On && !own && player >= 0 && data.Length > 1)
		{
			ApplyToColony(data, player);
			return;
		}
		object latest = _latest;
		if (latest == null)
		{
			Session instance = Session.Instance;
			if (instance != null && instance.Coop && instance.IsClient)
			{
				_pendingResult = data;
				Log.Warn("ChooseMayor: the host's result arrived before this machine's mayor window opened - kept until it opens");
			}
			else
			{
				Log.Warn("ChooseMayor: no mayor window open (already chosen?)");
			}
			return;
		}
		_latest = null;
		_roundOpen = false;
		// The window's unpause comes right after this; don't send it to the other player.
		_suppressPauseUntil = Session.Instance?.Lock?.NextTick ?? (-1);
		object obj = ((data[0] == 0) ? _male.GetValue(latest) : _female.GetValue(latest));
		// Older commands carry only the index; newer ones also carry the ids, which are preferred.
		if (data.Length > 1)
		{
			BinaryReader binaryReader = new BinaryReader(new MemoryStream(data));
			binaryReader.ReadByte();
			string text = binaryReader.ReadString();
			string text2 = binaryReader.ReadString();
			string text3 = binaryReader.ReadString();
			string text4 = Id(_male.GetValue(latest));
			string text5 = Id(_female.GetValue(latest));
			if (text4 == text && text5 == text2)
			{
				Log.Info("ChooseMayor: " + text3 + " (same candidates as recorded: " + text4 + " / " + text5 + ")");
			}
			else
			{
				Log.Warn("ChooseMayor: CANDIDATES DIFFER - recorded " + text + " / " + text2 + ", offered here " + text4 + " / " + text5 + "; applying the recorded choice " + text3);
			}
			if (text3 == text4)
			{
				obj = _male.GetValue(latest);
			}
			else if (text3 == text5)
			{
				obj = _female.GetValue(latest);
			}
			else
			{
				object obj2 = ById(text3);
				if (obj2 != null)
				{
					obj = obj2;
				}
				else
				{
					Log.Error("ChooseMayor: recorded mayor " + text3 + " not found in the mayor table");
				}
			}
		}
		bool active = Replay.Active;
		Replay.Active = true;
		try
		{
			if (Colonies.On)
			{
				Session.Instance?.ShowNotice("New mayor: " + NameOf(Id(obj)), 6000, zh: "新任市长为 " + NameOf(Id(obj)));
			}
			else
			{
				AnnounceResult(Id(obj));
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Mayor result notice: " + ex.Message);
		}
		try
		{
			_apply.Invoke(latest, new object[1] { obj });
		}
		catch (Exception ex2)
		{
			Log.Error("ChooseMayor apply failed", ex2.InnerException ?? ex2);
		}
		try
		{
			object obj3 = Hud.LevelState();
			if (!(obj3?.GetType().GetProperty("BonusEntityTemplates")?.GetValue(obj3) is IDictionary dictionary))
			{
				return;
			}
			List<string> list = new List<string>();
			foreach (DictionaryEntry item in dictionary)
			{
				object obj4 = null;
				try
				{
					obj4 = typeof(DXProject).GetMethod("EntityTemplateFromID")?.Invoke(DXProject.Current, new object[1] { item.Key });
				}
				catch
				{
				}
				list.Add(string.Format("{0} x{1}", (obj4 == null) ? ("template " + item.Key?.ToString() + " NOT FOUND") : obj4.GetType().GetProperty("Name")?.GetValue(obj4), item.Value));
			}
			Log.Info("Mayor bonus entities: " + ((list.Count == 0) ? "none" : string.Join(", ", list)));
		}
		catch (Exception ex3)
		{
			Log.Warn("Mayor bonus log: " + ex3.Message);
		}
		finally
		{
			Replay.Active = active;
		}
	}

	/// <summary>Clears all vote state (at a session start).</summary>
	public static void Reset()
	{
		_latest = null;
		_round = 0;
		_roundOpen = false;
		_suppressPauseUntil = -1L;
		_myVoteRound = 0;
		_votes.Clear();
		_decided.Clear();
		_pendingResult = null;
	}
}
