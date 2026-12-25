# TABMP 云端帧同步和多人指令转发

适用于 TABMP 0.20.2、协议 10 的 3～8 人合作模式。一台云主机运行一个房间。房主和队友继续使用同一版游戏 Mod。无需向云端复制游戏、存档目录或房间密码。

**内存修复和追帧实验版** 使用配套的 `TABMP-relay-catchup.4.zip` 时，解压和启动方式相同。游戏端统一使用 `0.20.2-catchup.5`，全队在 EXE 启动器左侧选择“失步处理 → 优先内存修复”或运行 `Start-Memory-Repair.cmd` 会在遇到单位差异时停在同一帧进行内存修复。选择后台追帧时，运行 `Start-Rolling-Checkpoints.cmd` 或 `Start-Background-Catchup.cmd` 都会优先在失步电脑上快修，前者还会启用检查点。已有 `catchup.1` 至 `catchup.3` 中继的房间可继续使用原中继。追帧通知到达后，云端切回普通转发，停止按旧名单提前分发空操作。下次全员重新同步时可以再次启用提前分发。详见实验源码的 `docs/memory-repair.zh-CN.md` 和 `docs/background-catchup.zh-CN.md`。

| 位置 | 运行程序 | 连接目标 |
| --- | --- | --- |
| 上海云主机 | `tabmp-relay-linux-amd64` 或 `tabmp-relay-linux-arm64` | 在自己的 NetBird IPv4 上监听两个 TCP 端口 |
| Windows 房主 | TABMP 启动器 + `tabmp-relay.exe` | 主动连云主机 27078，转给本机游戏 127.0.0.1:27077 |
| 其余 4～5 位玩家 | TABMP 启动器 | 加入云主机的 NetBird IPv4，端口 27077 |

## 5～6 人快速试用

1. 请先检查云主机、房主和所有队友均有自己的 NetBird IPv4。云主机只有 NetBird 管理服务时，需先作为 Peer 加入该网络。只在受信任的 NetBird 私网内测试。
2. 在 Ubuntu 云主机上解压 `TABMP-relay.zip`，进入解压目录运行 `bash start-sync.sh`。按提示填云主机、房主和其余队友的 NetBird IP。队友地址用英文逗号分隔。保留终端。
3. 房主在 Windows 上解压同一个包，双击 `tabmp-relay.exe`，输入云主机的 NetBird IP。保持助手运行，照常用 TABMP 开房，端口 27077。5 人局选 5，6 人局选 6。云主机不占名额。
4. 队友用同一版启动器加入云主机的 NetBird IP 和端口 27077。全员加载后在云端找 `Frame sync active: 6 players` 或相应人数。没有这行时，可能只启用了普通中转。

本模式由云端协调每个逻辑帧的输入。房主和每个玩家仍运行游戏引擎。云端等齐所有人的真实提交，确认收件人已有房主这一帧的提交及所有实际操作后，提前分发缺少的空操作记录，省去这部分消息等待房主回传的时间。任何玩家尚未提交时，云端继续等待。房主确认建造、移动和攻击等指令，仍负责存档和重载。

**适用场景**　房主上传较慢，或有玩家与房主之间的网络质量差、双方到上海的线路更稳定。中转多了一段网络路径，可能增加延迟。游戏模拟跟不上或各端算出的状态不一致时，帧同步无法单独解决这些问题。

**多人局部修复需要更新游戏端。** 原版 0.20.2 在 3 人以上模式出现 `the states differed from tick` 时仍会重新传档。全员使用本仓库带多人修复的 `0.20.2-stability.1` 游戏包后，房主会先尝试局部修复。云端和房主转发程序无需改配置。详见源码中的 `docs/party-repair.zh-CN.md`。

## 1. 准备 NetBird 地址

云主机本身需要作为一个 **Peer** 加入你们的 NetBird 网络。仅部署 Management、Signal 和 NetBird 内置 Relay 不保证这台机器已成为 Peer。分别在云主机和玩家电脑上执行以下命令，记录各自的 `NetBird IP`，填配置时去掉 `/16` 等前缀长度。

```sh
netbird status
```

