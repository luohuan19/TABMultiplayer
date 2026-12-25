using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Reflection;
using System.Text;
using System.Threading;
using System.Windows.Forms;
using DXVision;
using DXVision.GUI;
using HarmonyLib;
using TABMP.Game;
using TABMP.Launcher;
using TABMP.Net;

namespace TABMP.MP;

/// <summary>
/// The "Multiplayer" entry in the game's own main menu (New Game &gt; Multiplayer), for a game started in the menu
/// mode: host a new game, host a save, or join with an invite link or address, without the launcher.
/// <para>When the launcher passed the host and join settings (Config.MenuHost / MenuJoin, base64-encoded configs)
/// and MenuLive is on, the session starts in the running game (<see cref="Boot.InstallHarnessLate"/>). Otherwise, or
/// if that fails, the game restarts through the launcher exe with the chosen action on the command line
/// (<c>--from-menu &lt;action&gt; ...</c>).</para>
/// </summary>
public static class MainMenu
{
	/// <summary>This class's own Harmony instance (non-null once installed).</summary>
	private static Harmony _h;

	/// <summary>The game's main menu screen (Class49), captured when it loads.</summary>
	private static object _menu;

	/// <summary>ZX.GUI.ZXButtonLink: the game's menu button type, so added buttons look like the game's.</summary>
	private static Type _buttonType;

	/// <summary>"Host a new game" was chosen: the next map generated from the survival window is hosted instead of started.</summary>
	private static bool _hostPending;

	/// <summary>True while this class opens the survival window itself (so <see cref="_hostPending"/> survives it).</summary>
	private static bool _ourSurvivalCall;

	/// <summary>The text renderer of the game's New Game buttons, reused for the added buttons.</summary>
	private static object _renderer;

	/// <summary>The config the game started with (holds the menu settings).</summary>
	private static Config _menuCfg;

	/// <summary>Host and join can start in the running game (MenuLive with both role configs present).</summary>
	private static bool Live
	{
		get
		{
			if (_menuCfg != null && _menuCfg.MenuLive && !string.IsNullOrEmpty(_menuCfg.MenuHost))
			{
				return !string.IsNullOrEmpty(_menuCfg.MenuJoin);
			}
			return false;
		}
	}

	/// <summary>Hooks the main menu's load (to add the entry), the survival button and the random-map generation.</summary>
	public static void Install()
	{
		if (_h != null)
		{
			return;
		}
		_menuCfg = Config.Current;
		_h = new Harmony("tabmp.mainmenu");
		try
		{
			_buttonType = G.T("ZX.GUI.ZXButtonLink");
			_h.Patch(G.M("Class49::OnLoad"), null, new HarmonyMethod(typeof(MainMenu), "OnLoad_Postfix"));
			_h.Patch(G.M("Class49::method_19"), new HarmonyMethod(typeof(MainMenu), "SurvivalButton_Prefix"));
			_h.Patch(G.M("Class44::smethod_1", "ZX.GameSystems.ZXRandomLevelParams"), new HarmonyMethod(typeof(MainMenu), "Generate_Prefix"));
			Log.Info("Main menu: Multiplayer entry installed (New Game > Multiplayer)");
		}
		catch (Exception e)
		{
			Log.Error("Main menu: installing the Multiplayer entry failed", e);
		}
	}

