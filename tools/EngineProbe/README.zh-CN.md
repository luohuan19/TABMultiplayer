# 云端引擎离线测速与本机联机实验

本工具使用 GOG 1.1.4 和 `catchup.7` 验证无显示冷启动、模拟速度和回放一致性。实验结果和限制见仓库的[云端权威模拟设计](../../docs/authority-server.zh-CN.md)。普通构建不引用本目录。实验包另外提供限时房间与独立的 Windows 加入入口。不要用实验文件覆盖玩家安装目录。

## 从自己的 GOG 游戏目录 ZIP 准备运行副本

在源码仓库中使用 Python 3.9 或更新版本，输入自己信任的已安装游戏目录压缩包。主程序 `TheyAreBillions.exe` 应在 ZIP 根目录或唯一的游戏顶层目录，GOG 安装器需要先自行安装。指定一个尚不存在的输出目录，父目录需要已经存在。脚本只读 ZIP，完成全部复制和校验清单写入后才发布结果。

```bash
python3 -B tools/EngineProbe/select_runtime.py "/data/They Are Billions.zip" /data/gog-lq
(cd /data/gog-lq && sha256sum --check --quiet SHA256SUMS)
```

| 输出 | 用途 |
| --- | --- |
| `game/` | 传给下文各命令的游戏目录。保留 64 位主程序、运行库、规则、工程、关卡、动画、字体、光标、各画质图集索引、低画质及通用素材 |
| `Configuration.txt` | 从游戏自带的 `Game.cfg` 派生，画质设为 `LQ`。加载游戏前将它放入独立测试前缀的文档目录 |
| `SHA256SUMS` | 供后续检查副本内容，无法证明原始 ZIP 的来源 |

只建立声音分类和视频空目录，跳过音视频内容、VLib、x86 目录、中高画质贴图、旧 Mod、存档、个人设置和日志。游戏世界和测试程序单独准备。示例仅适用于新建的专用测试前缀，其中 Wine 用户目录名为 `ubuntu`。已有前缀请先确认目录对应的测试账户，避免覆盖个人配置。

```bash
export WINEPREFIX=/home/probe/prefix
docs="$WINEPREFIX/drive_c/users/ubuntu/Documents/My Games/They Are Billions"
mkdir -p "$docs"
cp -n /data/gog-lq/Configuration.txt "$docs/Configuration.txt"
cmp /data/gog-lq/Configuration.txt "$docs/Configuration.txt"
```

验证机从 GOG 安装目录筛出 540 个文件，共 619.99 MiB。无显示启动仍会经过 GOG 的初始化代码。缺少 `Galaxy64.dll` 时，物理自检通过，随后在载入地图前退出。补回它并保留 `GalaxyCSharp.dll` 和 `GalaxyCSharpGlue.dll` 后，900 帧基准回放和全部分组校验通过。三份不同开局分别打开 27、29、30 个图像数据文件，因此保留通用和低画质贴图，不按单张地图将其裁剪到 27 个。

这份副本面向无显示测试。常规 Windows 玩家仍需使用完整安装。工具不会检查每张地图是否能成功加载，遇到资源缺失时保留原 ZIP 和报错，按具体路径补齐测试副本。不要把游戏文件、存档或个人日志提交到仓库。

## 从 Windows 加入临时权威房间

房间供受信任的小组测试共享基地。服务器给操作排序，执行每一帧并发布操作和校验值。每名玩家仍需运行完整的 GOG 游戏，在本机模拟和绘制。请使用与服务端同一份实验包。普通 Mod 的房主、直连和中继入口都不能加入这个房间。

**全员有 10 分钟入场。** 从服务器生成本局票据并开始等人时计时，取票、预检、游戏启动和地图载入都占用这段时间。请先装好实验包、准备好网络，再通知管理员开房。满员且全员确认第 0 帧后就开始游戏。实际游玩时长取决于房间设定的帧数。

### 玩家操作

1. 在独立的 Windows 测试账户下关闭其他游戏实例，解压实验包。保留同目录的 `JoinRoom.exe`、游戏启动器 EXE、`TABMP.Multiplayer.dll`、`0Harmony.dll` 和 `Mono.Cecil.dll`。双击 `JoinRoom.exe`，选择含 `TheyAreBillions.exe` 的 GOG 64 位 1.1.4 游戏目录。可勾选 800×600 小窗口。
2. 确认管理员分给你的席位号，按下表选择连接方式。每人只使用自己的席位。重新开房后必须取新票，即使席位号和地图相同。
3. 点击「加入测试」。程序先检查本机游戏和实验包，再通过短连接核对本次房间、票据、Mod 构建、人数和总帧数。**预检通过不占用或预留席位**，游戏载入后会重新连接并正式入场。请保持加入窗口打开，等待所有人完成开局校验后再下令。

| 连接方式 | 使用条件和填写方法 |
| --- | --- |
| 自动 SSH 转发 | 需要 Windows OpenSSH 客户端、已核对并信任的主机指纹、可免交互登录且获准转发的账户。填自己的 SSH 别名，例如 `mc`。留空「席位包」，在「自动获取席位」选择号码，即可从当前会话取票。已有本局 ZIP 时也可直接选择文件。程序自动分配本机端口、建立隧道，结束时关闭本次创建的隧道。 |
| 公网直连（TLS 加密） | 管理员在开房时启用公网入口。选择受信任的房主私发的本局席位 ZIP 即可加入，地址、端口和证书指纹从包中读取。有 SSH 权限的玩家也可以填别名和席位号，留空 ZIP，SSH 只负责取票。 |
| 手动 SSH 隧道 | 选择管理员单独发给你的席位 ZIP，无需解压。填 SSH 别名和本机端口，端口留空时沿用票内端口。在 PowerShell 执行窗口生成的命令，保持该终端打开。 |
| NetBird 直连 | 需管理员先启用 NetBird 入口并允许你的设备。连接 NetBird 后，选择本局 ZIP，填**游戏节点的 NetBird IPv4**。服务端端口通常留空，默认取票内端口。已有 ZIP 时无需 SSH 账户。也可留空 ZIP 并指定 SSH 别名和席位号，仅用 SSH 取票，游戏数据仍经 NetBird 传输。 |

自动取票使用系统的 `scp.exe` 下载登录账户主目录中的 `~/tabmp-check/current/seat-N.zip`，其中 `N` 是席位号。仅「自动 SSH 转发」会在下载成功后用 `ssh.exe` 建立隧道。若别名指向公网主机，游戏流量就经该 SSH 连接传送，无需开放公网游戏端口。已选 ZIP 时，先点「清除已选 ZIP」才能恢复按号码取票。

