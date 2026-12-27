namespace TABMP.Launcher;

/// <summary>Captions and tooltips. The selected language belongs to this PC alone.</summary>
internal static class LauncherText
{
	public static string NewRelease(string version) => UiText.Chinese ? $"发现新版本 TABMP {version}" : $"TABMP {version} is available";

	public static string ModeName(RecoveryMode mode) => mode switch
	{
		RecoveryMode.Memory => UiText.Chinese ? "优先内存修复" : "Memory repair",
		RecoveryMode.Background => UiText.Chinese ? "后台追帧" : "Background catch-up",
		RecoveryMode.Checkpoints => UiText.Chinese ? "滚动检查点追帧" : "Rolling checkpoints",
		_ => UiText.Chinese ? "常规修复" : "Standard repair"
	};

	public static string ModeHint(RecoveryMode mode) => mode switch
	{
		RecoveryMode.Memory => UiText.Chinese
			? "3～8 人共享基地，全员选同一模式。单位失步时短暂停顿，修复失败再全员读档。"
			: "3–8 players, one colony. All select this mode. Pause for unit repairs before reloading.",
		RecoveryMode.Background => UiText.Chinese
			? "3～8 人共享基地，全员选同一模式。失步玩家单独读档追帧，其他人继续游戏。"
			: "3–8 players, one colony. All select this mode. One player reloads while others play.",
		RecoveryMode.Checkpoints => UiText.Chinese
			? "3～8 人共享基地，全员选同一模式。暂停时保存检查点，供失步玩家单独追帧。"
			: "3–8 players, one colony. All select this mode. Save checkpoints during pauses for catch-up.",
		_ => UiText.Chinese ? "尝试修复失步，必要时全员与房主重新同步。"
			: "Try to repair first. Resync with the host if necessary."
	};

	// Network routing
	public static string NetworkMode => UiText.Chinese ? "网络模式" : "Network mode";
	public static string DirectMode => UiText.Chinese ? "局域网 / 直连" : "Direct / LAN";
	public static string RelayMode => UiText.Chinese ? "中心服务器同步" : "Central server";
	public static string RelayAddress => UiText.Chinese ? "云服务器 NetBird IPv4" : "Server NetBird IPv4";
	public static string RelayPort => UiText.Chinese ? "队友端口" : "Player port";
	public static string LinkPort => UiText.Chinese ? "房主通道端口" : "Host link port";
	public static string LocalPort => UiText.Chinese ? "本机端口" : "Local port";
	public static string TestRelay => UiText.Chinese ? "测试服务器" : "Test server";
	public static string ServerFolder => UiText.Chinese ? "打开服务端目录" : "Open server folder";
	public static string RelayHint => UiText.Chinese
		? "开房时自动连接，断线自动重试。首次使用请先在云主机部署服务端。"
		: "Connects on hosting and retries automatically. Set up the Linux server first.";
	public static string RelayJoinHint => UiText.Chinese
		? "粘贴邀请链接，或填写云服务器的 NetBird 地址和队友端口。"
		: "Paste an invite or enter the server's NetBird IPv4 and player port.";
	public static string RelayInviteHint => UiText.Chinese
		? "链接包含云端地址、队友端口、房主名称和房间密码。请仅发给队友。"
		: "Share only with teammates. Includes server address, player port, host name and game password.";
	public static string RelayInvalid => UiText.Chinese
		? "请填写云服务器的 NetBird 内网 IPv4，例如 100.80.0.10。"
		: "Enter the server's private NetBird IPv4, e.g. 100.80.0.10.";
	public static string SamePorts => UiText.Chinese ? "队友端口和房主通道端口不能相同。" : "Player and host link ports must differ.";
	public static string MissingHelper => UiText.Chinese ? "缺少 relay\\tabmp-relay.exe，请完整解压 Mod 安装包。" : "Missing relay\\tabmp-relay.exe. Extract the entire mod zip.";
	public static string MissingServer => UiText.Chinese ? "请在完整安装包中查找 server\\TABMP-server.zip。" : "Look for server\\TABMP-server.zip in the full mod package.";
	public static string RelayBusy => UiText.Chinese ? "已有房主连接。请关闭旧助手或上一个房间。" : "Host slot busy. Close the old helper or previous room.";
	public static string ProbeError => UiText.Chinese
		? "未收到响应。请检查 NetBird、房主白名单、通道端口和服务端版本。"
		: "No reply. Check NetBird, host allowlist, link port and server version.";
	public static string RelayLobbyError => UiText.Chinese
		? "未找到房间。请确认房主已连接中心服务器、队友端口正确且你的 NetBird 地址在允许名单中。"
		: "No room. Check the host's relay connection, player port and your NetBird address on the allowlist.";
	public static string RelayPortMismatch(int port) => UiText.Chinese ? $"队友端口不匹配，请改为 {port}。" : $"Set the player port to {port} to match the server.";
	public static string RelayReady(long ms, bool sync) => UiText.Chinese
		? $"可用 · {(sync ? "已启用帧同步" : "仅转发指令")} · 探测耗时 {ms} ms"
		: $"Available · {(sync ? "frame sync enabled" : "forwarding only")} · probe {ms} ms";