	/// <summary>Replaces the New Game list's single-player entries with "Multiplayer" (list 1 in the menu's dictionary;
	/// its entries end at a null, the gap before "(Back)") and removes "Continue last game" from the main list.</summary>
	private static void OnLoad_Postfix(object __instance)
	{
		try
		{
			_menu = __instance;
			IDictionary dictionary = (IDictionary)Field("dictionary_0");
			object obj = null;
			foreach (object key in dictionary.Keys)
			{
				if (Convert.ToInt32(key) == 1)
				{
					obj = key;
				}
			}
			if (obj == null)
			{
				Log.Warn("Main menu: no New Game list");
				return;
			}
			IList list = (IList)dictionary[obj];
			foreach (object item in list)
			{
				if (item != null)
				{
					_renderer = TextRendererProp(item)?.GetValue(item);
					break;
				}
			}
			// 0.15.0: the mod is for multiplayer only, so the single-player entries (Campaign, Survival Game, Challenge of
			// the Week and, on Steam, Custom Level - everything before the list's gap) are removed; Multiplayer takes
			// their place. (The survival window itself is still opened by Multiplayer > Host a new game.)
			int removed = 0;
			while (list.Count > 0 && list[0] != null)
			{
				list.RemoveAt(0);
				removed++;
			}
			list.Insert(0, Button((UiText.Chinese ? "多人游戏" : "Multiplayer"), ShowMultiplayer));
			// The main list's "Continue last game" loads the last single-player game: removed as well.
			object mainKey = null;
			foreach (object key2 in dictionary.Keys)
			{
				if (Convert.ToInt32(key2) == 0)
				{
					mainKey = key2;
				}
			}
			bool mainChanged = false;
			if (mainKey != null)
			{
				IList mainList = (IList)dictionary[mainKey];
				object cont = Field("zxbuttonLink_0");
				if (cont != null && mainList.Contains(cont))
				{
					mainList.Remove(cont);
					mainChanged = true;
				}
			}
			Log.Info($"Main menu: {removed} single-player New Game entries removed" + (mainChanged ? ", and Continue last game" : ""));
			if (mainChanged)
			{
				// The main list is already on screen: show it again without the removed button.
				MethodInfo methodInfo = G.M("Class49::method_2");
				methodInfo.Invoke(_menu, new object[1] { Enum.ToObject(methodInfo.GetParameters()[0].ParameterType, 0) });
			}
		}
		catch (Exception e)
		{
			Log.Error("Main menu: adding Multiplayer failed", e);
		}
	}

	/// <summary>A field of the main menu screen (Class49) by its obfuscated name.</summary>
	private static object Field(string name)
	{
		return G.F("Class49::" + name).GetValue(_menu);
	}

	/// <summary>A game-style menu button that runs <paramref name="click"/> (errors are logged).</summary>
	private static DXButton Button(string text, Action click)
	{
		DXButton dXButton = (DXButton)Activator.CreateInstance(_buttonType, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic, null, new object[2]
		{
			text,
			new DXKeys[0]
		}, null);
		if (_renderer != null)
		{
			try
			{
				TextRendererProp(dXButton)?.SetValue(dXButton, _renderer);
			}
			catch
			{
			}
		}
		dXButton.Activated += delegate
		{
			try
			{
				click();
			}
			catch (Exception e)
			{
				Log.Error("Main menu: " + text, e);
			}
		};
		return dXButton;
	}