**只检查连接**　选好连接方式和席位后即可检查，无需选择游戏目录。检查会核对房间、席位和 Mod 版本，不启动游戏，也不占用或延长席位。成功后仍需在入场时间内点「加入测试」。可以在同一窗口反复检查或切换连接方式。若中途替换了 Mod DLL，请关闭并重新打开启动器。

公网房间可先检查「公网直连」，再用同一席位检查「自动 SSH 转发」。若后者成功，说明当时能通过该隧道完成房间验证。遇到连接中断时，请记录提示里的连接方式、失败阶段、耗时和错误码，勿分享席位文件。命令行检查使用 `--check-only`，退出码 0 表示通过。Windows PowerShell 可用管道查看窗口程序的输出。

```powershell
.\JoinRoom.exe --check-only --public --ssh mc --slot 1 2>&1 | Out-String
.\JoinRoom.exe --check-only --ssh mc --slot 1 2>&1 | Out-String
```

- **找不到席位或下载超时**　确认管理员已发布本局票，席位号正确且账户有读取权限。下载最多等待 60 秒，超时后可改选管理员私下发来的 ZIP。
- **主机身份未确认或变化**　先向管理员核对指纹，再通过自己的 SSH 客户端确认。
- **剩余时间不足 30 秒**　预检会停止，请管理员重新开房。已经正式入场的席位无法用同一张票重连。

命令行与窗口共用预检流程。以下两条命令任选一条，第一条自动获取当前房间的 1 号席位并建立隧道，第二条使用已有席位包和自行建立的本机隧道。

```powershell
.\JoinRoom.exe --game-dir 'D:\GOG Games\They Are Billions' --ssh mc --slot 1 --compact
.\JoinRoom.exe --game-dir 'D:\GOG Games\They Are Billions' --seat '.\seat-1.zip' --port 42001 --compact
```

NetBird 模式用 `--netbird` 指定游戏节点的地址，再用 `--seat` 选择 ZIP 或用 `--ssh mc --slot 1` 自动取票。仅通过 SSH 转发游戏时，程序自动选择端口，不能再传 `--port`。省略 `--headless` 保留实际绘制，`--headless --test-orders` 专用于无人值守的指令测试，默认没有机器人。

公网模式使用 `--public`，和 `--netbird`、`--port` 互斥。只用以下两种取票方式之一。证书或房间验证失败会停止连接。需要切换到 SSH 时，重新选择自动 SSH 转发。

```powershell
.\JoinRoom.exe --game-dir 'D:\GOG Games\They Are Billions' --public --ssh mc --slot 1
.\JoinRoom.exe --game-dir 'D:\GOG Games\They Are Billions' --public --seat '.\seat-1.zip'
```

### 画面流畅度和兼容模式

桌面模式默认使用游戏原有的单位移动插值和逻辑任务。画面可以在两个逻辑帧之间刷新，单位的显示位置只用于绘制，下一次逻辑更新前会还原。服务器仍以每秒 30 个逻辑帧为目标。每次只消费已到达的权威帧，队列短时通常只处理一帧，积压后才分批追帧。

v3.3 在显示速度足够时，将 4～6 帧的短积压分到多次绘制中消化，不在同一画面内等待第二步逻辑。持续约 30 FPS 或更低时仍可在同一次绘制内处理两步，积压达到 7 帧时恢复原有批次上限。没有增加固定的输入等待或开局预填缓冲。

v3.5 的默认桌面模式会在连续输入期间为游戏窗口安排绘制。程序在距上次开始绘制约 16.7 毫秒后，且本帧已处理至少两次额外输入时，向窗口线程提交一次绘制请求。请求在当前输入回调返回后执行。若游戏已经自行开始绘制，待处理请求失效。

v3.6 保留 60 FPS 档的补绘节奏。不限、90 和 120 FPS 档下，若两次相邻的额外输入相隔不超过 25 毫秒，即使中间已经绘制过，也视为连续输入。距上次绘制开始至少 8.3 毫秒时即可请求补绘。正常绘制仍按游戏和所选帧率上限运行。短时积压 7～59 个逻辑帧时，若近期画面间隔的平滑估计低于 25 毫秒，每次绘制最多推进一个逻辑帧，减少等待。画面持续变慢或积压达到 60 帧时恢复原来的批量追帧。兼容模式沿用原来的窗口调度。更新时请同时更换客户端和房间使用的实验包。

开局校验完成后按 `Ctrl+Shift+I` 可切换左上角信息。v3.6 默认用单行显示画面 FPS、模拟 TPS 和主机延迟，约每两秒更新一次。已校验进度保留在 `SEAT DISPLAY` 日志的 `verified` 字段。主机延迟为本机通过游戏连接到云端房间的往返时间，包含 SSH 隧道或 NetBird 传输与两端网络线程调度。每 30 个逻辑帧测一次。没有样本或最新回包距今超过 5 秒时显示「测量中」。它不包含操作等待下一次画面更新的全部时间。

在 `JoinRoom.exe` 的「画面帧率上限」可选不限（默认）、60、90 或 120 FPS。比如可先选 60 FPS 试一局，保留相同地图、分辨率、画质和镜头，对比不限时的长帧次数。上限只限制本机绘制，无法保证最低帧率。低于上限时不会额外等待，服务器目标仍是每秒 30 个逻辑帧。命令行示例为 `JoinRoom.exe --game-dir "D:\GOG Games\They Are Billions" --ssh mc --slot 1 --fps 60`，取消限制可用 `--fps 0` 或省略该选项。

要在同一版本做对照，可重新开房，在启动器勾选「兼容模式」或使用 `--classic`，恢复旧版同步绘制和追帧方式。兼容模式仍可使用帧率上限和延迟显示。`--classic` 和 `--fps` 都不能用于 `--headless`。所有玩家须使用与房间相同的实验包。

**遇到突然掉帧时**，先用默认设置打完一局。启动器会在全部校验通过后显示本局画面更新的最长间隔和超过 50、100 毫秒的次数。每个间隔只计一次，超过 100 毫秒的次数包含在超过 50 毫秒的次数内。比较同一地图、时长、镜头和分辨率下的结果。切出游戏也可能造成长间隔。无头服务器没有画面，日志中的 0 FPS 属正常现象。