如果云主机还没有客户端，请按 [Linux 客户端安装说明](https://docs.netbird.io/get-started/install/linux) 加入你自己的管理服务。自建用户可参考 [CLI 的管理地址设置](https://docs.netbird.io/get-started/cli)。在服务器上已有 Peer 时继续使用现有配置。

请仅在受信任的 NetBird 私网使用。按 [NetBird 访问策略说明](https://docs.netbird.io/manage/access-control/manage-network-access) 核对房主到云主机的 TCP 27078 和队友到云主机的 TCP 27077。无需在公网开放这两个端口。保留现有 NetBird 管理服务、STUN 和 Relay 的端口设置。

服务按连接来源 IPv4 核对名单。请使用各自的 NetBird 地址直接连接，避免经过会改写源地址的代理。程序只接受私有 IPv4、100.64.0.0/10 或测试用回环地址，拒绝 `0.0.0.0`。地址范围检查无法识别网卡归属，部署者要确认绑定的是 NetBird 网卡。房主链路依赖 NetBird 的身份和传输保护。游戏的握手由房主与队友完成，云端进程可读取转发的游戏消息，因此请只使用你信任的服务器。

## 2. 云主机先前台试跑

将 `TABMP-relay.zip` 放到云主机，解压到独立目录。以下命令在解压目录中运行。`uname -m` 为 `x86_64` 时选 `amd64`，为 `aarch64` 或 `arm64` 时选 `arm64`。

```sh
sha256sum -c SHA256SUMS
uname -m
chmod +x tabmp-relay-linux-amd64
./tabmp-relay-linux-amd64 server -sync \
  -bind 100.80.0.10 \
  -host-ip 100.80.0.20 \
  -players 100.80.0.21,100.80.0.22,100.80.0.23,100.80.0.24,100.80.0.25
```

以上地址都是示例。将 `-bind` 换成云主机地址，`-host-ip` 换成房主地址。`-players` 填允许加入的队友地址，用英文逗号分隔。示例为 1 位房主加 5 位队友。允许名单可以大于当局人数，实际开局人数由房主在启动器中选择。

看到 `TABMP relay listening` 和 `sync=true` 后保持终端打开。普通用户即可运行。服务端可用 `-game-port` 改队友连接端口，用 `-link-port` 改房主连接端口。省略 `-sync` 则只做普通中转。

## 3. 房主和玩家开局

1. 房主双击 `tabmp-relay.exe`，输入云主机的 NetBird IPv4 后回车。看到 `Relay connected` 后保持窗口打开。云主机应显示 `Host link ready`。
2. 房主在原启动器里选 Host，人数设为 5 或 6，端口 27077，关闭 UPnP，设置房间密码。第一次对比请保持共享基地、输入延迟和地图不变。启动游戏并等待队友。
3. 队友打开原启动器选 Join，手动填 **云主机的 NetBird IPv4**、端口 27077 和房间密码。原来的邀请链接会指向房主，使用它可能绕过云主机。
4. 云主机日志出现每位队友的 `Game start` 后再开始操作。使用已构建好的包时，房主和队友都无需安装 Go 或编译 C#。

房主也可以在 PowerShell 中显式指定端口。这里 `-game-port` 指房主本机 TABMP 的监听端口，`-link-port` 必须与云主机一致。

```powershell
.\tabmp-relay.exe host -server 100.80.0.10 -game-port 27077 -link-port 27078
```

结束测试时先在游戏内保存并退出，再关闭助手。下次开局时若想恢复直连，关闭助手并让队友填房主的 NetBird 地址。原 Mod 及其存档没有被助手修改。

## 4. 可选的 Linux 开机自启

前台试跑通过后，在本局结束时按 Ctrl+C 停掉前台服务。以下适用于有 systemd 的 Linux，示例以 x86_64 为例。首次安装时复制配置模板，编辑三行地址后启动。升级时保留已有的 `/etc/tabmp-relay.env`。

```sh
sudo install -m 755 tabmp-relay-linux-amd64 /usr/local/bin/tabmp-relay
sudo install -m 644 tabmp-relay.service /etc/systemd/system/tabmp-relay.service
sudo install -m 600 tabmp-relay.env.example /etc/tabmp-relay.env
sudoedit /etc/tabmp-relay.env
sudo systemctl daemon-reload
sudo systemctl enable --now tabmp-relay.service
sudo journalctl -u tabmp-relay.service -f
```

示例服务以动态非特权用户运行，将 Go 的调度并行度设为 2，内存软目标设为 512 MiB。网卡尚未就绪时会在 10 秒后重试。配置模板用 `SYNC_INPUTS=true` 开启帧同步。旧配置中没有该项时仍为普通中转。改名单或模式后在两局之间执行 `sudo systemctl restart tabmp-relay.service`。停用自启并关闭服务可执行 `sudo systemctl disable --now tabmp-relay.service`。

## 5. 验证效果与故障定位

服务端每分钟打印一次本次房主连接的累计值。`InputN` 是多人的每帧指令包，含空指令。`File` 是存档及开局状态文件。`uploads` 表示房主助手上传的完整消息数，`copies` 是请求分发的份数。`uplink` 包含房主端发往云端的游戏消息和转发头，`fanout` 是面向队友的游戏帧字节数。两者都不包括 TCP、NetBird 封装和重传开销。

`Frame sync totals` 每分钟报告一次。每位队友收到一帧完整输入算一次 `ready`。`earlyCopies` 是提前分发的空操作条数，`echoes` 是后续匹配并省略的重复消息条数。`ahead` 统计比普通中转更早凑齐输入、且已收到完整回传的次数。`meanLead` 是这些帧在云端平均提前凑齐的毫秒数，仅比较经同一台云主机的两条处理路径。它无法反映直连的速度、玩家帧率或游戏实际少卡了多久。

建议用相同存档、相同玩家和相同输入延迟分别跑一局直连和云端帧同步。对比等待玩家的时间、断线次数、重载耗时和 `DESYNC` 次数。200 Mbps 是峰值，实测还受房主上传、玩家下载和中继路径影响。

| 现象 | 检查方式 |
| --- | --- |
| 只有 `Game start`，没有 `Frame sync active` | 确认启动时显示 `sync=true`，使用 0.20.2 多人协议 10，所有队友都通过云端加入，房主仍在本机开房 |
| `Frame sync off` | 遇到换局、掉线、帧序异常或信息不匹配时回到普通转发。下次全员收到相符的名单和开局参数后再次启用 |
| `cannot assign requested address` | 对照云主机的 `netbird status`，检查它是否加入了网络，以及 `-bind` 是否为本机地址 |
| `Host link … unavailable` | 检查房主的 NetBird IPv4 与 `-host-ip`、27078 端口、访问策略和是否已有房主助手在线 |
| `Local TABMP is not listening` | 房主启动游戏进入 Host 模式，确认本机游戏端口 |
| 大厅查不到或密码被拒 | 检查加入者地址是否在名单内，确认房间密码。房主游戏看到的来源都是回环地址，反复输错密码会触发原版的共享限流，约一分钟后再试 |
| `slow receiver` | 对应连接积压过多，服务会断开这一路。检查该玩家到云主机的网络和实际带宽 |
| `DESYNC: player-list #3 … tick 91` | 表示名单第三个地址的校验值与房主在第 91 帧不同。名单序号和游戏内玩家编号可能不同。保留该局启动器 Diagnostics → Create bug report，继续查首次差异 |
| `Host link closed` | 房主助手每 3 秒尝试重连。中断时所有旧连接都会关闭，恢复后队友重新加入，可能触发全员读档 |

同一局中继只记录每条连接每次 Begin 之后首次发现的校验差异，比较窗口为最近 128 个逻辑帧。房主游戏的日志用于最终诊断。中继不会补造指令、修改校验值、替换掉线房主或绕过游戏重载。

## 实现与测试

队友的消息先交给云端，再由一条房主连接送至本地游戏。房主仍按原协议向每条本地连接写消息。助手把约 1 毫秒内内容相同且不改变各连接顺序的多人指令、校验值、存档文件和游戏日志合成一份，附上目标连接列表。云端负责分发，跳过已离开的连接。迟到的相同消息可通过缓存编号复用。房主本机的序列化工作仍然存在。

`-sync` 额外核对房主分配的玩家编号、名单、开局参数和连续的帧号。云端仅为提前分发保留最近 128 帧的空操作消息，逐个收件人核对前序输入。对应的房主回传与已送达消息逐字节相同才会省略。包含实际操作的消息和暂停、局部修复、存档等控制消息仍走原路径。

两端的内存缓存各自最多保存 1,024 条或 128 MiB 数据，按先入先出淘汰，房主链路关闭时释放。缓存淘汰后会重新上传。每个接收连接的写队列独立，有数量和字节上限。程序不将存档或玩家日志写入云主机磁盘。

开发者在源码的 `relay/` 目录中使用 Go 1.21 或更新版本。没有外部 Go 模块依赖，也不需要游戏引擎文件。

```sh
go test -race -cpu=2 ./...
go vet ./...
./build.sh
```

构建输出为仓库根目录下的 `dist/TABMP-relay.zip`。测试使用本机 TCP 和模拟的游戏消息，覆盖大厅、握手结果、5 人和 6 人帧同步、混合操作、缺帧、重复回传、缓存复用、校验差异、重载及重新连接。真实游戏和公网线路仍需单独验证。