	// Navigation and lobby
	public static string Play => UiText.Chinese ? "联机大厅" : "Play";
	public static string GameSetup => UiText.Chinese ? "开局设置" : "Game setup";
	public static string Options => UiText.Chinese ? "游戏选项" : "Game options";
	public static string Diagnostics => UiText.Chinese ? "诊断" : "Diagnostics";
	public static string About => UiText.Chinese ? "关于与安装" : "About / install";
	public static string InstallUpdate => UiText.Chinese ? "安装更新" : "Install update";
	public static string PlayHint => UiText.Chinese ? "创建合作房间，或加入好友的游戏。" : "Host a co-op game or join one.";
	public static string You => UiText.Chinese ? "我的信息" : "You";
	public static string PlayerName => UiText.Chinese ? "游戏昵称" : "In-game name";
	public static string Game => UiText.Chinese ? "游戏" : "Game";
	public static string Host => UiText.Chinese ? "我要开房" : "Host a game";
	public static string Join => UiText.Chinese ? "加入房间" : "Join a game";
	public static string CloudRoom => UiText.Chinese ? "云端房间" : "Cloud room";
	public static string CloudRoomHint => UiText.Chinese
		? "在云端开房，或用房间号和密码加入。也可使用席位包或 SSH。"
		: "Host a cloud game or join with a room number and password, a seat ZIP or SSH.";
	public static string MissingCloudRoom => UiText.Chinese
		? "缺少 CloudRoom\\JoinRoom.exe。请完整解压包含云端房间的 Mod 安装包。"
		: "Missing CloudRoom\\JoinRoom.exe. Extract the complete mod package with cloud room support.";
	public static string CloudRoomFailed => UiText.Chinese ? "无法打开云端房间。" : "Could not open the cloud room window.";
	public static string HostSettings => UiText.Chinese ? "房间设置" : "Host settings";
	public static string Players => UiText.Chinese ? "玩家人数" : "Players";
	public static string TwoPlayers => UiText.Chinese ? "2 人（推荐）" : "2 players (recommended)";
	public static string PlayersHint => UiText.Chinese
		? "普通大厅支持 2～8 人，3 人以上由房主转发指令，游戏速度取决于最慢的电脑。\n云端房间支持 1～6 人共享基地，由服务器运行游戏模拟。人数包含房主。"
		: "The regular lobby supports 2–8 players. With 3 or more, the host forwards orders and the slowest PC sets the pace.\nCloud rooms support 1–6 players including the host. The server runs one shared colony.";
	public static string Port => UiText.Chinese ? "端口" : "Port";
	public static string PortHint => UiText.Chinese
		? "其他玩家通过此 TCP 端口连接。需要在路由器上转发时，只需转发这一个端口。"
		: "The port the other players connect to - the only one to forward on your router (TCP).";
	public static string Connection => UiText.Chinese ? "输入延迟" : "Connection";
	public static string AutoDelay => UiText.Chinese ? "默认（双人自动）" : "Default (auto for 2)";
	public static string LanDelay => UiText.Chinese ? "局域网（100 毫秒）" : "LAN (100 ms input delay)";
	public static string InternetDelay => UiText.Chinese ? "互联网（200 毫秒）" : "Internet (200 ms)";
	public static string FarDelay => UiText.Chinese ? "远距离（300 毫秒）" : "Long distance (300 ms)";
	public static string DelayHint => UiText.Chinese
		? "普通大厅默认双人自动调整，3～8 人固定为 3 帧（约 100 毫秒）。\n云端房间默认尽快执行。增大延迟可以缓冲网络波动，也会让指令更晚执行。"
		: "In the regular lobby the default adjusts for two players and stays at 3 ticks (about 100 ms) for 3–8 players.\nCloud rooms execute orders as soon as possible by default. Extra delay can absorb network jitter but postpones orders.";
	public static string HostPassword => UiText.Chinese ? "房间密码（可留空）" : "Game password (optional)";
	public static string PasswordHint => UiText.Chinese
		? "普通大厅留空时，知道地址的 TABMP 玩家都可以加入。\n云端房间号邀请需要密码。留空时会自动生成，开房前可在房主窗口修改。"
		: "Leave this blank in the regular lobby to let anyone with TABMP and your address join.\nCloud room codes require a password. Leave this blank to generate one. You can change it before opening the room.";
	public static string Change => UiText.Chinese ? "更改…" : "Change...";
	public static string ChangeGameHint => UiText.Chinese
		? "在“开局设置”中选择地图与参数、指定存档，或选择进入游戏后手动开局。"
		: "Choose the map and settings, a save, or to start the game by hand (Game setup).";
	public static string YourAddress => UiText.Chinese ? "本机地址" : "Your address";
	public static string CopyInvite => UiText.Chinese ? "复制邀请链接" : "Copy invite link";
	public static string CopyInviteHint => UiText.Chinese
		? "邀请链接包含地址、端口和房间密码。好友可直接打开链接，或将它粘贴到“房主地址”中。\n拿到链接的人都能加入，请只分享给队友。"
		: "Copies an invite link with your addresses, the port and the game password. Your friend pastes it into the launcher's host address box (or clicks it) and everything is filled in. Whoever has the link can join.";
	public static string ExcludeLan => UiText.Chinese ? "排除局域网地址" : "Exclude LAN address";
	public static string ExcludeLanHint => UiText.Chinese
		? "勾选后，邀请链接只包含公网地址。同一局域网内的玩家需手动输入局域网地址。"
		: "The invite link then carries only your internet address, not your local (LAN) address. Players on your own network then need the LAN address typed in by hand.";
	public static string Internet => UiText.Chinese ? "公网" : "Internet:";
	public static string Finding => UiText.Chinese ? "正在查询…" : "finding out...";
	public static string Copy => UiText.Chinese ? "复制" : "Copy";
	public static string CopyPublicHint => UiText.Chinese
		? "复制公网地址，供外网玩家连接。请确保端口可访问，必要时设置 UPnP 或端口转发。"
		: "Copy the internet address. Players outside your home network use it (the port must be open: UPnP or forwarding).";
	public static string Lan => UiText.Chinese ? "局域网" : "LAN:";
	public static string NotFound => UiText.Chinese ? "未找到" : "none found";
	public static string AllAddresses => UiText.Chinese ? "本机的所有局域网地址\n" : "All local addresses: ";
	public static string CopyLanHint => UiText.Chinese
		? "复制局域网地址，供同一网络内的玩家连接。"
		: "Copy the local address. Players on the same network (home, LAN party) use it.";
	public static string Router => UiText.Chinese ? "路由器" : "Router";
	public static string OpenUpnp => UiText.Chinese ? "使用 UPnP 映射端口" : "Open the port with UPnP";
	public static string UpnpHint => UiText.Chinese
		? "开房时让路由器自动将端口转发到本机，游戏结束后移除映射。\n需要路由器启用 UPnP，游戏内会提示是否成功。"
		: "Open the port on the router automatically (UPnP): the router forwards the port to this PC while you host, and the forwarding is removed when the game ends. Needs UPnP turned on in the router; the game says whether it worked.";
	public static string TestUpnp => UiText.Chinese ? "测试 UPnP" : "Test UPnP";
	public static string TestUpnpHint => UiText.Chinese
		? "临时请求端口映射，显示结果后立即移除。详情见 logs\\TABMP_upnp_test.log。"
		: "Asks the router to forward the port to this PC right now, says whether it worked, and removes the forwarding again. Details in logs\\TABMP_upnp_test.log.";
	public static string Firewall => UiText.Chinese ? "Windows 防火墙" : "Windows firewall";
	public static string Checking => UiText.Chinese ? "正在检查…" : "Checking...";
	public static string AddRule => UiText.Chinese ? "添加规则" : "Add rule";
	public static string RemoveRule => UiText.Chinese ? "移除规则" : "Remove rule";
	public static string AddRuleHint => UiText.Chinese
		? "添加允许其他玩家连接此 TCP 端口的 Windows 防火墙规则。需要管理员权限。"
		: "Adds a Windows firewall rule that lets the other players connect to the port (TCP). Asks for admin rights.";
	public static string RemoveRuleHint => UiText.Chinese
		? "移除本启动器添加的防火墙规则。需要管理员权限。"
		: "Removes the firewall rule this launcher added. Asks for admin rights.";
	public static string WaitingAdmin => UiText.Chinese ? "正在等待管理员确认…" : "Waiting for the Windows admin prompt...";
	public static string RemovalFailed => UiText.Chinese ? "未能移除规则，请检查是否已允许管理员操作。" : "The rule wasn't removed (the admin prompt was declined?).";
	public static string PasteInvite => UiText.Chinese ? "粘贴邀请链接" : "Paste invite link";
	public static string PasteHint => UiText.Chinese
		? "从已复制的邀请链接中自动填写房主地址、端口和密码。"
		: "Fills in the host's address, port and game password from an invite link you copied.";
	public static string NoInvite => UiText.Chinese
		? "剪贴板中没有 TABMP 邀请链接，请复制房主发来的完整链接。"
		: "There's no TABMP invite link on the clipboard - copy the whole link the host sent you.";
	public static string HostAddress => UiText.Chinese ? "房主地址" : "Host address";
	public static string AddressHint => UiText.Chinese
		? "输入房主的 IP 地址，或直接粘贴房主的邀请链接。"
		: "The host's address - or paste the host's invite link here.";
	public static string CheckHost => UiText.Chinese ? "检查连接" : "Check host";
	public static string Password => UiText.Chinese ? "房间密码" : "Game password";
	public static string JoinPasswordHint => UiText.Chinese ? "如果房主设置了房间密码，请在这里填写。" : "The host's game password, if it set one.";
	public static string CheckHostHint => UiText.Chinese
		? "查询房间内的玩家，大厅也会每 3 秒自动刷新。"
		: "Asks the host's game who is connected (the lobby also refreshes every 3 seconds).";
	public static string Lobby => UiText.Chinese ? "房间信息" : "Lobby";
	public static string LobbyHint => UiText.Chinese
		? "请输入房主地址。房主启动游戏后，这里会显示房间信息。"
		: "Type the host's address - the lobby shows once the host's game is running.";
	public static string Display => UiText.Chinese ? "显示设置" : "Display";
	public static string Window => UiText.Chinese ? "窗口大小" : "Window";
	public static string GameDefault => UiText.Chinese ? "使用游戏设置" : "The game's own setting";
	public static string Window720 => UiText.Chinese ? "窗口 1280 × 720" : "Window 1280 x 720";
	public static string Window900 => UiText.Chinese ? "窗口 1600 × 900" : "Window 1600 x 900";
	public static string Window1080 => UiText.Chinese ? "窗口 1920 × 1080" : "Window 1920 x 1080";
	public static string Monitor => UiText.Chinese ? "显示器" : "Monitor";
	public static string PrimaryMonitor => UiText.Chinese ? "0 为主屏" : "0 = the main monitor";
	public static string LaunchHost => UiText.Chinese ? "创建房间" : "HOST GAME";
	public static string LaunchJoin => UiText.Chinese ? "加入房间" : "JOIN GAME";
	public static string LaunchMenu => UiText.Chinese ? "启动游戏主菜单" : "Start game (in-game menu)";
	public static string LaunchMenuHint => UiText.Chinese
		? "启动《亿万僵尸》后，进入“新游戏 → 多人游戏”。\n可创建房间、读取存档或加入好友的游戏。单人游戏保持原样。"
		: "Starts They Are Billions with the mod's Multiplayer menu (New Game > Multiplayer):\nhost a new or saved game, or join one, from inside the game. Single-player games stay the normal game.";
	public static string NoPublicIp => UiText.Chinese ? "获取失败，请检查网络" : "couldn't find out (no internet connection?)";
	public static string NeedHost => UiText.Chinese ? "请先输入房主地址。" : "Type the host's address first.";
	public static string PasswordProtected => UiText.Chinese ? "\n此房间需要密码。" : "\nThis game has a password.";
	public static string PickFolder => UiText.Chinese ? "\n\n请在“关于与安装”中选择游戏目录。" : "\n\nPick the game folder on the About / install page.";
	public static string FolderTitle => UiText.Chinese ? "TABMP - 游戏目录" : "TABMP - game folder";
	public static string NeedSave => UiText.Chinese ? "请先在“开局设置”中选择要加载的存档。" : "Pick the save to load first (Game setup).";
	public static string NoPublicInvite => UiText.Chinese
		? "尚未获取公网地址，可能仍在查询或当前网络不可用。邀请局域网玩家时，请取消勾选“排除局域网地址”。"
		: "No internet address to put in the invite yet (it's still being found, or there's no internet connection). Untick \"Exclude LAN address\" to invite players on your own network.";
	public static string NoAddress => UiText.Chinese ? "未找到可用于邀请的地址，请检查网络。" : "No address to put in the invite (no network?).";
	public static string Copied => UiText.Chinese ? "已复制" : "Copied";
	public static string CheckingUpdates => UiText.Chinese ? "正在查询 GitHub…" : "Asking GitHub...";
	public static string UpdateTitle => UiText.Chinese ? "TABMP - 更新" : "TABMP - update";
	public static string MissingChecksum => UiText.Chinese
		? "该版本没有发布校验值，无法核对下载文件。仍要安装吗？"
		: "This release publishes no checksum, so the download can't be checked. Install it anyway?";
	public static string Testing => UiText.Chinese ? "正在测试…" : "Testing...";
	public static string UpnpTitle => UiText.Chinese ? "TABMP - UPnP 测试" : "TABMP - UPnP test";
	public static string OK => UiText.Chinese ? "确定" : "OK";
	public static string Cancel => UiText.Chinese ? "取消" : "Cancel";