启动器会标出最长间隔中超过一半时间的阶段，并在该间隔采到游戏失焦时提示。至少有 5 次有效显示采样时，摘要还会显示主机延迟中位数和 P95。P95 取排序后第 95% 处向上取整的样本。两次测试只改一个设置，例如保持画面上限不变，比较自动 SSH 转发和 NetBird 直连。后者需要开房时启用相应入口。主机延迟波动与画面停顿可以同时出现，时间相关性不能确定原因。

客户端从验证开局后开始计时。日志的 `SEAT DISPLAY` 每约两秒记录画面和模拟速度、插值帧数 `smoothFrames`、最大队列长度 `maxQueue`、最长画面更新间隔 `maxFrameMs` 和超过 50 毫秒的次数 `over50ms`。`maxReceiveGapMs` 是该窗口内后台线程读完相邻两个游戏帧的最大间隔，包含服务器节奏、传输和本机线程调度，不等于网络往返时间。

`rttMs` 为本次显示的主机延迟，-1 表示暂无有效样本。`fpsLimit` 为当前上限，0 表示不限。`drawAvgMs`、`logicWaitAvgMs`、`smoothAvgMs`、`sceneAvgMs`、`limitAvgMs` 为本段内每次画面更新的平均开销。`calls` 依次为绘制调用次数、引擎等待调用次数、采样间隔数。没有绘制调用时，不能把 0 毫秒解释为实际绘制耗时。

窗口中出现超过 33 毫秒的间隔时，日志会附上其中最长一次的详情。结束时 `SEAT SUMMARY` 记录整局的计数和最长一次的详情，包括最后不足两秒的采样。

| 字段 | 含义 |
|---|---|
| `tick`、`queue`、`steps`、`orders` | 间隔起点的下一逻辑帧号、间隔前后队列长度、期间取出的权威帧和操作数。对照这几项可以区分先积压再追赶和停顿期间才积压。 |
| `driverMs` | 从本次席位计时开始到逻辑驱动返回的耗时。其中 `joinMs` 为追帧等待，`physicsMs` 为同步物理阶段，`deferredMs` 包括延迟回调和记录校验结果，`ordersMs` 为指令执行。这几项已包含在 `driverMs` 中。 |
| `overlayMs`、`outsideMs`、`gc` | Mod 信息条更新耗时、到下一次计时之前的其余时间、期间三代 GC 次数。其余时间包括引擎绘制、等待逻辑任务、系统调度和下一帧的准备工作，不能单独归因于显卡。 |
| `drawMs`、`logicWaitMs` | 调用引擎 `DrawScene` 的耗时和驱动之外等待后台逻辑任务的耗时。前者包括图形接口可能造成的等待，不等于纯 GPU 时间。 |
| `smoothMs`、`sceneMs`、`limitMs` | 保存和还原插值状态的时间、两者之间更新可见区域和场景的时间、主动限帧等待时间。这些阶段以及绘制和逻辑等待都归在 `outsideMs` 内，勿和 `outsideMs` 重复相加。 |
| `preDrawMs`、`finishMs`、`betweenMs` | 信息条更新后到开始绘制、绘制结束到引擎退出本次 `OnRender`、退出到下次进入 `OnRender` 的墙钟时间。最后一项包含平台层处理和系统调度，不能单独指认显卡或网络。 |
| `startMs`、`cameraMs`、`setupMs`、`inputMs` | 限帧后到逻辑等待前、等待结束到可见区域更新前、插值还原后到下一次逻辑预算检查、全部输入轮询。输入时间从所属阶段单独扣出。 |
| `loops`、`inputs`、`extraInputs`、`renderStarts` | 分别为帧间空档的分段数、输入轮询总数、帧间额外轮询次数和从空档进入渲染的次数。一次额外输入可以把同一个空档分成两段。 |
| `seatInputs`、`totalOrders`、`paintRequests`、`paintsServiced` | 统计窗口内本地提交的操作数、收到并取出的权威指令数、额外安排绘制的次数和执行这些请求时实际进入渲染的次数。提交和执行可能跨窗口。正常绘制抢先完成时会取消多余请求。 |
| `totalExtraInputs`、`totalRenderStarts`、`betweenAvgMs`、`inputAvgMs` | 窗口内额外轮询和渲染开始的次数，以及每个画面间隔中空档与输入轮询的平均耗时。可在同一局静止、拖动镜头和连续发令时分别对比。 |
| `focus`、`unfocusedOver50` | 区间内进入渲染时的游戏焦点采样，`off` 表示至少一次失焦，`unknown` 表示没有采样。局后统计包含失焦采样的长间隔数。 |
| `emptyDue`、`emptyDueFrames` | 在平滑模式下，逻辑已到期但没有取到权威帧时标记为真，另统计发生过这种情况的画面数。排除开局等待、尚未到期和结束确认。一次空取会立即返回绘制，不能按丢包或停顿次数解释。 |

### 创建房间

管理员在独立的 64 位 Wine 前缀中准备好游戏配置、.NET Framework 4.8 和下文的测试副本。程序检查前缀的文档目录是否独立，并为服务端创建临时副本。开局目录使用同一次共享基地开局的 `session.zxsav`、`session.zxcheck`、`header.txt`、`start.bin`、`grid.bin`。请按实际位置、人数和时长调整参数。

```bash
export WINEPREFIX=/home/probe/prefix
export TABMP_PROBE_BIN=/home/probe/bin
wineserver -w
cd "$TABMP_PROBE_BIN"
python3 -B room.py /home/probe/gog-lq/game /home/probe/start /home/probe/results \
    --players 1 --ticks 1800 --server-workers 3
```

- `--players` 为 1～6，默认 2 人。第一次可用单席验证路径。`--ticks` 范围为 240～100,000，默认 600。按每秒 30 帧计算，1,800 帧约一分钟。`--smooth` 需手动开启。
- 引擎启动等待上限为 300 秒。看到 `PORT` 和各席位的 `SEAT` 路径时，10 分钟入场计时已经开始。引擎只监听本机 IPv4 回环。坏票、预检和重复连接均不会消耗其他玩家的名额。正式入场时日志记录 `AUTH ADMITTED`，房间满员后停止接收新连接。
- 每份 ZIP 都包含开局存档和一张私有票据。请为每人单独提供自己的文件，不要发布到公开仓库、群文件或问题报告，也不要分发服务器登录密钥或 Docker 权限。

