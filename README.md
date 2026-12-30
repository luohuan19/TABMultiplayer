# They Are Billions Unofficial Multiplayer Mod (TABMP)

**[下载云端房间 v4.4.11j 正式版](https://github.com/luohuan19/TABMultiplayer/releases/tag/cloud-v4.4.11j)** · [玩家指南](docs/cloud-v4.zh-CN.md) · [已有 Wine 节点升级](tools/EngineProbe/README.zh-CN.md#已有-wine-节点的升级)

云端支持 GOG 64 位 1.1.4、1～6 人共享基地。玩家下载 Windows 包，解压到新目录。公开包不预设游戏服务器。要用房间号，先将管理员提供的 `RoomServer.txt` 放进 `CloudRoom` 文件夹，再打开根目录的启动器。开房仍需节点的 SSH 权限，队友只需房间号和密码。

**新版「云端房间」已整合进主启动器。** 房主可在「房主管理」里开房、进入游戏和管理存档。开启房间号邀请后，人齐自动开始，也可以由已入场的房主提前开始。开局后，队友凭房间号和密码加入空位，其他玩家可以继续游戏。已开局的旧房间请用原包重返。

In Cloud Room v4.4.11, one game server runs the simulation for a shared colony. Each desktop runs the game's interface and
renders the incoming state. The host can start from a local save and download a new copy while play continues.
With invitations enabled, the host can start early and teammates can join vacant seats during play. Use the same build on all PCs.
See the [cloud build instructions](#云端房间整合包--cloud-room-build).

v4.4.11 在四核自动档均分状态校验工作，并减少寻路队列重复读取分数的次数。保留每帧校验和原有寻路顺序。

v4.4.10 调整了四核服务器在尸潮期间的区块分配和单位更新。房主选「自动」即可。关房后可以查到整局最慢的连续 20、100、300 帧和低于 20 TPS 的窗口数。详见[五席回放与实战统计](docs/cloud-v4-validation.zh-CN.md)。

v4.4.9 开始同步原版尸潮的预警、战斗和结束音乐。每台电脑用本机游戏播放，并按自己的镜头调整环境声。请保留完整游戏目录，升级前先用旧包保存并结束旧房。[音量设置和重连说明](docs/cloud-v4.zh-CN.md#音乐和环境声)

v4.4.8 让四核服务器在尸潮期间同时试算最多四条独立路线。长队列先筛掉预计能命中缓存的候选，再分配计算任务。房主选「自动」即可。参见[同一存档的五席回放对照](docs/cloud-v4-validation.zh-CN.md)。

v4.4.7 在四核「自动」档合并同批重复寻路，利用采集画面的等待时间编码世界变化，并省去云端重复绘制的受击和死亡特效。客户端继续播放原版特效。[五席回放记录](docs/cloud-v4-validation.zh-CN.md)列出最慢的连续 20、100 和 300 帧，便于判断尸潮中的短时降速。

v4.4.6 调整四核专用服务器的自动线程分配，减少物理回调产生的临时对象。房主继续选「自动」即可。详见[五席验证记录](docs/cloud-v4-validation.zh-CN.md)。

v4.4.5 减少大基地反复计算市场、银行等建筑覆盖范围的开销，并优化噪声网格校验。[五席回放](docs/cloud-v4-validation.zh-CN.md)中基地统计平均耗时降低约 5%～7%，整局速度未见提升。正在使用 v4.4.4 的房间可以继续用原包。

v4.4.4 优化四核服务器的寻路队列、单位更新与状态发布。没有减少尸潮数量，也没有改变胜负、投票和存档规则。详见[五席回放与末波性能](docs/cloud-v4-validation.zh-CN.md)。

v4.4.3 按每位玩家的镜头和视野播放原版僵尸叫声，补充建造和拆除音效，同帧优先向混音器提交防御塔开火声。云端调整尸潮期间的区块调度，关房时保留末段耗时。读档、建墙、升级和拆除时，客户端会刷新相邻墙段和城门的连接。**旧房请用原包保存并结束。** 云端与全员换用同一批构建后，房主可选择已取回的存档重新开房。

v4.4.2 允许同一玩家在一个逻辑帧内执行多条指令，补齐新单位首帧的战斗特效。客户端会用本机游戏语言显示可识别的原版通知，并使用原版奇观卡与胜负面板。五人一起玩前，建议先看[云端和原版的区别](docs/cloud-parity.zh-CN.md)，尤其是暂停排队、多人同时下令、投票和保存。另见[尸潮回放与五席验证记录](docs/cloud-v4-validation.zh-CN.md)。

v4.3.3 优化云端建筑覆盖范围查询和尸潮中的位置更新编码，复用大帧的压缩缓冲区。中文启动器增加「导出五席记录…」，见[五台 Windows 电脑联机验收](docs/windows-five.zh-CN.md)。

v4.3.2 修复云房回调重复执行、重连补传和投票等待期间的异常，并让各席位在开局前使用同一份基地生产统计。

v4.3.1 保留同人数兵种的显示次序，按原版游戏的音效索引匹配武器声。云端可选简体中文提示。

v4.3 使用无损位移压缩，给上行带宽有限的房主提供分发限速设置。使用配套分发机时，客户端会尝试从分发机补取主连接延迟的数据。
客户端在实体顺序不变时复用实体表，跳过静止实体的重复计算，仍会纠正坐标偏差。还优化了电力与占用网格、建筑供给缓存校验，以及批量升级墙体等建筑时的选中状态交接。玩法、投票和云端模拟规则不变。
五六人开房建议先选标准面积。上行有限的主机可以[配对第二台分发服务器](docs/cloud-v4-edge.zh-CN.md)。
[验证记录](docs/cloud-v4-validation.zh-CN.md)分别列出了游戏模拟速度、网络耗时和画面测量条件。

**0.20.2-catchup.7** · [简体中文使用说明](mod/dist-files/README-zh-CN.txt) · [优先内存修复](docs/memory-repair.zh-CN.md) · [后台追帧](docs/background-catchup.zh-CN.md) · [常规多人修复](docs/party-repair.zh-CN.md) · [NetBird 云端帧同步](relay/README.md)

In the regular lobby of this [Tanaille/TABMultiplayer](https://github.com/Tanaille/TABMultiplayer) fork, you can choose
between a short synchronized repair and single-client background replay.
In memory mode the host sends unit corrections to affected clients, with one snapshot retry before a full resync.
The prototype has passed simulations and still needs testing in the game. Use a copy of your save.
Build it once on Windows and share the same zip with the group.
The same build bundles the Windows host helper and a Linux server zip for optional NetBird frame coordination.

A fan-made co-op multiplayer mod for **They Are Billions**: two or more players run the same colony together over
the internet or a LAN.

> **Unofficial.** This mod is not made, affiliated with or endorsed by Numantian Games. "They Are Billions" is a
> trademark of Numantian Games.
>
> **You need your own copy of the game.** Cloud Room v4.4.11 requires the 64-bit GOG 1.1.4 build on the server and on each
> player's PC. The regular lobby supports both GOG 1.1.4 and Steam. The mod contains none of the game's code or files.

## Regular lobby features

This mod adds co-op multiplayer functionality to They Are Billions.

- **Co-op for 2+ players.** Players can either control the same colony or have their own separate ones.
  3 to 8 players is an experimental mode.
- **Hosting and joining:** generate an invite link to share, auto UPnP port forwarding, a firewall check, and hosting or joining
  from the launcher or the game's own main menu.
- **Staying in sync.** The host attempts to repair a difference and can send its current save to everyone if recovery fails.
- **Seeing your partner:** their order markers, building placements ("ghosts") and map pings in their colour.
- **Larger maps:** up to twice the normal map's area, with options for how many zombies they get and of which
  types (see [docs/map-size-and-zombies.md](docs/map-size-and-zombies.md)).
- **The launcher:** it remembers your settings, keeps a list of the maps you've played and builds bug reports.
  Automatic updates are disabled for this experimental build.

## 普通大厅安装与联机 / Installing and playing in the regular lobby

「网络模式 → 中心服务器同步」使用普通大厅的 NetBird 中继。要让服务器运行游戏并使用 8 位房间号，请看[云端房间 v4.4.11 使用指南](docs/cloud-v4.zh-CN.md)。

中文版直接双击 `They Are Billions Unofficial Multiplayer Mod.exe`。5～6 人共享基地时，建议先用“常规修复”和 3 帧输入延迟做对照。初次试用请用存档副本。选择“网络模式 → 中心服务器同步”可通过 NetBird 联机。房主从“打开服务端目录”取得 `server/TABMP-server.zip`，在云主机部署一次后，用启动器测试连接并开房。详见[中心服务器说明](relay/README.md)。

1. Follow [Building from source](#building-from-source) in this checkout. Give each player a copy of
   `dist\TABMP-0.20.2-catchup.7.zip` to extract into a fresh folder.
2. Open **They Are Billions Unofficial Multiplayer Mod.exe**. The launcher defaults to Simplified Chinese.
   Switch to English in **语言 / Language** on the left. Each PC remembers its language.
   Under **Desync recovery**, choose **Memory repair** on every PC to try a short synchronized hold for unit repairs.
   Choose **Background catch-up** or **Rolling checkpoints** for individual replays, or **Standard repair** for
   regular co-op. The launcher remembers manual choices. The optional Start-*.cmd shortcuts select a mode for one launch.
   If the launcher cannot find your game, select its install folder when prompted.
3. **Host:** pick Host, configure the map settings in **Game setup**, then copy the invite link and send it to the other player(s). Start a game.

   **Join:** pick Join and paste the invite link, or type the host's address, port and (optional) password manually.

Every player needs the same TABMP build. GOG and Steam players can play together in the regular lobby. For NetBird,
use private addresses as described in the [relay guide](relay/README.md). For direct public hosting,
allow the launcher through the Windows firewall and open its router port. UPnP usually does this
automatically. If UPnP fails or the host uses a double-NATed network topology they will need to manually configure port
forwarding. Consult your router/firewall manual for help configuring port forwarding.

`README-TABMP.txt` in the release has the version history, and `COMMAND-LINE.txt` lists the command-line options.

### Memory repair

For 3–8 players on matching game builds sharing one colony, keep repair, per-tick checksums and automatic resync
enabled. A single numbers-only discrepancy can be corrected while others play. For unit drift the host stops
everyone at the same tick, checks compact unit summaries, sends targeted state and verifies every client.
The host budgets five seconds for this process, including a possible snapshot retry. A blocking engine call
or full resync can take longer. See the [Windows test and timing guide](docs/memory-repair.zh-CN.md).

### Background catch-up

Use a shared colony, 3–8 players, matching game builds, per-tick checksums, repair and automatic resync.
If exactly one client's checksum differs and quick repair fails, that client reloads its most recent confirmed checkpoint or
the shared start and replays buffered orders while the host and other clients keep playing. It must
replay faster than the live game and match eight consecutive host checksums near the current tick.
If recovery fails, the host automatically resyncs everyone from the current host save. A disconnected
client can rejoin through a resync when it reconnects. Ctrl+Shift+R requests a manual resync. See the
[test guide](docs/background-catchup.zh-CN.md) for time limits and logs.

### Default party repair

For 3–8 players, build this checkout and use it on every PC. With automatic resync and repair enabled,
the host holds everyone at one tick and sends corrections only to clients that still differ. For a shared
colony with matching entity rows and next ID, the host can try colony values alone first. A client
whose correction fails verification can request one in-memory snapshot of the existing entities.
The host waits for all clients to verify. Repeated corrections are limited per player.
The host falls back to a full save transfer on failure or if anyone runs the
original 0.20.2 build. This works both directly and through the optional relay.
The host records interruptions and recovery counts in `logs\<map_time>\host\TABMP.stability.txt`.
The host report separates sustained input waits, affected player slots and host frame gaps while playing.
To investigate stutter, compare Direct / LAN and Central server with the same players, save and 3-tick input delay
(100 ms). Automatic delay adjustment applies to two players only. The new helper forwards ready inputs immediately
and works with the catchup.6 relay server.
See the [setup and test guide in Chinese](docs/party-repair.zh-CN.md).

### Optional party relay for a private NetBird network

For 3–8 players, choose **Network mode → Central server**. Open the server folder and upload only
`server/TABMP-server.zip` to the [Linux NetBird peer](relay/README.md). Extract it and run
`bash start-sync.sh` there. Enter the VM's private IPv4 on the host, test the server, then host and share
the invite. The game opens a loopback listener and manages `relay/tabmp-relay.exe` automatically.
Guests connect directly to the VM's player port using the invite. Direct / LAN remains the default.

The VM distributes commands, checksums and saves. With frame coordination enabled, it can deliver verified
idle inputs early once everyone has submitted a tick. The game host still handles orders, saves and repairs.
The relay can reduce host uploads and adds a network hop. Test both routes with the same players and save.
The standalone helper package remains available via `./relay/build.sh` on Linux with Go 1.21+ and zip.

## How it works (briefly)

- On each player's PC, the mod takes the engine (`DXVision.dll`) out of that player's own `TheyAreBillions.exe` and
  adds the mod's hook calls to it with Mono.Cecil (the "woven" engine, cached in `engine\`). Nothing of the game is
  redistributed.
- The game's own code is patched at runtime with Harmony. The game is obfuscated, so the mod uses a name map per
  supported game build (`TABMP.namemap*.tsv`) to find the members it patches.
- The hooks make the simulation deterministic: seeded random numbers, simulation ids, path finding at fixed points in
  the tick, a physics world rebuilt in a fixed order, and a fixed update order. A multi-core option updates map tiles
  in parallel without changing the result.

The source is commented throughout. Good places to start are `TABMP.MP/Session.cs` (the multiplayer session),
`TABMP.Sim/Driver.cs` (the tick) and `TABMP.Sim/SimContext.cs`.

## Building from source

On the build PC, install Windows, the [.NET SDK](https://dotnet.microsoft.com/download) targeting .NET
Framework 4.8, [Go 1.21 or newer](https://go.dev/dl/) and your own copy of They Are Billions (GOG V1.1.4 or Steam).

```
build.cmd -GameDir "C:\GOG Games\They Are Billions"
```

The result is `dist\TABMP-<version>\` (run the exe in it) and `dist\TABMP-<version>.zip`.

The mod is compiled against the game's engine with the mod's hooks woven in. That engine is the game's code, so
it isn't in this repository. On the first build, `tools/MakeRefs` makes it from your copy of the game, exactly
as the mod does at runtime, and keeps it in `refs/`, which is never committed. Run with `-RefreshEngine` after a
game update. Harmony and Mono.Cecil come from NuGet. On Linux, `build.sh` builds the same, but it needs a
`refs/DXVision.woven.dll` made on Windows.

With the .NET 8 SDK, run `dotnet run --project tools/LauncherTests` for language, routing, invites and recovery settings,
and `dotnet run --project tools/PartyRepairTests` for simulated multiplayer recovery. Both run without game files.
After a Windows build, include the bundled processes in the launcher test by setting the following variable
in a fresh PowerShell session. This uses loopback only and exercises lobby status, ping, reconnect and shutdown.

```powershell
$env:TABMP_TEST_RELAY_DIR = (Resolve-Path '.\dist\TABMP-0.20.2-catchup.7').Path
dotnet run --project .\tools\LauncherTests
```

Check the actual Windows launcher separately, including language switching, switching network modes,
sharing invitations, the lobby, the hidden helper and in-game status.

### 云端房间整合包 / Cloud room build

构建机需另装 Python 3.9 或更高版本。Windows 玩家完整解压 `dist/TABMP-<version>-cloud.zip` 后，运行根目录的启动器，点击「云端房间」。玩家无需安装 Python。普通联机和 NetBird 中继继续使用根目录的 Mod，云端房间单独使用 `CloudRoom/` 中的程序。请保留这个子目录。

**[v4.4.11 云端房间](docs/cloud-v4.zh-CN.md)支持 1～6 人共享基地。** 所有人都需安装 GOG 64 位 1.1.4。房主需启用 Windows OpenSSH 客户端，核对并信任服务器指纹，配置可免交互登录的 SSH 别名。房主在「云端房间 → 房主管理」新建地图或载入存档，开房后点一次「加入房间」进入 1 号席位。游戏目录、玩家名和画面设置可在「加入房间」页修改。多人房在开房前选择一种邀请方式。

| 房主 | 队友在「云端房间」的操作 |
| --- | --- |
| 配套整合包默认勾选「房间号邀请」。沿用启动器密码，未填时自动生成。房间就绪后点「复制邀请」私发给队友。 | 选「房间号加入（TLS 加密）」，点「粘贴邀请」或填 8 位房间号和密码，选好游戏目录后点「加入房间」。无需 SSH、手选席位或接收 ZIP。 |
| 取消勾选，或使用未配置房间号的整合包。点「导出队友席位包」，逐人私发本局 ZIP。 | 选「公网直连（TLS 加密）」，选择自己的 ZIP，若设了密码则填写。 |

「只检查连接」不占位。房间号模式检查密码和空位，正式加入时再检查游戏版本。初始大厅须在 10 分钟内开局，剩余不足 30 秒时停止首次预检。房间号模式下，房主入场后可切回「房主管理」点「立即开始」。开局后，空位仍可凭房间号加入。席位包模式仍须等人到齐。

等待入场时可以「取消开房」。开局后，房间号房间的队友在游戏里 5 秒内按两次 Ctrl+Shift+L 可主动离开并让位。断线保留回席资格，队友在原电脑点「重返上局」，房主在「房主管理」点「重返房间」。房主退出游戏后仍可管理、保存或结束房间。误关启动器可用原 SSH 别名和 32 位存档 ID 接管。详见[回席、暂停和保存](tools/EngineProbe/README.zh-CN.md#房主管理和续玩)。

云端运行一个 GOG 引擎，玩家本机加载原游戏画面和操作界面。按 `Ctrl+Shift+I` 查看画面 FPS、客户端收到并应用的 TPS 和往返延迟。建议五六人先用标准面积，原版速度目标为 30 TPS，地图规模和后期尸潮仍会影响模拟速度。独立基地继续使用原联机大厅。

服务器需部署 `tabmp-check/tools/cloud-host-v4411j.sh` 和配套工具。升级前先结束旧房，保留旧版整套文件以便回退。要启用房间号，请按[已有 Wine 节点的升级步骤](tools/EngineProbe/README.zh-CN.md#已有-wine-节点的升级)在节点上运行 `init-room-identity.sh PUBLIC_IPV4 25565`，在下表构建命令前将 `TABMP_ROOM_SERVER_CONFIG` 设为可信的 `RoomServer.txt` 路径。省略该变量时使用 ZIP 邀请。只分发公开配置，**绝不打包服务器私钥**。详见[中文启动器开房与存档](tools/EngineProbe/README.zh-CN.md#中文启动器开房)。

| Build | Windows PowerShell | Linux |
| --- | --- | --- |
| 一起构建客户端和房间程序 | `.\build.cmd -GameDir "C:\GOG Games\They Are Billions" -WithCloudRoom` | `./build.sh --with-cloud-room` |
| 复用上一步生成的房间包 | `.\build.cmd -CloudRoomZip ".\dist\TABMP-0.20.2-catchup.7-cloud-room.zip"` | `./build.sh --cloud-room-zip dist/TABMP-0.20.2-catchup.7-cloud-room.zip` |

The source build also writes `dist/TABMP-<version>-cloud-room.zip`. Use that exact room ZIP for the
[authority server](tools/EngineProbe/README.zh-CN.md) so the server and clients have matching module IDs.
For an existing room server, supply its trusted room ZIP with the second command. The build checks the
file list and SHA256SUMS before copying the payload. Keep game files, private seats and SSH keys separate.
Omit both options for the regular build without Python.

#### 更换开发机

只迁移开发环境时，权威节点、分发节点和玩家存档可以留在原处。无需停房、重新生成房间身份或覆盖线上文件。

1. 在旧机记录 `git rev-parse HEAD`，推送要共享的提交。用 `git bundle create TABMultiplayer.bundle --branches --tags HEAD` 私下保留本地分支和标签。未提交的改动和被忽略的文件需要另存。
2. 将同一批次的客户端 ZIP、房间 ZIP、部署脚本和校验值一起备份。房间号配置可从已核验的整合包取回 `CloudRoom/RoomServer.txt`。使用分发节点时，将 `CloudRoom/RoomEntry.txt` 中的地址填入 [`TABMP_ROOM_ENTRY_PUBLIC`](docs/cloud-v4-edge.zh-CN.md#让队友通过分发机领取席位)。
3. 在新机从远端或备份克隆，核对提交后运行 `git fsck --full`，校验整合包和房间包。需要管理服务器时，单独授权新机的 SSH 公钥。私钥、登录凭据和游戏文件请留在仓库及迁移包之外。
4. 继续使用现有房间时，沿用配套程序。需要重新构建时，按上文准备游戏引用，先在隔离目录测试。即使版本号相同，重新编译的模块也可能无法通过现有房间的入场校验。

### Layout

```
mod/TABMP.LS2/            the mod (TABMP.Multiplayer.dll)
  TABMP/                  start-up, configuration, game patches, overlay, logs
  TABMP.Game/             access to the game's obfuscated code
  TABMP.Net/              connections, handshake, messages, UPnP, status server
  TABMP.Sim/              the deterministic simulation: tick driver, checksums, state capture, tracing
  TABMP.MP/               the multiplayer session, lockstep, repair, in-game menu and co-op features
  TABMP.Weaving/          weaving the hooks into the player's engine
mod/TABMP.LS2.Launcher/   the launcher (the exe)
mod/dist-files/           files shipped with the release
tools/MakeRefs/           build tool: makes the engine to compile against from your game
tools/LauncherTests/      bilingual text, settings and recovery selection
tools/PartyRepairTests/   simulated multiplayer recovery
tools/multi-test.ps1      multi-player stability test: a host and several joining games played by the test bot
tools/zombie-test.ps1     zombie population test: the same map with every combination of the larger-map options
relay/                    optional private party relay, Windows host helper and TCP integration tests
docs/                     player-facing write-ups (larger maps and zombie scaling)
```

## Bug reports

Include the stability build number and the actions just before the problem. The launcher's **Diagnostics >
Create bug report** makes a zip on your desktop with logs and optional recordings. Review it for personal
information before sharing. Please keep issues specific to this fork separate from upstream reports.

The project and the support link below are from the original TABMP author.

[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/H8C52BME31)