	// Game setup
	public static string MapSettings => UiText.Chinese ? "地图设置" : "Map settings";
	public static string NewSurvival => UiText.Chinese ? "新建生存游戏" : "New survival game";
	public static string LoadSave => UiText.Chinese ? "读取存档" : "Load a save";
	public static string ManualStart => UiText.Chinese ? "在游戏内选择" : "Choose in game";
	public static string NewHint => UiText.Chinese
		? "启动游戏后，自动按这些设置创建新的生存地图。"
		: "The game creates a new survival map with these settings by itself, as soon as it has started.";
	public static string LoadHint => UiText.Chinese ? "启动游戏后，自动加载选中的存档。" : "The game loads this save by itself, as soon as it has started.";
	public static string ManualHint => UiText.Chinese
		? "进入游戏后，在“新游戏 → 多人游戏”中选择地图或用存档开房。"
		: "Start the game yourself in the game's menu: New Game > Multiplayer (choose the map, or host a saved game).";
	public static string GameName => UiText.Chinese ? "游戏名称（存档名）" : "Game name (the save's name)";
	public static string Map => UiText.Chinese ? "地图" : "Map";
	public static string Duration => UiText.Chinese ? "生存天数" : "Duration";
	public static string Population => UiText.Chinese ? "感染者数量" : "Infected population";
	public static string Seed => UiText.Chinese ? "地图种子" : "Seed";
	public static string RandomSeed => UiText.Chinese ? "随机种子（生成新地图）" : "Random seed (a new map)";
	public static string SeedHint => UiText.Chinese
		? "请输入整数，可以是负数。相同的种子、地图、生存天数和感染者数量会生成相同的地图。"
		: "A whole number (it can be negative). The same seed, map, duration and infected population make the same map.";
	public static string MapSizeZombies => UiText.Chinese ? "地图大小与感染者" : "Map size and zombies";
	public static string MapSize => UiText.Chinese ? "地图面积" : "Map size (area)";
	public static string SizeHint => UiText.Chinese
		? "新地图面积可设为标准生存地图的 1～2 倍，每次调整 0.25 倍。\n下方可以调整大地图上感染者的数量和种类。"
		: "How much land the new map has, from x1 (the normal survival map) to x2 its area, in steps of x0.25.\nHow many zombies a larger map gets, and of which types, is set below.";
	public static string Spread => UiText.Chinese ? "大地图感染者分布" : "Zombies on larger maps";
	public static string SparseFar => UiText.Chinese ? "基地附近正常，远处稀疏" : "Normal near colony, fewer far";
	public static string NormalTotal => UiText.Chinese ? "总量不变，均匀分布" : "Normal total, spread evenly";
	public static string NormalDensity => UiText.Chinese ? "各处密度不变" : "Normal density everywhere";
	public static string SpreadHint => UiText.Chinese
		? "仅影响扩大后的地图，标准地图沿用原版设置。\n基地附近正常，远处稀疏　标准地图范围内密度不变，外围逐渐变稀。面积翻倍时总量约为原来的 1.4 倍。\n总量不变，均匀分布　将原有数量的感染者分散到更大的区域。\n各处密度不变　沿用原版规则，面积翻倍时数量约翻倍。"
		: "How many zombies a map larger than x1 starts with (x1 is always the game's own).\nNormal near colony, fewer far: the normal density within a normal map's reach of the colony, thinning further out (x2: about 1.4x a normal map's zombies).\nNormal total, spread evenly: as many zombies as a normal map, spread thinner over the whole map.\nNormal density everywhere: the game's own behaviour (x2: about twice the zombies).";
	public static string ZombieTypes => UiText.Chinese ? "感染者种类分布" : "Zombie types";
	public static string ScaledDistances => UiText.Chinese ? "随地图大小调整" : "Stretched with map size";
	public static string NormalDistances => UiText.Chinese ? "使用原版距离" : "Normal distances";
	public static string TypesHint => UiText.Chinese
		? "影响中、高强度感染者距基地的初始距离。\n随地图大小调整　地图越大，距离越远，各类感染者的比例接近标准地图。远处稀疏时按感染者数量调整。\n使用原版距离　距离保持不变，大地图的外围会有更多强力感染者。"
		: "Where the stronger zombies start. The game puts medium, strong and powerful zombies beyond set distances from the colony.\nStretched with map size: those distances grow with the map, so the mix of zombie types is the same as on a normal map (with \"fewer far\" they grow with the number of zombies instead, as most of them stay near the colony).\nNormal distances: the game's own distances - most of a large map is then strong and powerful zombies.";
	public static string Extras => UiText.Chinese ? "末日村庄、巨人和变异者" : "Villages, giants, mutants";
	public static string MoreExtras => UiText.Chinese ? "随地图增大而增加" : "More on larger maps";
	public static string NormalExtras => UiText.Chinese ? "保持原有数量" : "Normal numbers";
	public static string ExtrasHint => UiText.Chinese
		? "影响末日村庄、巨人、变异者和渡鸦。\n随地图增大而增加　数量随面积变化，面积翻倍时数量约翻倍。\n保持原有数量　将原有数量分散到更大的地图上。"
		: "Doom villages, giants, mutants and ravens.\nMore on larger maps: their numbers grow with the map's area (x2: about twice as many).\nNormal numbers: the game's own numbers, spread over the larger map.";
	public static string MultiColony => UiText.Chinese ? "多基地模式" : "Multi-colony";
	public static string SeparateColonies => UiText.Chinese ? "各自拥有独立基地（取消勾选即共享一个基地）" : "Multi-colony: each player has their own colony";
	public static string ColoniesHint => UiText.Chinese
		? "勾选后，玩家在地图两侧分别拥有自己的指挥中心、初始单位、资源、科技和市长。\n指挥中心被攻陷的基地将被淘汰，玩家可以继续观战。所有基地沦陷后游戏失败。\n取消勾选后，全员共同建设和指挥同一个基地。"
		: "On: each player has their own command center, starting units, resources, research and mayors, on opposite sides of the map.\nA colony whose command center is overrun is out (its player can keep watching); the game is lost when every colony has fallen.\nOff: the game's own - one colony that every player builds and commands together.";
	public static string Colonies => UiText.Chinese ? "基地数量" : "Colonies";
	public static string ColonyCountHint => UiText.Chinese ? "地图上的基地数量，目前仅支持 2 个。" : "How many colonies the map has (2 for now).";
	public static string BetweenColonies => UiText.Chinese ? "基地之间的感染者" : "Zombies between the colonies";
	public static string None => UiText.Chinese ? "无" : "None";
	public static string Half => UiText.Chinese ? "一半" : "Half";
	public static string Normal => UiText.Chinese ? "标准" : "Normal";
	public static string OneAndHalf => UiText.Chinese ? "1.5 倍" : "1.5x";
	public static string Double => UiText.Chinese ? "两倍" : "Double";
	public static string Triple => UiText.Chinese ? "三倍" : "Triple";
	public static string BandHint => UiText.Chinese
		? "设置两个基地之间额外感染者带的密度倍数。\n选择“无”时，只保留地图原有的感染者。"
		: "The band of zombies on the line half-way between the colonies, at this many times its normal density.\nNone: no band - the colonies are only kept apart by the map's own zombies.";
	public static string EvenStarts => UiText.Chinese ? "均衡开局资源" : "Even starts";
	public static string EvenStartsHint => UiText.Chinese
		? "每个指挥中心周围都保留一片空地，附近的森林、石材和铁矿补足到游戏保底数量。"
		: "Every colony starts the same: a clearing around its command center, and forest, stone and iron nearby\ntopped up to the game's own guarantees.";
	public static string ColonyExtras => UiText.Chinese ? "生成末日村庄、巨人和变异者" : "Villages, giants and mutants";
	public static string ColonyExtrasHint => UiText.Chinese
		? "勾选后，按游戏规则生成末日村庄、巨人、变异者和渡鸦，在大地图上按比例增加并避开基地。\n取消勾选后不生成这些目标。"
		: "On: doom villages, giants, mutants and ravens as the game makes them (scaled on larger maps), kept away from the colonies.\nOff: none.";
	public static string Refresh => UiText.Chinese ? "刷新" : "Refresh";
	public static string ManualHelp => UiText.Chinese
		? "游戏启动后，你可以在菜单中新建游戏或读取存档，其他玩家会在开局时加入。"
		: "When the game has started, start a new game or load a save in its menu, as usual. The other players join it at the start.";
	public static string RecentMaps => UiText.Chinese ? "最近游玩与收藏的地图" : "Recent and favourite maps";
	public static string ReuseMap => UiText.Chinese ? "下局使用此地图" : "Use for my next game";
	public static string Favourite => UiText.Chinese ? "收藏" : "Favourite";
	public static string Rename => UiText.Chinese ? "重命名…" : "Rename...";
	public static string CopySeed => UiText.Chinese ? "复制种子" : "Copy seed";
	public static string Remove => UiText.Chinese ? "移除" : "Remove";
	public static string ReuseHint => UiText.Chinese
		? "下次开房时，按这张地图的种子、地形、生存天数和感染者数量创建新游戏。"
		: "Sets up a new survival game with this map (its seed, map, duration and infected population) for when you host.";
	public static string FavouriteHint => UiText.Chinese
		? "已收藏的地图会一直保留，其余只保留最近 10 局。"
		: "Favourites stay in the list; of the others only the last 10 games are kept.";
	public static string RenameHint => UiText.Chinese ? "自定义此地图的名称。" : "Give this map a name of your own.";
	public static string CopySeedHint => UiText.Chinese ? "复制地图种子，方便分享给好友。" : "Copy the seed, e.g. to send it to a friend.";
	public static string RenameMap => UiText.Chinese ? "重命名地图" : "Name this map";
	public static string MapNameHint => UiText.Chinese ? "输入地图名称，留空则沿用游戏名称。" : "A name for this map (leave it empty for the game's name):";
	public static string Locked => UiText.Chinese ? "（未解锁）" : "  (locked)";
	public static string NormalSize => UiText.Chinese ? "  ·  标准" : "  -  normal";
	public static string UnknownUnlocks => UiText.Chinese
		? "首次运行游戏后，这里会显示账号已解锁的地图。未解锁的地图暂时无法开局。"
		: "Which maps your account has unlocked shows here once the game has run (a locked map isn't started).";
	public static string LockedHint => UiText.Chinese
		? "此账号尚未解锁该地图，无法开局。请先在游戏中达到解锁所需的分数倍率。"
		: "This map is still locked on your account (the game unlocks it with a high enough score factor) - the game won't start it.";
	public static string EmptyHistory => UiText.Chinese
		? "暂无地图。参加过的联机游戏都会记录在这里，包括你加入的房间。"
		: "No maps yet: every co-op game you play (host or not) is added here.";
	public static string NeedMap => UiText.Chinese ? "请先从列表中选择一张地图。" : "Pick a map in the list first.";