### 从隔离容器取票和转发

如果 Wine 与 SSH 服务共享宿主机网络，SSH 隧道可直接访问房间端口。如果引擎位于无挂载、已断网的 Docker 容器中，在宿主机另开终端运行桥接程序。容器须有 `tabmp.check=managed` 标签和 Python 3。桥接程序用容器内的用户和组编号 `1000:1000` 运行，不发布 Docker 端口。

下面以有权获取 1 号席位的账户为例。把变量替换为本局完整容器 ID、`PORT` 数字和 `SEAT` 路径。先确认上一局已结束，`current` 没有指向旧房间。示例在主机上新建私有会话目录并创建 `current` 链接，已有同名路径时不会覆盖。已有会话管理工具的主机只需确认 `current` 指向本局。

```bash
umask 077
container=本局完整容器ID
port=本局端口
seat=/home/probe/results/room-本局目录/seats/seat-1.zip
base="$HOME/tabmp-check"
mkdir -p "$base" &&
session=$(mktemp -d "$base/room.XXXXXXXX") &&
docker cp "$container:$seat" "$session/seat-1.zip" &&
ln -sT "$session" "$base/current"
```

桥接命令二选一。默认只接收宿主机回环连接，看到 `BRIDGE` 后可用 SSH 转发。

```bash
python3 -B room_bridge.py "$container" "$port"
```

若要允许 NetBird 玩家直连，先将下列变量设为宿主机 `wt0` 和两名玩家各自的 NetBird IPv4。每名玩家各填一次 `--allow`。此方式保留回环入口，并额外打印 `NETBIRD`。宿主机需要 `ip` 命令及绑定 `wt0` 的权限。

```bash
python3 -B room_bridge.py "$container" "$port" \
    --netbird "$server_wt0" --allow "$player1_wt0" --allow "$player2_wt0"
```

桥接只接受当前 `wt0` 上的 NetBird IPv4，并按来源地址逐一匹配白名单。玩家仍需有权访问游戏节点，且持有本局席位包。请勿把明文游戏端口映射到公网。房间满员后桥接停止接入，已有连接可继续到对局结束。

### 可选公网入口

在 Linux 宿主机上保留上述回环桥接，另用 Python 3.9+ 和 OpenSSL 命令行工具启动 `public_room.py`。先将每个席位的 ZIP 复制到同一个本局私有目录，每人一份，编号从 1 开始。此时先不要分发文件，也不要创建 `current` 链接。绑定地址填写宿主机网卡实际持有的 IPv4，公网地址填写玩家可达的 IPv4。云主机采用地址映射时，这两个值可以不同。确保所选 TCP 端口未占用，云端和主机防火墙允许玩家访问该端口。无需开放引擎内部端口。

```bash
python3 -B public_room.py --bind "$bind_ip" --public "$public_ip" \
    --port 8212 --target "$port" --seats "$session"
```

看到 `PUBLIC 8212` 后，才能将 `current` 指向该目录或将 ZIP 私发给对应玩家。每局生成新的 TLS 证书和随机通行令牌，写入席位包的 `public.txt` 包含证书指纹、通行令牌和服务地址。客户端用本局指纹、证书名及有效期校验服务端。入口校验令牌后才连接本机桥接，游戏仍需完成原有的独立席位验证。每份 ZIP 必须通过可信渠道私下发送，不要公开、转发给其他席位或在日志中打印。开局后不能重复使用同一个席位。

公网入口在约 10 分钟后停止接收新连接，现有连接可以继续。结束本局时停止公网入口和回环桥接，移除本局链接及私有 ZIP 副本。开启公网入口不会自动调整主机防火墙或云端入站规则。

### 对局限制、验收与清理

- 可提交 HUD 常规指令和右键操作，一次选择最多 128 个单位，未回显指令最多 16 条。暂不支持取消生产队列、一键维修、市长选择、分基地、投票或全队暂停。到达帧数上限时尚未被服务器采纳的操作可能来不及执行。**限时房间不会生成可继续游玩的存档**，也不支持中途加入、断线重连或个人读档修复。
- 结束后核对服务器的 `COMPLETE`、各席的 `AUTH FINAL` 和客户端的 `SEAT COMPLETE`。服务器统计实际收到末帧确认的人数。首帧通过后，如果有人失联或积压超过 180 帧，其他人仍可继续。全员离开时终止测试。
- 客户端结束时会尝试删除自动下载的临时 ZIP，手动选择的文件由玩家保管。每次运行在 `%LOCALAPPDATA%\TABMP\probe\` 下建立独立目录。读档槽重定向到本次的 `mod\saves-*`，游戏仍从当前 Windows 账户的文档目录读取设置。查看 `mod\logs` 和 `start\replay-*\hashes.bin`。诊断目录含开局存档，完成核对后再清理。
- 服务端正常结束或收到停止信号时，`room.py` 清理本局生成的票据、席位包和临时前缀。Wine 退出超时会针对本局克隆重试停止，并保留原始报错及 `world-0/logs`，便于与 `world-0/console.log`、`world-0/replay-*` 对照。宿主机另行复制的 ZIP 和 `current` 链接由管理员或会话管理工具清理。

## 在断网容器中验证双客户端追帧

使用独立的 64 位 Wine 测试前缀和下文的诊断版程序。先等前缀内的进程退出，确保 `C:` 指向前缀自己的 `drive_c`，`Documents` 保存在前缀内，且 `Z:` 使用默认映射。不要用日常游戏前缀。每个引擎临时复制一套前缀与程序，双客户端实验同时需要三套副本。验证机每套前缀约 2.1 GiB。输出目录要放在前缀外。

在解压后的诊断包目录执行，或从源码构建后给 `TABMP_PROBE_BIN` 指定诊断 EXE 所在目录。第二个参数可使用 `roundtrip.py` 生成的 `initial`。每个进程只复制其中的存档对、`header.txt`、`start.bin` 和 `grid.bin`。选择有士兵可执行移动的开局。

```bash
export WINEPREFIX=/home/probe/prefix
wineserver -w
python3 -B authority.py /home/probe/game /home/probe/recordings/initial /home/probe/results --ticks 600 --pin-cores --replay
```

- 默认启动一个服务器和两个无头客户端。服务器仅绑定容器回环地址的临时 TCP 端口，启动时按每个席位的一次性标识、模拟种子、开局摘要和测试长度配对。所有进程运行在同一受信任的测试账户下。此协议没有公网身份验证或加密，不要把监听地址改到外部网络。
- 实验协议第 2 版先核对五份开局文件、实体数量、编号、类型、坐标和下一个编号。各进程先运行无指令的第 0 帧，按原有校验规则比较实体和全局值，包含木材产量等读档后可能变化的数值。任一客户端未确认这一帧，服务器就不会开始第 1 帧。成功时服务器记录 `AUTH START`。对比各自 `replay-*/probe-loaded.bin` 和 `probe-start.bin` 可以区分刚读档和执行第 0 帧后的差异。
- `--pin-cores` 用 Linux 的 `taskset` 将每个进程固定到不同的可用逻辑 CPU。省略时由系统调度。`--players` 范围为 2～6，每多一个客户端会增加一个完整游戏进程，需自行核算内存、CPU 和磁盘。四核验证机仅测两个客户端。
- 服务器启用实体检查优化，所有客户端保留原算法。可以用 `--server-workers 3` 单独指定服务器的分块工作线程数，允许 1～4。只在采用分块更新的地图生效。做线程数对照时不要加 `--pin-cores`，避免把多个工作线程绑到同一核。脚本会逐一检查各席位的 `AUTH ENGINE` 记录。请使用同一版脚本和诊断 DLL。
- 服务器目标为每秒 30 个逻辑帧。客户端运行时产生操作，各重复发送一次首条请求。末位客户端确认第 `ticks // 3` 帧后停止消费 500 毫秒。第一位客户端在自己的第 `ticks // 3 + 3` 帧后尝试移动。没有可用单位、未在停顿期间派发指令、另一人也停住、慢客户端仅在收尾追上，都会使测试失败。
- `INPUT` 统计同一客户端从提交到该操作在本机执行并通过该帧校验的耗时，包含模拟与积压时间。`CLOCK` 统计服务器发完所有帧的时间，包含第 0 帧的确认等待，排除加载、配对和最后的确认等待。`STALL` 从服务器首次采样到停顿帧的确认开始计时，结束于该客户端确认帧距服务器最新帧首次不超过两帧。时间包含停顿，精度受服务器采样间隔影响。
- `MATCH` 要求每帧摘要和 64 组校验、所有操作的派发顺序、最终快照及重复计数都通过。加上 `--replay` 会再开一个独立离线进程，从初始存档执行服务器写出的指令，按普通回放路径复核每一帧、派发顺序和最终快照。成功时另有 `REPLAY` 行。