	/// <summary>A button's TextRenderer property.</summary>
	private static PropertyInfo TextRendererProp(object o)
	{
		return o.GetType().GetProperty("TextRenderer", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
	}

	/// <summary>Replaces the menu's button rows (a null row is a gap).</summary>
	private static void ShowRows(IEnumerable<DXButton> rows)
	{
		DXGridLayout dXGridLayout = (DXGridLayout)Field("dxgridLayout_0");
		dXGridLayout.DeleteAllRows();
		foreach (DXButton row in rows)
		{
			if (row == null)
			{
				dXGridLayout.AddRow();
				continue;
			}
			dXGridLayout.AddRow(row);
		}
	}

	/// <summary>Shows the game's New Game list again (Class49::method_2 with list 1).</summary>
	private static void BackToNewGame()
	{
		MethodInfo methodInfo = G.M("Class49::method_2");
		object obj = Enum.ToObject(methodInfo.GetParameters()[0].ParameterType, 1);
		methodInfo.Invoke(_menu, new object[1] { obj });
	}

	/// <summary>The Multiplayer page; its buttons depend on whether this PC is already hosting, joining, or neither.</summary>
	private static void ShowMultiplayer()
	{
		Session instance = Session.Instance;
		if (instance != null && instance.HostMode)
		{
			DXButton copy = null;
			copy = Button((UiText.Chinese ? "复制邀请链接" : "Copy the invite link"), delegate
			{
				CopyInvite(copy);
			});
			DXGridLayout dXGridLayout = (DXGridLayout)Field("dxgridLayout_0");
			dXGridLayout.DeleteAllRows();
			dXGridLayout.AddRow(copy);
			dXGridLayout.AddRow(Button((UiText.Chinese ? "选择地图并开始" : "Choose the map and start"), OpenSurvivalWindow));
			dXGridLayout.AddRow(Button((UiText.Chinese ? "读取存档开房" : "Host a saved game"), ShowSaves));
			dXGridLayout.AddRow();
			dXGridLayout.AddRow(Button((UiText.Chinese ? "退出联机（将重启游戏）" : "Leave multiplayer (restarts the game)"), delegate
			{
				Restart("menu");
			}));
			dXGridLayout.AddRow(Button((UiText.Chinese ? "（返回）" : "(Back)"), BackToNewGame));
			return;
		}
		List<DXButton> list = new List<DXButton>();
		if (instance != null && instance.IsClient)
		{
			list.Add(Button(UiText.Chinese ? $"正在加入 {instance.Cfg.JoinAddress}，房主开局后将自动加载" : "Joining " + instance.Cfg.JoinAddress + " - the game loads when the host starts it", delegate
			{
			}));
			list.Add(null);
			list.Add(Button((UiText.Chinese ? "退出联机（将重启游戏）" : "Leave multiplayer (restarts the game)"), delegate
			{
				Restart("menu");
			}));
			list.Add(Button((UiText.Chinese ? "（返回）" : "(Back)"), BackToNewGame));
			ShowRows(list);
			return;
		}
		list.Add(Button((UiText.Chinese ? "创建新房间" : "Host a new game"), HostNew));
		list.Add(Button((UiText.Chinese ? "读取存档开房" : "Host a saved game"), ShowSaves));
		list.Add(Button((UiText.Chinese ? "加入房间" : "Join a game"), Join));
		list.Add(null);
		list.Add(Button((UiText.Chinese ? "TABMP 启动器" : "TABMP launcher"), delegate
		{
			Restart("launcher");
		}));
		list.Add(Button((UiText.Chinese ? "（返回）" : "(Back)"), BackToNewGame));
		ShowRows(list);
	}

	/// <summary>This PC's public IPv4: from UPnP if the router gave a public one, else from a web service.</summary>
	private static string PublicAddress()
	{
		if (Upnp.ExternalIp == null || Upnp.IsPrivate(Upnp.ExternalIp))
		{
			return PublicIp();
		}
		return Upnp.ExternalIp;
	}

	/// <summary>The host or join config the launcher passed, keeping the menu settings.</summary>
	private static Config RoleConfig(bool host)
	{
		Config config = Config.Deserialize(Encoding.UTF8.GetString(Convert.FromBase64String(host ? _menuCfg.MenuHost : _menuCfg.MenuJoin)));
		config.ModDir = _menuCfg.ModDir;
		config.MenuHost = _menuCfg.MenuHost;
		config.MenuJoin = _menuCfg.MenuJoin;
		config.MenuLive = _menuCfg.MenuLive;
		return config;
	}

	/// <summary>Starts the session in the running game; false (logged) if it can't, so the caller restarts instead.</summary>
	private static bool GoLive(Config c)
	{
		if (!Boot.InstallHarnessLate(c, out var why))
		{
			Log.Warn("Main menu: hosting / joining in the running game didn't work (" + why + ") - starting the game again instead");
			return false;
		}
		return true;
	}

	/// <summary>"Host a new game": goes live as host if possible, otherwise opens the survival window and restarts once the map is chosen.</summary>
	private static void HostNew()
	{
		Session instance = Session.Instance;
		if (instance == null && Live)
		{
			Config config = RoleConfig(host: true);
			config.HostGame = "";
			if (GoLive(config))
			{
				ShowMultiplayer();
				return;
			}
		}
		if (instance != null && instance.HostMode)
		{
			ShowMultiplayer();
			return;
		}
		_hostPending = true;
		OpenSurvivalWindow();
	}

	/// <summary>Opens the game's survival (custom game) window.</summary>
	private static void OpenSurvivalWindow()
	{
		_ourSurvivalCall = true;
		try
		{
			G.M("Class49::method_19").Invoke(_menu, new object[1]);
		}
		finally
		{
			_ourSurvivalCall = false;
		}
	}

	/// <summary>Hosts a save: loads it in the running game when hosting, otherwise goes live or restarts as host with it.</summary>
	private static void HostSave(string name)
	{
		Session instance = Session.Instance;
		if (instance == null && Live)
		{
			Config config = RoleConfig(host: true);
			config.HostGame = "load";
			config.HostSave = name;
			if (GoLive(config))
			{
				ShowMultiplayer();
				return;
			}
		}
		if (instance != null && instance.HostMode)
		{
			Log.Info("Main menu: hosting the save " + name);
			G.M("Class39::method_30").Invoke(DXGame.Current, new object[1] { name });
		}
		else
		{
			Restart("host-load", "--save", name);
		}
	}

	/// <summary>
	/// Joins the given invite link or address. Live joining resolves the address on a background thread (it may probe
	/// the invite's addresses) and then starts the session on the game thread; otherwise the game restarts to join.
	/// </summary>
	private static void JoinTarget(string text)
	{
		if (Session.Instance == null && Live)
		{
			Config c = RoleConfig(host: false);
			string target = text;
			Thread thread = new Thread((ThreadStart)delegate
			{
				bool ok = Resolve(target, c);
				DXGame.Current.InvokeOnStartFrame(delegate
				{
					try
					{
						if (!ok)
						{
							Log.Warn("Main menu: can't use \"" + target + "\" as a host address");
						}
						else
						{
							Log.Info($"Main menu: joining {c.JoinAddress}:{c.Port}");
							if (GoLive(c))
							{
								ShowMultiplayer();
							}
							else
							{
								Restart("join", "--target", target);
							}
						}
					}
					catch (Exception e)
					{
						Log.Error("Main menu: joining", e);
					}
				});
			});
			thread.IsBackground = true;
			thread.Start();
		}
		else
		{
			Restart("join", "--target", text);
		}
	}

	/// <summary>
	/// Fills the join address and port (and password, from an invite) from what the player entered. For an invite with
	/// several addresses, the first that answers a status query is used, LAN addresses tried first (they answer when both PCs are on the same network).
	/// </summary>
	private static bool Resolve(string t, Config c)
	{
		Invite invite = Invite.Find(t);
		if (invite != null)
		{
			c.UseRelay = invite.Relay;
			c.Port = invite.Port;
			c.Password = invite.Password;
			string joinAddress = invite.Addresses[0];
			if (invite.Addresses.Count > 1)
			{
				foreach (string item in invite.Addresses.OrderBy((string x) => (!x.StartsWith("192.168.") && !x.StartsWith("10.") && !x.StartsWith("172.")) ? 1 : 0))
				{
					if (StatusServer.Query(item, invite.Port, 1500, out var _) != null)
					{
						joinAddress = item;
						break;
					}
				}
			}
			c.JoinAddress = joinAddress;
			c.RelayAddress = invite.Relay ? joinAddress : "";
			c.RelayPort = invite.Port;
			return true;
		}
		if (t.StartsWith("tabmp://", StringComparison.OrdinalIgnoreCase) || t == "")
		{
			return false;
		}
		int num = t.LastIndexOf(':');
		if (num > 0 && t.IndexOf(':') == num && int.TryParse(t.Substring(num + 1), out var result) && result > 0 && result < 65536)
		{
			c.Port = result;
			t = t.Substring(0, num);
		}
		if (c.UseRelay)
		{
			if (!RelayEndpoint.ValidAddress(t)) return false;
			c.RelayAddress = t;
			c.RelayPort = c.Port;
		}
		c.JoinAddress = t;
		return true;
	}

	/// <summary>
	/// Builds an invite link (public address plus up to two LAN addresses, port, password) on a background thread and
	/// copies it to the clipboard; the button text shows the outcome.
	/// </summary>
	private static void CopyInvite(DXButton b)
	{
		Config cfg = Session.Instance?.Cfg;
		if (cfg == null)
		{
			return;
		}
		Thread thread = new Thread((ThreadStart)delegate
		{
			Invite invite = new Invite
			{
				Port = cfg.Port,
				Password = (cfg.Password ?? ""),
				Host = (cfg.PlayerName ?? "")
			};
			if (cfg.UseRelay)
			{
				if (!RelayEndpoint.ValidHost(cfg.RelayAddress, cfg.RelayPort, cfg.RelayLinkPort)) return;
				invite.SetRelay(cfg.RelayAddress, cfg.RelayPort);
			}
			else
			{
				string text = PublicAddress();
				if (text != null) invite.Addresses.Add(text);
				invite.Addresses.AddRange(LanAddresses().Take(2));
			}
			string link = ((invite.Addresses.Count > 0) ? invite.ToLink() : null);
			bool done = false;
			if (link != null)
			{
				Thread thread2 = new Thread((ThreadStart)delegate
				{
					try
					{
						System.Windows.Forms.Clipboard.SetText(link);
						done = true;
					}
					catch
					{
					}
				});
				// The Windows clipboard needs an STA thread.
				thread2.SetApartmentState(ApartmentState.STA);
				thread2.Start();
				thread2.Join(2000);
			}
			Log.Info(done ? ("Main menu: invite link copied: " + link) : "Main menu: couldn't copy an invite link");
			DXGame.Current.InvokeOnStartFrame(delegate
			{
				try
				{
					SetText(b, done ? (UiText.Chinese ? "已复制邀请链接" : "Invite link copied") : (UiText.Chinese ? "无法生成邀请链接，请检查网络" : "No invite link (no network?)"));
				}
				catch
				{
				}
			});
		});
		thread.IsBackground = true;
		thread.Start();
	}

	/// <summary>Sets a button's text.</summary>
	private static void SetText(DXButton b, string text)
	{
		PropertyInfo property = b.GetType().GetProperty("Text", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
		if (property != null && property.CanWrite)
		{
			property.SetValue(b, text);
		}
	}

	/// <summary>This PC's public IPv4 address from the first of three "what is my IP" services that answers, or null.</summary>
	private static string PublicIp()
	{
		try
		{
			ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
		}
		catch
		{
		}
		string[] array = new string[3] { "https://api.ipify.org", "https://icanhazip.com", "https://checkip.amazonaws.com" };
		foreach (string requestUriString in array)
		{
			try
			{
				HttpWebRequest obj2 = (HttpWebRequest)WebRequest.Create(requestUriString);
				obj2.Timeout = 3000;
				obj2.ReadWriteTimeout = 3000;
				obj2.UserAgent = "TABMP";
				using WebResponse webResponse = obj2.GetResponse();
				using StreamReader streamReader = new StreamReader(webResponse.GetResponseStream());
				string text = streamReader.ReadToEnd().Trim();
				if (IPAddress.TryParse(text, out var address) && address.AddressFamily == AddressFamily.InterNetwork)
				{
					return text;
				}
			}
			catch
			{
			}
		}
		return null;
	}

	/// <summary>This PC's LAN IPv4 addresses (no loopback or link-local), 192.168.x first, then 10.x, then the rest.</summary>
	private static IEnumerable<string> LanAddresses()
	{
		try
		{
			return (from a in (from n in NetworkInterface.GetAllNetworkInterfaces()
					where n.OperationalStatus == OperationalStatus.Up && n.NetworkInterfaceType != NetworkInterfaceType.Loopback
					select n).SelectMany((NetworkInterface n) => n.GetIPProperties().UnicastAddresses)
				where a.Address.AddressFamily == AddressFamily.InterNetwork && !a.Address.ToString().StartsWith("169.254")
				select a.Address.ToString() into a
				orderby (!a.StartsWith("192.168.")) ? (a.StartsWith("10.") ? 1 : 2) : 0
				select a).Distinct().ToList();
		}
		catch
		{
			return new string[0];
		}
	}

	/// <summary>The player opened the survival window from the menu: a pending "host a new game" is dropped.</summary>
	private static void SurvivalButton_Prefix()
	{
		if (!_ourSurvivalCall)
		{
			_hostPending = false;
		}
	}

	/// <summary>
	/// The survival window is generating a map after "Host a new game": restarts as host with the chosen theme,
	/// duration, population and name instead (the host's game then makes the map).
	/// </summary>
	private static bool Generate_Prefix(object __0)
	{
		if (!_hostPending)
		{
			return true;
		}
		_hostPending = false;
		object p = __0;
		int num = Convert.ToInt32(V("ThemeType"));
		float num2 = Convert.ToSingle(V("FactorGameDuration"));
		float num3 = Convert.ToSingle(V("FactorZombiePopulation"));
		string text = (V("Name") as string) ?? "TABMP co-op";
		Log.Info($"Main menu: host a new game - theme {num}, duration {num2}, population {num3}, name \"{text}\"");
		Restart("host-new", "--theme", num.ToString(), "--duration", num2.ToString(CultureInfo.InvariantCulture), "--population", num3.ToString(CultureInfo.InvariantCulture), "--menu-name", text);
		return false;
		object V(string n)
		{
			return p.GetType().GetProperty(n, BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(p);
		}
	}

	/// <summary>The five newest saves (not the mod's own TABMP_ saves), each hosting that save.</summary>
	private static void ShowSaves()
	{
		List<DXButton> list = new List<DXButton>();
		try
		{
			string text = Session.SaveDir();
			if (!string.IsNullOrEmpty(text) && Directory.Exists(text))
			{
				foreach (FileInfo item in (from f in new DirectoryInfo(text).GetFiles("*.zxsav")
					where !f.Name.StartsWith("TABMP_", StringComparison.OrdinalIgnoreCase)
					orderby f.LastWriteTime descending
					select f).Take(5))
				{
					string name = Path.GetFileNameWithoutExtension(item.Name);
					string arg = ((name.Length > 18) ? (name.Substring(0, 17) + ".") : name);
					list.Add(Button(UiText.Chinese ? $"{arg}（{item.LastWriteTime:MM-dd}）" : $"{arg}  ({item.LastWriteTime:d MMM})", delegate
					{
						HostSave(name);
					}));
				}
			}
		}
		catch (Exception ex)
		{
			Log.Warn("Main menu: listing the saves failed: " + ex.Message);
		}
		if (list.Count == 0)
		{
			list.Add(Button((UiText.Chinese ? "（暂无存档）" : "(no saves yet)"), delegate
			{
			}));
		}
		list.Add(Button((UiText.Chinese ? "（返回）" : "(Back)"), ShowMultiplayer));
		ShowRows(list);
	}

	/// <summary>Opens the game's text input window for an invite link or address, pre-filled from the clipboard or the last join address.</summary>
	private static void Join()
	{
		string text2 = Clipboard();
		if (text2 == null || text2.IndexOf("tabmp://", StringComparison.OrdinalIgnoreCase) < 0)
		{
			text2 = LastJoinAddress();
		}
		MethodInfo methodInfo = G.M("Class58::smethod_7");
		object obj = Enum.Parse(methodInfo.GetParameters()[3].ParameterType, "AllCharactersExceptNewLines");
		Action<string> action = delegate(string text)
		{
			if (!string.IsNullOrWhiteSpace(text))
			{
				JoinTarget(text.Trim());
			}
		};
		Action action2 = delegate
		{
		};
		Func<string, bool> func = (string text) => !string.IsNullOrWhiteSpace(text);
		methodInfo.Invoke(null, new object[8]
		{
			(UiText.Chinese ? "加入房间" : "Join a game"),
			(UiText.Chinese ? "请粘贴邀请链接，或输入房主地址（IP 或 IP:端口）" : "Paste the host's invite link, or type its address (host or host:port)"),
			text2 ?? "",
			obj,
			400,
			action,
			action2,
			func
		});
	}

	/// <summary>The clipboard text (read on an STA thread, at most 1 s), or null if empty or over-long.</summary>
	private static string Clipboard()
	{
		string text = null;
		Thread thread = new Thread((ThreadStart)delegate
		{
			try
			{
				if (System.Windows.Forms.Clipboard.ContainsText())
				{
					text = System.Windows.Forms.Clipboard.GetText();
				}
			}
			catch
			{
			}
		});
		thread.SetApartmentState(ApartmentState.STA);
		thread.Start();
		thread.Join(1000);
		if (text == null || text.Length >= 2000)
		{
			return null;
		}
		return text.Trim();
	}

	/// <summary>The launcher's last join address (join= in TABMP_launcher.ini), or "".</summary>
	private static string LastJoinAddress()
	{
		try
		{
			if (_menuCfg != null && !string.IsNullOrEmpty(_menuCfg.MenuJoin))
			{
				var config = RoleConfig(host: false);
				if (config.UseRelay) return $"{config.JoinAddress}:{config.Port}";
			}
			string[] array = File.ReadAllLines(Path.Combine(Config.Current.ModDir, "TABMP_launcher.ini"));
			foreach (string text in array)
			{
				if (text.StartsWith("join=", StringComparison.OrdinalIgnoreCase))
				{
					return text.Substring(5).Trim();
				}
			}
		}
		catch
		{
		}
		return "";
	}

	/// <summary>Starts the launcher exe with <c>--from-menu &lt;action&gt;</c> and the given arguments, then exits this game.</summary>
	private static void Restart(string action, params string[] extra)
	{
		string text = TABMP.ModInfo.LauncherPath(Config.Current.ModDir);
		List<string> list = new List<string> { "--from-menu", action };
		// Keep one-run shortcut overrides if the in-game menu needs to restart the process.
		if (Config.Current.MemoryRepair) list.Add("--memory-repair");
		else if (Config.Current.RollingCheckpoints) list.Add("--rolling-checkpoints");
		else if (Config.Current.BackgroundCatchUp) list.Add("--background-catchup");
		list.AddRange(extra);
		string text2 = string.Join(" ", list.Select(Quote));
		Log.Info("Main menu: starting again - \"" + text + "\" " + text2);
		ShowNoticeSafe((action == "launcher") ? (UiText.Chinese ? "正在打开 TABMP 启动器…" : "Opening the TABMP launcher...") : (UiText.Chinese ? "正在重启游戏…" : "The game restarts..."));
		try
		{
			Process.Start(new ProcessStartInfo(text, text2)
			{
				UseShellExecute = false,
				WorkingDirectory = Config.Current.ModDir
			});
		}
		catch (Exception e)
		{
			Log.Error("Main menu: starting the launcher failed", e);
			return;
		}
		try
		{
			Diag.Shutdown("restarting from the main menu (" + action + ")");
		}
		catch
		{
		}
		Environment.Exit(0);
	}

	/// <summary>Quotes a command-line argument if it is empty or contains a space, quote or ampersand.</summary>
	private static string Quote(string s)
	{
		if (s.Length <= 0 || s.IndexOfAny(new char[3] { ' ', '"', '&' }) >= 0)
		{
			return "\"" + s.Replace("\"", "\\\"") + "\"";
		}
		return s;
	}

	/// <summary>Shows a notice if a session exists (ignores errors).</summary>
	private static void ShowNoticeSafe(string text)
	{
		try
		{
			Session.Instance?.ShowNotice(text, 5000);
		}
		catch
		{
		}
	}
}