	// Options, diagnostics and installation
	public static string LocalOptions => UiText.Chinese ? "这些选项只影响你自己的电脑。" : "Every player sets their own.";
	public static string Indicators => UiText.Chinese ? "联机提示" : "Indicators";
	public static string MoveMarkers => UiText.Chinese
		? "用队友的颜色显示其移动和攻击指令"
		: "Show the other players' move and attack orders (a marker in their colour)";
	public static string BuildMarkers => UiText.Chinese
		? "标出队友放置建筑的位置"
		: "Show where the other players place buildings (a marker around the site)";
	public static string Ghosts => UiText.Chinese ? "显示队友正在选址的建筑预览" : "Show the other players' building ghosts while they place buildings";
	public static string GhostHint => UiText.Chinese
		? "队友拖动待建建筑时，显示与自己建造时相同的预览格。绿色表示可放置，红色表示有阻挡。"
		: "While another player has a building on their cursor, you see the game's green placement cells where\nthey're about to put it (red where a cell is blocked), the same as your own.";
	public static string Pings => UiText.Chinese ? "显示自己和队友的地图标记" : "Show pings (yours and the other players')";
	public static string PingSound => UiText.Chinese ? "标记提示音" : "Ping sound";
	public static string PingDuration => UiText.Chinese ? "标记持续时间" : "Ping duration";
	public static string Seconds => UiText.Chinese ? "秒" : "seconds";
	public static string ShowInfo => UiText.Chinese
		? "开局时在左上角显示 TABMP 状态（模拟帧、连接和同步情况）"
		: "Show the TABMP info text when the game starts (top left: tick, connection, sync)";
	public static string InfoHint => UiText.Chinese
		? "游戏中按 Ctrl + Shift + I 可以显示或隐藏左上角的状态信息。"
		: "The small status text in the top left corner of the game. Ctrl + Shift + I shows or hides it during the game.";
	public static string Performance => UiText.Chinese ? "性能" : "Performance";
	public static string Threads => UiText.Chinese ? "模拟线程数" : "Simulation threads";
	public static string ThreadsNote => UiText.Chinese ? "自动档显示本机值。云端按配额分配，最多 4 个。" : "Auto shows local threads. Cloud uses up to 4.";
	public static string Controls => UiText.Chinese ? "联机快捷键" : "Controls (co-op)";
	public static string PingKey => UiText.Chinese ? "Shift + 鼠标中键" : "Shift + middle mouse button";
	public static string PingAction => UiText.Chinese ? "在地图或小地图上为全员添加标记。" : "Ping the map (or the minimap) for everyone.";
	public static string JumpAction => UiText.Chinese ? "跳到最新标记，再按一次查看上一个。" : "Look at the latest ping (again: the one before).";
	public static string ListKey => UiText.Chinese ? "按住反引号（数字 1 左侧）" : "Hold ` (left of 1)";
	public static string ListAction => UiText.Chinese ? "查看玩家颜色、连接和同步情况。" : "Show the player list: colours, connection, sync.";
	public static string Space => UiText.Chinese ? "空格" : "Space";
	public static string PauseAction => UiText.Chinese ? "暂停或继续所有人的游戏。" : "Pause or unpause the game for everyone.";
	public static string ResyncAction => UiText.Chinese ? "请求重新同步，将房主当前进度发给全员。" : "Resync: the host's game is sent to everyone again.";
	public static string StartAction => UiText.Chinese
		? "3 人及以上房间中，房主可让已连接的玩家先开局。"
		: "Host, 3+ players: start with the players connected so far.";
	public static string ToggleAction => UiText.Chinese ? "显示或隐藏左上角的 TABMP 状态。" : "Show or hide the TABMP info text (top left).";
	public static string MayorKey => UiText.Chinese ? "市长选举" : "Mayor window";
	public static string MayorAction => UiText.Chinese
		? "每人一票，得票最多者当选，平票时随机决定。"
		: "Every player votes; the most votes wins, and a tie is a coin flip.";
	public static string RecordingTitle => UiText.Chinese ? "录制与回放" : "Record and replay";
	public static string RecordSolo => UiText.Chinese ? "录制单人游戏" : "Record a solo game";
	public static string RecordHint => UiText.Chinese
		? "启动单人游戏并记录全部指令，以便回放和检查失步。"
		: "Starts a single-player game that records every command, so it can be replayed and checked for desyncs later.";
	public static string FieldDump => UiText.Chinese ? "详细导出字段（较慢）" : "Detailed field dump (slower)";
	public static string DumpHint => UiText.Chinese
		? "频繁写入完整游戏状态，便于定位具体差异，但会降低游戏速度。"
		: "Also writes the whole game state often - finds the exact difference, but the game runs slower.";
	public static string Recording => UiText.Chinese ? "录像" : "Recording";
	public static string RecordingHint => UiText.Chinese ? "选择右侧工具要使用的录像。" : "Which recording the buttons on the right use.";
	public static string Compare => UiText.Chinese ? "回放并比对" : "Replay and compare";
	public static string ProfileTwice => UiText.Chinese ? "性能分析（回放两次）" : "Profile (2 replays)";
	public static string FindDiff => UiText.Chinese ? "查找首次差异" : "Find the first difference";
	public static string CompareHint => UiText.Chinese
		? "自动回放选中的录像，检查模拟结果是否完全一致。"
		: "Replays the recording without you playing and checks that it comes out exactly the same (no desync).";
	public static string ProfileHint => UiText.Chinese
		? "分别启用和关闭快速路径，回放两次，记录游戏各部分的耗时。"
		: "Replays the recording twice (fast paths on and off) and writes how long each part of the game takes.";
	public static string DiffHint => UiText.Chinese
		? "如果回放结果不同，逐步提高记录精度并反复回放，找出首次出现差异的模拟帧和数值。"
		: "If a replay differs, replays again with more and more detail to find the first tick and value that differ.";
	public static string Profile => UiText.Chinese ? "性能分析" : "Profile";
	public static string Hunt => UiText.Chinese ? "追查差异" : "Hunt";
	public static string CoopDiagnostics => UiText.Chinese ? "联机诊断" : "Co-op diagnostics";
	public static string FullLogging => UiText.Chinese
		? "记录完整的联机诊断日志（会降低游戏速度，建议只在复现问题时开启）"
		: "Full diagnostic logging in co-op games (slower - turn on to reproduce a bug)";
	public static string QuickStart => UiText.Chinese ? "快速开局" : "Quick start";
	public static string QuickNoResearch => UiText.Chinese ? "快速开局（不解锁科技）" : "Quick start without research";
	public static string QuickNoResearchHint => UiText.Chinese
		? "用于测试研究功能。初始金币 20000，其他资源各 999，建造和研究速度为 5 倍，尸潮提前。\n所有科技仍需研究。"
		: "For testing research: like the quick start (20000 gold, 999 of everything else, building and research 5x faster,\nearly waves), but no technologies are researched.";
	public static string TestKeys => UiText.Chinese
		? "测试快捷键（Ctrl+Shift+F11 获胜，F12 失败，D / G / O 模拟失步）"
		: "Test keys: Ctrl+Shift+F11 win, F12 lose, D / G / O force a desync";
	public static string LoggingHint => UiText.Chinese
		? "联机时记录每一帧各玩家执行的指令，有助于分析问题。"
		: "Writes detailed logs in co-op games (what each player ran, every tick). Makes bug reports far more useful.";
	public static string QuickHint => UiText.Chinese
		? "测试用。你创建的房间和单人录像以 20000 金币、其他资源各 999 和全部科技开局，尸潮提前。"
		: "For testing: co-op games you host and solo recordings start with 20000 gold,\nall technologies, 999 of everything else and early waves.";
	public static string TestKeysHint => UiText.Chinese
		? "仅建议在测试存档使用，房主和加入的玩家都能触发。\nCtrl+Shift+F11 立即获胜，Ctrl+Shift+F12 立即失败。\nCtrl+Shift+D 移动一只感染者，Ctrl+Shift+G 增加 10 单位木材，Ctrl+Shift+O 命令一个单位移动。\n后三项只在本机生效，会主动制造失步，用于测试修复和重同步。\n开启后，开房或录制新游戏时也会运行地图测试，结果见录像目录的 map-test.txt。"
		: "For testing, during a co-op game:\nCtrl+Shift+F11 / F12 end the game at once (the win and loss screens).\nCtrl+Shift+D moves a zombie, Ctrl+Shift+G adds 10 wood, Ctrl+Shift+O gives one of your units\na move order - each on this PC only:\nthe two games go out of step, to test the desync report and the resync.\nWorks on the host's and the joining player's PC.\nAlso runs the map test at every new game you host or record (map-test.txt in its recording folder).";
	public static string BugReport => UiText.Chinese ? "问题报告" : "Bug report";
	public static string Logs => UiText.Chinese ? "选择日志" : "Logs to send";
	public static string LogsHint => UiText.Chinese
		? "每局联机的日志独立保存在 logs\\<地图>_<时间>，游戏中各玩家会互相发送日志。\n请选择发生问题的那一局。最多保留最近 10 局。“本机最新日志”仅包含这台电脑的最新日志。"
		: "Each co-op game keeps its logs in a folder of its own (logs\\<map>_<date>), with every player's logs\nin it: the players' games send their logs to each other while they play. Pick the game the bug happened in.\nThe newest 10 games are kept. \"The latest logs\" is the logs folder itself (this PC's latest logs only).";
	public static string CreateReport => UiText.Chinese ? "生成问题报告" : "Create bug report";
	public static string CreateHint => UiText.Chinese
		? "将选中的日志和录像中的文本文件打包成 ZIP，保存到桌面。"
		: "Zips the chosen logs (and the recordings' text files) into one file on your desktop.";
	public static string OpenLogs => UiText.Chinese ? "打开日志目录" : "Open logs folder";
	public static string OpenLogsHint => UiText.Chinese
		? "打开存放启动器和游戏日志、报告的文件夹。"
		: "Opens the logs folder: every log and report the launcher and the game write.";
	public static string Anonymize => UiText.Chinese ? "日志匿名化" : "Anonymize logs";
	public static string PrivacyHint => UiText.Chinese
		? "启用后，报告内的日志和文本会隐藏 Windows 用户名、计算机名、用户目录和公网 IP。\n局域网地址和游戏昵称将保留，方便排查连接问题。录像和存档会原样复制，本机文件不会修改。\n其他玩家发来的日志已在对方电脑上匿名化。关闭后，报告会保留日志原文。"
		: "On: in the logs and text files copied into the zip, your Windows user name, your PC's name and your\nuser folder's path (C:\\Users\\...) become <user> / <pc>, and internet (public) IP addresses become x.x.x.x.\nLAN addresses (192.168..., 10...) and your player name are kept - they help find connection problems.\nRecordings and saves are copied unchanged. The files on your PC aren't changed.\nThe other players' logs were anonymized by their games before they were sent.\nOff: the report has the logs exactly as written.";
	public static string IncludeRuns => UiText.Chinese ? "包含录像（较大）" : "Include recordings (large)";
	public static string IncludeRunsHint => UiText.Chinese
		? "仅在需要时勾选。将回放和存档加入压缩包，通常会超出 GitHub 的大小限制。\n生成报告后自动取消勾选。分享前请检查压缩包。"
		: "Only when asked: adds the game's recordings (replays, saves) to the zip. They are usually too large for GitHub,\nso upload the zip where you were told to. Turns itself off again after the report is made.";
	public static string ReportHelp => UiText.Chinese
		? "报告会保存为桌面上的 ZIP 文件，内含所选对局中你和队友的日志。"
		: "The bug report is a zip on your desktop with the chosen game's logs - yours and the other players'.";
	public static string ReportPrivacy => UiText.Chinese
		? "反馈问题时请注明实验版版本号和具体经过。分享前请检查压缩包内容。"
		: "When reporting a problem with this fork, include the build number and what happened. Review the zip before sharing it.";
	public static string RepoHint => UiText.Chinese ? "在浏览器中打开此分支的 GitHub 仓库。" : "Opens this fork on GitHub in your browser.";
	public static string RunsFolder => UiText.Chinese ? "录像目录…" : "Runs folder: ...";
	public static string KeepNewest => UiText.Chinese ? "保留最近" : "Keep the newest";
	public static string KeepHint => UiText.Chinese
		? "手动或自动清理时保留的最新录像数量。"
		: "How many recordings \"Delete older\" and the automatic clean-up keep.";
	public static string DeleteOlder => UiText.Chinese ? "删除旧录像" : "Delete older";
	public static string DeleteHint => UiText.Chinese
		? "删除录像目录中超出保留数量的旧录像。"
		: "Deletes every recording in the runs folder except the newest ones.";
	public static string OpenFolder => UiText.Chinese ? "打开目录" : "Open folder";
	public static string OpenHint => UiText.Chinese
		? "在文件资源管理器中打开 Mod 目录，可查看设置、日志和录像。"
		: "Opens the mod's folder (settings, the logs folder and the runs folder) in Explorer.";
	public static string AutoClean => UiText.Chinese ? "启动器打开时自动清理旧录像" : "Delete older recordings automatically when the launcher starts";
	public static string AutoCleanHint => UiText.Chinese
		? "每次打开启动器时只保留最近的录像。发生过失步的录像会额外保留最近 10 份，以便排查原因。"
		: "Keeps the runs folder small: on every launcher start, only the newest recordings are kept.\nRecordings of games that had a desync are always kept (the newest 10 of them): they're what's needed to find the desync's cause.";
	public static string LatestRecording => UiText.Chinese ? "最新录像" : "The latest recording";
	public static string Measuring => UiText.Chinese ? "正在统计录像大小…" : "Runs folder: measuring...";
	public static string NoResult => UiText.Chinese ? "（没有生成结果文件）" : "(no result file)";
	public static string YouSuffix => UiText.Chinese ? "（本机）" : " (you)";
	public static string LatestLogs => UiText.Chinese ? "本机最新日志" : "The latest logs";
	public static string CreatingReport => UiText.Chinese ? "正在生成问题报告…" : "Creating the bug report...";
	public static string ReportFailed => UiText.Chinese ? "生成报告失败，原因是" : "The bug report failed: ";
	public static string GameFolder => UiText.Chinese ? "游戏目录" : "Game folder";
	public static string AutoFind => UiText.Chinese ? "自动查找" : "Find automatically";
	public static string FolderHint => UiText.Chinese
		? "选择《亿万僵尸》的安装目录，其中应有 TheyAreBillions.exe。Mod 可以放在其他目录。"
		: "Pick the folder They Are Billions is installed in (the one with TheyAreBillions.exe). The TABMP files can stay anywhere.";
	public static string AutoFindHint => UiText.Chinese
		? "检查启动器上级目录、GOG 和 Steam 安装记录、Windows 已安装程序及常用安装路径。"
		: "Looks for the game: the folders above the launcher, GOG's and Steam's install entries, Windows' installed programs and the usual folders.";
	public static string BrowseFolder => UiText.Chinese
		? "请选择包含 TheyAreBillions.exe 的《亿万僵尸》安装目录"
		: "Pick the They Are Billions folder (the one with TheyAreBillions.exe)";
	public static string Looking => UiText.Chinese ? "正在查找…" : "Looking...";
	public static string NotLocated => UiText.Chinese ? "未找到游戏，请点击“更改…”手动选择目录。" : "Not found - use Change... to pick the folder.";
	public static string Located => UiText.Chinese ? "找到以下目录\n" : "Found:\n";
	public static string OnlyFolder => UiText.Chinese ? "只找到这一个游戏目录。" : "This is the only game folder found.";
	public static string InstallCheck => UiText.Chinese ? "安装检查" : "Install check";
	public static string GameVersion => UiText.Chinese ? "游戏版本" : "Game version";
	public static string NoGameExe => UiText.Chinese ? "找不到 TheyAreBillions.exe" : "TheyAreBillions.exe not found";
	public static string Fingerprint => UiText.Chinese ? "游戏指纹" : "Game fingerprint";
	public static string FingerprintHint => UiText.Chinese ? "…（请与队友核对）" : "...  (must match the other players')";
	public static string ModFolder => UiText.Chinese ? "Mod 目录" : "TABMP folder";
	public static string Updates => UiText.Chinese ? "更新" : "Updates";
	public static string CheckAtStartup => UiText.Chinese ? "启动时检查 TABMP 新版本" : "Check for a new TABMP version when the launcher starts";
	public static string CheckNow => UiText.Chinese ? "立即检查" : "Check now";
}