脚本生成私有的 `authority-*` 目录。`world-0` 保存服务器结果，`world-1` 起为各客户端。服务器的 `replay-*/progress.csv` 依次为已发布帧号、累计毫秒及各客户端最后确认的帧号，-1 表示尚未确认。诊断包不含原版游戏。保留结果用于排查时，请勿公开存档、日志和指令文件。

在源码仓库中可以单独运行通信和验收测试，无需游戏文件。通信测试需要 .NET 8 SDK 和本机回环网络。

```bash
dotnet run --project tools/EngineProbe/WireTests
python3 -B -m unittest discover -s tools/EngineProbe
```

## 单独测量权威服务器的模拟速度

用上面一次完整试验的 `world-0` 目录。它的顶层要有五份开局文件，唯一的 `replay-*` 子目录中要有 `commands.bin`、`hashes.bin` 和 `probe-replayed.bin`。也可将这八份文件放在同一级目录。仅接受本机生成、受信任的权威测试记录，至少包含一条有效的 HUD 操作。不能直接使用缺少命令历史的玩家存档。

在隔离的测试前缀中依次运行。每次只启动一个游戏进程。示例中两个不限速测试使用同样的两个工作线程，第三次单独观察目标节拍。请按实际路径设置变量。

```bash
export WINEPREFIX=/home/probe/prefix
game=/home/probe/gog-lq/game
source_dir=/home/probe/results/authority-示例/world-0
results=/home/probe/measurements
python3 -B benchmark.py "$game" "$source_dir" "$results" --workers 2 --baseline
python3 -B benchmark.py "$game" "$source_dir" "$results" --workers 2
python3 -B benchmark.py "$game" "$source_dir" "$results" --workers 2 --paced
```

每次在新的私有目录中复用服务器逐帧执行逻辑。按记录逐帧提交指令，处理延迟任务和校验，再编码已完成的帧。没有网络、客户端和人工等待。输入不包含终点快照。验证器要求每条 HUD 指令派发顺序、每帧总校验、每帧 64 组实体校验和最终观测快照都与参考一致，才会打印 `MATCH` 和统计结果。

回环、单引擎基准和样本生成都要核对开局加载记录。开局应用失败、缺少或多出实体、网格尺寸冲突或网格差异未修正时，拒绝结果。原始读档的网格差异如果已由录制替换，允许继续。实体的组件布局可以因版本或无显示配置而不同，此时引擎只复制能匹配的组件。校验范围限于现有状态摘要和观测快照。

在引擎看到 4 个逻辑处理器且未指定线程数时，优化版无头服务器自动为分块模拟选择 3 个工作线程。其他核数、基准组和客户端沿用原策略。实体筛选使用按实际游戏类型编译的类型判断。校验前仅在有效行的编号严格递增时省去排序。重复或倒序的编号仍交给原比较器处理。不会丢掉实体、放宽坐标精度或降低校验频率。

在多线程的普通单位更新阶段，同一颜色内优先把单位多的区块交给工作线程。数量相同按原编号领取。区块的编号分配、区块内的单位更新和延迟写入的提交顺序保持原样。精灵更新和显式倒序、乱序对照沿用原调度。

- `--baseline` 使用原有算法。两种模式都保留完整校验。可用 `--workers 1` 至 `--workers 4` 指定地图分块工作线程数，省略时使用自动配置。这个参数不会将串行地图改成分块地图。`BENCH START` 中的 `workers=0` 表示请求自动配置，`BENCH END` 中的 `tileWorkers=0` 表示实际没有启动分块线程。
- `--paced` 沿用服务器每秒 30 逻辑帧的时钟。默认不限速。普通的 `--fast` 回放绕过了服务器的分帧提交和封包流程，不能直接作为基准组。
- `ALL` 包含从第 0 帧起的所有模拟帧，`AFTER30` 单列去掉开头 30 帧的结果。两者均排除启动和载入时间。单位为毫秒的 P50、P95、P99 和最大值按单帧实际工作时间计算。`over_budget` 和 `over_50ms` 分别统计工作时间超过 1/30 秒和 50 毫秒的帧。`work_tps` 按工作时间计算，`actual_tps` 还包含节拍等待和循环开销。
- `replay-*/benchmark.csv` 逐帧记录帧号、工作微秒和累计微秒。`profile.txt` 分别列出物理、实体更新、寻路、校验等阶段的平均耗时。本模式关闭每十帧一次的逐实体详测，避免切换成串行实体处理。工作线程数量和排序计数见日志中的 `BENCH END`。

### 对照首次移动和建造的耗时

服务器在启动模拟时钟之前用 `RuntimeHelpers.PrepareMethod` 提前编译指令分发、游戏操作和建造检查相关的方法。准备期间没有下单，接管后会检查实体编号计数器和帧号。客户端和 `--baseline` 保留按需编译的行为。单独估算这项优化的效果时，使用同一份录制，固定工作线程数和节拍，仅切换 `--cold`。

```bash
python3 -B benchmark.py "$game" "$source_dir" "$results" --workers 3 --paced --cold
python3 -B benchmark.py "$game" "$source_dir" "$results" --workers 3 --paced
```

- `ORDER PREP` 显示是否启用预编译、准备的方法数和耗时（微秒）。这部分时间在加载阶段支付，未计入模拟速度。
- `FIRST` 给出每种操作码的第一次派发和所在帧总耗时。`HudExecute` 也可能是训练等命令，判断建造结果需结合游戏日志。派发成功只说明引擎收到指令。
- `replay-*/commands.csv` 每条命令一行。帧号、玩家、操作码和序号必须与录制一致。派发耗时 `dispatch_us` 已包含命令查找、重叠检查、可执行性诊断和游戏调用 `hud_us`。地块检查和退款位于游戏调用内部。父级和子级耗时不能相加。指令后的延迟任务单列为 `deferred_us`，同帧多条指令的派发与延迟任务总时间不能超出该帧工作时间（允许两微秒舍入误差）。

### 测试物理更新帧的调度

加 `--smooth` 可让服务器在即将进行物理更新的一帧少等一会儿。默认关闭。在 `benchmark.py` 里需要同时设置 `--paced`，不能配合 `--baseline`。在 `authority.py` 里仅服务器启用，客户端行为不变。生成样本时始终关闭。

```bash
python3 -B benchmark.py "$game" "$source_dir" "$results" --workers 3 --paced
python3 -B benchmark.py "$game" "$source_dir" "$results" --workers 3 --paced --smooth
```

调度器沿用引擎的物理步进条件，分别估算带物理更新和普通帧的平均耗时。启动前 10 帧、有指令或计算超过 60 毫秒的帧不参与估算。两组各积累至少 8 个样本后按 1/8 权重更新均值。从第 30 帧起，只有预测要做物理更新且仍有空闲时间时，才按两组均值之差提前开始工作，上限 8 毫秒。后续节拍仍按原来的每秒 30 帧计算，不累加提前量。服务器会同时提前截取本帧输入，恰好在这个窗口到达的请求可能晚一帧处理。

`PACE SMOOTH` 给出设置了提前量的帧数和最大目标提前微秒数，实际唤醒时间受系统调度影响。`INTERVAL` 从第 30 帧完成时刻减第 29 帧完成时刻开始统计，包含帧间等待。和 `AFTER30` 的计算时间分开比较。单引擎测试没有测量玩家输入延迟。

### 生成更长的单引擎样本

已有权威录制时，指定包含原始帧在内的总长度。下例要求原录制短于 1,800 帧。

```bash
python3 -B extend.py "$game" "$source_dir" "$results" --ticks 1800 --workers 3 --paced
```

脚本先独立复验原录制的全部帧和终点快照，再用原算法从开局连续运行到新终点。越过原终点时不额外结算物理，也不重复原有指令。新增区间内只有世界自身在推进。最后启动独立进程，用优化算法从头复验整段。`--paced` 只影响最后一次复验。总长度上限为 100,000 帧，测试期间发生战败、提前结束或校验差异均会导致失败。

只有最后出现 `EXTENSION verified` 才能使用新样本。结果目录中的 `verified/` 可以直接传给 `benchmark.py`。中间的 `PREFIX` 或 `GENERATED` 仅表示某个步骤完成。保留失败目录用于排查时注意保护存档和操作历史。

只有开局时，把同一份开局的 `session.zxsav`、`session.zxcheck`、`header.txt`、`start.bin` 和 `grid.bin` 单独复制到新目录。不要混入旧的命令、校验、终点快照或回放子目录。下面的命令在单个服务器进程内生成一局带操作的测试，随后用独立进程复验。

```bash
python3 -B extend.py "$game" /home/probe/start "$results" --from-start --ticks 1200 --workers 3 --paced
```

这个模式最少运行 240 帧。机器人使用固定种子 451，从第 10 帧起每隔 90 帧尝试移动、建造或训练研究，最后 60 帧停止请求。每次生成的指令在下一帧由席位 1 执行。是否有可行操作取决于单位和资源。没有产生有效指令时测试失败。看到 `SAMPLE verified` 表示这组新指令及其模拟结果可重现。它不能复原玩家原来下过的指令，也不能单凭实体数量判断尸潮强度。

## 在 Linux 上复测无头回放

使用已装好 Wine 和微软 .NET Framework 4.8 的独立 64 位测试前缀。在不挂载个人目录、不对外联网的测试容器中运行。验证机使用 Wine 9 和默认的 `Z:` 盘映射。只使用你自己的游戏和录制副本，不要传入正式存档。测试会写入测试账户的临时存档槽和录制目录中的新回放子目录。

1. 准备含 `TheyAreBillions.exe` 的游戏目录，以及一次单机录制的完整副本。后者需包含 `header.txt`、`session.zxsav`、`session.zxcheck`、`start.bin`、`grid.bin`、`hashes.bin`、`commands.bin` 等文件。只有存档对时，先按下面的开局对照制作录制。
2. 解压诊断包，进入 `run-headless.sh` 所在目录。若从源码构建，先完成下一节，再设置 `TABMP_PROBE_BIN` 指向诊断版 EXE 所在的目录。
3. 按以下示例替换路径。最后一个参数是要核对的帧数，不能超过录制长度，最大 100,000。示例在 30 帧/秒下约有 30 秒模拟时间，另加初始化和读档时间。

```bash
export WINEPREFIX=/home/probe/prefix
bash run-headless.sh /home/probe/game /home/probe/recordings/drawcall 900
```

要测同一录制的不限速执行能力，可在行尾加 `--fast`。该开关只在独立时钟接管后生效，正常测量请省略。回放只处理录制内的指令。此脚本不会安装 Wine、配置网络或启动联机服务。

脚本为这个进程移除显示环境变量，禁用 Wine 的 D3D9、D3D11、DXGI 和 OpenGL 模块，不修改系统设置。启动器仍使用游戏原有的部分初始化代码，Wine 可能报告创建托盘或窗口失败。用退出码和最后的 `CLOCK`、`MATCH` 判断结果。脚本会核对每一帧和每帧的 64 个分组，校验从第 0 帧开始接管，并检查绘制和位图请求计数在模拟期间没有增加。空平台对 `LoadImage` 只返回占位对象。脚本单独报告占位请求次数，使用 `check_replay.py --headless-log 日志路径 --strict-images` 可额外要求占位请求也为零。

## 无头录制、写档和重启

准备由 TABMP 的 `TABMP_Rec` 槽生成的 `session.zxsav` 和 `session.zxcheck` 副本。游戏会检查存档槽名，直接改名单人原版存档可能无法读取。使用单独的测试账户和 Wine 前缀，确保没有其他进程使用同一存档槽。下面的命令需要 Python 3.9 或更高版本和本次更新的诊断 DLL。普通版和只有回放功能的旧诊断包不支持此实验。

```bash
export WINEPREFIX=/home/probe/prefix
python3 -B roundtrip.py /home/probe/game /home/probe/recordings/drawcall /home/probe/results --ticks 900 --resume-ticks 300
```

脚本在输出目录新建私有子目录，复制输入存档对，先后启动四个独立的游戏进程。

1. 第一段按正常节拍录制。机器人从第 15 帧后开始，每隔 45 帧依次尝试移动、建造和训练或研究。每次按当前可用单位、地块、资源和命令决定能否下单。只有进入游戏命令分发的 HUD 操作才计数，放置失败仍可能计入派发次数。
2. 在最后一帧之后暂停，处理延迟校验和待完成的物理计算，保存观测快照，再调用游戏存档函数。文件对写到暂存目录，两个文件均通过大小检查后才发布到 `initial/checkpoint`。输入录制目录不会被写入。
3. 第二个进程加载第一段开局，快速回放指令。核对每帧的状态与 64 组校验值、HUD 指令的帧号、玩家、类型和序号，以及最后一次物理计算完成后的快照。
4. 第三个进程加载新写出的原生存档，记录读回时的状态，再录制第二段并写档。第四个进程回放第二段。每段录制有独立的模拟种子。跨段比较使用第一段写档前与第二段刚开始时的快照，不把两个独立种子的帧序列混作一次连续模拟。

| 退出码 | 含义 |
| --- | --- |
| 0 | 两段回放和原生读档的观测快照均一致 |
| 1 | 启动、录制、数据完整性或回放校验失败，查看输出目录下对应步骤的日志 |
| 2 | 输出 `DRIFT` 时，两段回放分别通过，原生读档快照存在差异。命令行参数错误也使用退出码 2，此时会输出用法 |

快照由 `Checksum.Serialize` 编码，包含实体编号、类型、坐标和校验模块读取的全局字段。匹配仅覆盖这些观测项，不能证明引擎内部的全部状态一致。没有派发 HUD 指令的录制会被拒绝。输出目录含存档、日志与录制，不要提交到仓库。

## 同一局在中途重启

用 `roundtrip.py` 产生的 `initial` 目录作为输入。即使原生读档出现 `DRIFT`，也可以用第一段已经完整录制的 900 帧。保留原始的 `probe-saving.bin`、指令和校验文件。只使用自己生成的同一版本测试文件，诊断工具不接收网络提供的检查点。

```bash
export WINEPREFIX=/home/probe/prefix
python3 -B continuation.py /home/probe/game /home/probe/results/roundtrip-示例/initial /home/probe/results --split 300
```

`--split N` 指定恢复后要模拟的第一帧。帧号从 0 开始。脚本仅支持按帧排序的阶段 0 移动和 HUD 执行指令。第 N 帧之前和第 N+8 帧起都要有指令。脚本在私有目录启动三个独立进程，使用相同种子和原始指令字节。

1. `capture` 回放到第 N−1 帧，处理延迟校验并暂停。核对每帧总校验和 64 个分组。保存原生文件对和实体、静态墙、地图、全局值、时钟、市长轮次及寻路缓存。若有未完成的延迟任务或寻路请求，此次取样失败。
2. `resume` 从中途存档及补充数据恢复。诊断副本为引擎的 AI 行为树创建接收对象，并恢复物理插值时间和更新计数。先独立计算并比较边界快照，再回放第 N 至 N+7 帧。只有连续 8 帧的总校验和所有分组都通过后，才读取 `tail/commands.bin`。验证期内发生的历史操作只从 `proof/commands.bin` 读取一次。工具检查绝对帧号，拒绝缺失、多余或顺序错误的记录。
3. `recover` 从原始开局和前段指令重建第 N 帧之前的状态，执行同样的复核。此路径单独运行，无需读入中途存档。每条通过复核的路径还须匹配全部后续帧、指令派发顺序和未中断录制的最终快照。边界快照和最终快照只用于比较。

| 退出码 | 含义 |
| --- | --- |
| 0 | 两条恢复路径均与未中断录制一致 |
| 1 | 启动、数据、命令、边界或回放等检查失败，保留日志供诊断 |
| 2 | 输出 `resume REJECTED` 和 `recover MATCH` 时，连续验帧拒绝了中途存档，从开局重放通过。用法错误也返回 2 |

`clock` 记录模拟循环时间。`wall` 包含该进程的启动、读档、模拟和校验。两项都属于离线实验。测试未运行联机房间，不能直接推算玩家失步时的等待时间。本版 `clock.bin` 的格式版本为 2，必须用本版重新生成中途检查点。原始 `--record` 录制仍可复用。

## 实验模式

实验副本读取进程环境变量 `TABMP_ENGINE_PROBE`。独立时钟只用于带 `--auto --unattended` 和正数 `--max-ticks` 的离线测试。除录制模式外使用 `--replay`。测试期间不要使用实时输入、随机相机或禁止自动退出。常规安装包不识别该变量。

| 模式 | 行为 |
| --- | --- |
| 未设置 | 回放保持常规绘制。以 `--record --continue` 启动时使用下面的局部绘制对照 |
| `clock` | 保留桌面平台初始化，载入后在游戏线程接管原有逻辑驱动 |
| `headless` | 以空平台执行启动和读档，接管后沿用 Mod 的每秒 30 帧节拍 |
| `headless-authority` | 由 `authority.py` 或 `room.py` 启动。通过回环连接独立引擎 |
| `desktop-authority` | 由 JoinRoom 启动，保留窗口并按已收到的帧推进 |
| `headless-seat` | 由 JoinRoom 启动，使用空平台验证同一条客户端路径 |
| `headless-benchmark` | 通过 `benchmark.py` 单独运行权威引擎，对照同一份服务器指令与逐帧结果 |
| `headless-warm-projectile` | 离线回放加 `--warm-projectile`，在第 0 帧前初始化投射物模板。如果预热改变了 `NextId`，立即停止 |
| `headless-record` | `run-headless.sh` 的 `--record` 分支使用固定机器人种子 451、`--record --continue` 和一个仅含存档对的新目录 |
| `headless-capture`、`headless-resume`、`headless-recover` | 由 `continuation.py` 准备输入并启动，依次取样、验证中途存档、验证从开局重放的结果 |
| `clock-fast`、`headless-fast` | 两种模式的不限速回放，用于检查追帧余量 |

投射物预热默认关闭，只用来比较模板首次创建的时机。请将同一次录制复制两份，用普通回放和 `--warm-projectile` 分别验证。工具不会改写编号或补生成缺失的历史指令。没有指令文件时，只能对照无输入模拟和已有校验记录，无法确定历史偏差的原因。

加载阶段仍会经过场景回调，空平台只接收并统计绘制请求，不创建图形设备。小地图加载必须收到有尺寸的位图，工具返回空白内存位图。模拟阶段由游戏主线程直接驱动 `Driver.OnFrame` 并等候异步逻辑结束。限时房间使用独立入口，尚无常驻大厅或服务端存档轮换。不能从回放速度推断多人和后期性能。

**资源范围。** 实验使用低画质，游戏账户配置 `Documents/My Games/They Are Billions/Configuration.txt` 中的 `TextureQuality` 设为 `LQ`。测试地图在全部移走图像数据后未能通过小地图生成。保留实际使用的 27 个图像数据文件和其余索引、动画与关卡后，前 900 帧校验通过。此列表只适用于这份录制。复测其他地图时请使用自己的完整安装副本。

## 制作独立的测试副本

在已有编译依赖的 Windows 工作区中，先按仓库说明用自己的游戏生成 `refs\DXVision.woven.dll`。随后从仓库根目录运行以下 PowerShell 命令。

```powershell
$lab = python tools\EngineProbe\prepare.py
if ($LASTEXITCODE -ne 0) { throw '生成副本失败' }
dotnet build (Join-Path $lab 'mod\TABMP.LS2.Launcher\TABMP.LS2.Launcher.csproj') -c Release
if ($LASTEXITCODE -ne 0) { throw '测试副本构建失败' }
$exe = Join-Path $lab 'mod\TABMP.LS2.Launcher\bin\Release\net48\They Are Billions Unofficial Multiplayer Mod.exe'
dotnet build tools\EngineProbe\JoinRoom.csproj -c Release -o (Split-Path $exe)
if ($LASTEXITCODE -ne 0) { throw '席位入口构建失败' }
```

`prepare.py` 在 `dist` 中新建有独立名称的源码副本，只在副本的启动路径安装诊断代码。编译仍引用本机已有的引擎。云主机试验直接在隔离容器中用 Roslyn 编译相同的补丁和启动入口。不要把实验 DLL 覆盖到玩家目录。

## 开局对照

1. 使用单独的测试账户或 Wine 前缀，将 `$game` 指向游戏目录，准备两个新的录制目录。把同一份联机开局快照的 `session.zxsav` 和 `session.zxcheck` 分别复制进去。保留原名。每次录制都会写入目录及测试账户的临时存档槽，勿传入正在使用的存档或录制目录。
2. 用普通启动器和诊断启动器分别运行下面的命令，每次将 `$run` 设为不同的副本。两次都使用同一套游戏配置和窗口尺寸。云主机使用 Xvfb、CPU 软件渲染、低画质，容器断网。

```powershell
& $exe --auto --unattended --game-dir $game --window 800x600 --record --continue $run --no-draw-trace
```

3. 出现录制提示后按空格解除暂停。测试副本从第三个逻辑帧完成后，在当前地图运行期间跳过 `RenderScene` 内的 `DrawScene` 调用，画面可能停留在此前的帧。必须同时看到 `SCENE PROBE skipped`、`paused=False` 和持续增加的 `tick`。暂停时应恢复绘制。测试期间不下令。等待时间要给启动、载入和采样边界留出余量。
4. 使用 Python 3 运行 `python tools/EngineProbe/rates.py --intervals 60 实验.log`。用 `--intervals 6` 算一分钟。收集完样本，在暂停前复制一份日志。工具按末尾连续的 10 秒统计区间计算逻辑帧差和真实时间差。遇到暂停、帧号停滞或倒退、相邻时间差超出 8～12 秒时重新计数。约 10 秒一次的状态采样无法排除区间内更短的停顿。每段 `stats+` 的最大耗时是单次逻辑计时，未含全部渲染及等待。
5. 若同目录有同名 `.mem.tsv`，工具也会统计整份资源样本。每行依次为采样时间、平均占用逻辑核数、匿名内存 MiB、交换占用 MiB，用制表符分隔，无表头。试验使用容器 cgroup 的 CPU 时间增量和 5 秒间隔采样。匿名内存不含文件缓存，采样峰值也可能漏掉瞬时峰值。

## 验证回放

两次独立的 `--continue` 会生成不同随机种子。用保留正常绘制的普通启动器读取**跳过绘制那次**的录制目录。这里 `$regular` 是普通启动器路径。

```powershell
& $regular --auto --unattended --game-dir $game --window 800x600 --replay $run --max-ticks 900 --ticks-per-frame 6 --no-draw-trace
```

检查 `replay-*` 下的 `report.txt`、比较帧数与录制中对应的 `hashes.bin`。发生偏差时记录首次不一致的帧，并用常规录制和常规回放做对照。无操作录制只能检查这段模拟在现有校验范围内的一致性。仍需有玩家指令、后期尸潮、异构客户端和真实联机测试。
