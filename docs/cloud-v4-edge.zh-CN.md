# 可选的第二台分发服务器

适用于主机上行有限、另有高带宽 Linux 节点的多人房。游戏服务器继续负责开房、席位、所有游戏规则和存档。分发机可转发游戏和入场连接，无需游戏文件和开房权限。两台机器为同一局的游戏数据复用一条双向 TLS 连接。多个玩家要接收同一段内容时，游戏主机可引用近期已经发过的数据，分发机还原后分发给各席。没有匹配到的内容按原样传输。不同席位的输入独立送回游戏主机。

公网模式下，玩家连分发机，分发机主动连游戏主机。两段都使用 TCP 25565，游戏状态沿原连接反向返回。游戏主机发起的配对连接只走 NetBird。房主用原 SSH 连接管理房间和存档。已部署的节点可直接查看[连接方向和端口](#排查分发延迟)。

## 部署前确认

- 房间号邀请已在主机上单独可用。两台主机可以通过 NetBird IPv4 互通，已核对各自 SSH 主机指纹。两端运行同一版本的 `tools/EngineProbe`，使用 Python 3.11 或更新版本及 OpenSSL。示例使用 systemd。
- 分发机需要一个固定的公网 IPv4、对应的本地网卡 IPv4 和固定的 NetBird 地址。主机也需要固定的 NetBird 地址。内网地址须在 `100.64.0.0/10` 内。
- 默认 TCP 25566 只在分发机的 NetBird 网卡等待游戏主机。只给游戏主机开放该路径。默认 TCP 25565 用于玩家，按需为玩家设置 NetBird 策略、公网入站规则和本机防火墙。两台机器可使用相同的玩家端口。无需修改原服务器的房间号地址。
- 选择受信任的分发机。它会终止玩家的游戏 TLS 连接并转送游戏数据。开启下文的房间号入口时，邀请请求和席位包由启动器与原服务器之间的另一条 TLS 连接保护。房间席位及票据文件应保持私密，禁止放入客户端压缩包或公共仓库。

## 准备身份和服务

在两台机器的源码 `tools/EngineProbe` 目录使用 Bash。先设置三个变量。脚本会要求填写实际 IPv4，常用的文档示例地址会被拒绝。

```bash
read -rp '分发机公网 IPv4 > ' EDGE_PUBLIC
read -rp '分发机 NetBird IPv4 > ' EDGE_NB
read -rp '游戏主机 NetBird IPv4 > ' ENGINE_NB
```

在游戏主机上，用平时开房的账号执行。将安装根目录改为实际路径。现有的 `room-edge-v4` 目录会让初始化中止。

```bash
ROOT="$HOME/tabmp-check"
test -d "$ROOT/tools" &&
bash init-edge.sh engine "$ROOT/tools/room-edge-v4" "$EDGE_PUBLIC" "$EDGE_NB" "$ENGINE_NB" 25565 25566
```

在分发机上，以管理员身份进行首次安装。以下命令假设服务名、目录、账号和配置文件都未占用。已有安装请先停房和备份配置，升级程序文件时保留配对目录。网卡地址填写机器上实际绑定的本地地址，云服务商往往会将公网 IPv4 映射到这个地址。

```bash
set -eu
read -rp '分发机公网网卡对应的本地 IPv4 > ' BIND
python3 -c 'import ipaddress,sys; a=ipaddress.IPv4Address(sys.argv[1]); assert not (a.is_unspecified or a.is_multicast or a.is_loopback)' "$BIND"
test ! -e /etc/default/tabmp-edge
test ! -e /etc/systemd/system/tabmp-edge.service
test ! -e /opt/tabmp-edge
test ! -e /var/lib/tabmp-edge
useradd --system --user-group --home-dir /var/lib/tabmp-edge --shell /usr/sbin/nologin --no-create-home tabmp-edge
install -o root -g root -d -m 755 /opt/tabmp-edge
install -o tabmp-edge -g tabmp-edge -d -m 700 /var/lib/tabmp-edge
install -o root -g root -m 644 edge_link.py edge_codec.py /opt/tabmp-edge/
install -o root -g root -m 644 tabmp-edge.service /etc/systemd/system/
(umask 077 && set -C && printf 'TABMP_EDGE_BIND=%s\n' "$BIND" > /etc/default/tabmp-edge)
runuser -u tabmp-edge -- bash -s -- gateway /var/lib/tabmp-edge/room-edge-v4 "$EDGE_PUBLIC" "$EDGE_NB" "$ENGINE_NB" 25565 25566 < init-edge.sh
```

在已核对过 SSH 指纹的管理机上交换**公有证书**。下面使用 `engine-ssh` 和 `edge-admin` 分别表示开房账号和分发机管理员的 SSH 别名。只有 `cert.pem` 需要离开各自机器。请确认游戏主机的目录与实际路径一致。

```bash
set -euo pipefail
proof=$(mktemp -d)
scp engine-ssh:tabmp-check/tools/room-edge-v4/cert.pem "$proof/engine.pem"
scp edge-admin:/var/lib/tabmp-edge/room-edge-v4/cert.pem "$proof/edge.pem"
openssl x509 -noout -subject -dates -fingerprint -sha256 -in "$proof/engine.pem"
openssl x509 -noout -subject -dates -fingerprint -sha256 -in "$proof/edge.pem"
ssh engine-ssh 'set -eC; cd ~/tabmp-check/tools/room-edge-v4; umask 077; cat >peer.pem' < "$proof/edge.pem"
ssh edge-admin 'set -eC; cd /var/lib/tabmp-edge/room-edge-v4; umask 077; cat >peer.pem; chown tabmp-edge:tabmp-edge peer.pem' < "$proof/engine.pem"
```

两端的身份目录权限为 700，文件权限为 600，均由运行程序的账号持有。用 `openssl x509 -noout -enddate -in cert.pem` 查看证书有效期。在分发机上启动服务。

```bash
systemd-analyze verify /etc/systemd/system/tabmp-edge.service
systemctl daemon-reload
systemctl start tabmp-edge
systemctl is-active tabmp-edge
ss -Hlt '( sport = :25565 or sport = :25566 )'
```

空房应只见内网控制端口。建立带房间号的多人房，观察主机本局目录的 `public.log` 和分发机的 `journalctl -u tabmp-edge`。出现 `EDGE link ready` 后，由房主用 SSH 自动取票执行「只检查连接」。队友通过房间号加入时，在预检通过的消息或本局日志 `SEAT ROUTE` 中核对线路。结束测试房间，确认分发机两个玩家入口都已关闭。验证完可在分发机执行 `systemctl enable tabmp-edge` 启用开机启动。

## 可选的双段公网连接

玩家优先连分发机的公网地址。还可以让分发机在开房时主动连接游戏机的公网地址，两段持续传输都走公网。开房时依然需要两台机器先通过 NetBird 相互验证身份。两台机器须使用同一个玩家端口，并且各自通过固定公网 IPv4 访问对方。以下以 TCP 25565 为例。

1. 分发机对玩家开放 TCP 25565。游戏机对分发机的公网 IPv4 开放 TCP 25565，并保留玩家原来的取票与直连权限。身份验证使用的 TCP 25566 仍只在 NetBird 内开放。
2. 在游戏机和分发机各自的私有 `room-edge-v4` 目录，用该端运行账户创建权限为 600 的 `engine-public` 文件。两份文件都只写同一个**游戏机公网 IPv4**，不带端口。分发机的目标来自本地配置。远端请求中的地址仅用于相等性检查。
3. 确认没有活动房间，再重启分发服务。开一个带房间号的多人房，在两端日志核对 `EDGE data path=public`。房间内各玩家的 `SEAT ROUTE` 仅代表他们各自连接分发机的线路。两者都显示公网才说明两段都使用公网。

游戏机仅在发布邀请前等待本次反向连接，并核对来源、双向 TLS 身份和房间验证信息。成功后关闭临时协调连接。公网连接失败、目标配置不一致或未启用时使用 NetBird 分发。房间已经开始后，若两机公网连接中断，服务会用 NetBird 恢复分发，玩家可能需要重连。两机均不可达时仍保留原有游戏机直连。要停用第二段公网，在空房时移走两端的 `engine-public` 文件并重启分发服务。

## 让队友通过分发机领取席位

两端更新为同一版程序后，可以让队友从检查房间号、下载开局副本到正式入场都先连接分发机的同一个公网端口。请保持游戏主机的 `RoomServer.txt` 不变。房主仍通过 SSH 管理游戏主机。

1. 先更新分发服务。在游戏主机的安装根目录以开房用户运行下面的第一条命令。不要在有活动房间时替换程序。
2. 在构建机设置 `TABMP_ROOM_SERVER_CONFIG` 后，将环境变量 `TABMP_ROOM_ENTRY_PUBLIC` 设为分发机的公网 IPv4，再构建带云端房间的整合包。第二段命令假定已在构建机填好上文的 `EDGE_PUBLIC`。命令行打包工具也支持 `--entry-public`。构建只给客户端增加 `CloudRoom/RoomEntry.txt`，里面只有一个公网 IPv4 和换行符。
3. 新房就绪后，队友选「房间号加入」并点「只检查连接」。看到「入场线路为公网分发」才表示这次检查经过分发机。游戏数据线路需另行核对。

```bash
(umask 077 && set -C && printf '1\n' > tools/room-edge-v4/entry-enabled)
```

```bash
export TABMP_ROOM_ENTRY_PUBLIC="$EDGE_PUBLIC"
./build.sh --with-cloud-room
```

启动器先发送固定的入场标记，得到确认后才与游戏主机建立 TLS，继续核对原证书。分发机把接收到的连接地址交给主机，原有失败次数限制对两条线路合并计数。最多同时转发 6 个入场请求。每个请求单独限制在途数据量，席位包不参与游戏数据压缩和共享。主机仍需给每名队友单独发送开局数据。两机启用公网回连时，开房后可在两台服务器上看到 `EDGE data path=public`。公网回连中断且已恢复组网连接时，分发机也能通过该连接接收入场请求。

入口缺失或建立连接失败时，启动器在发送房间号及密码前可回退到游戏主机。密码错误或无空位时直接显示结果。要保留直连回退，请继续允许玩家访问游戏主机原端口。移走客户端的 `RoomEntry.txt` 可恢复直连取票，无需修改游戏连接。未启用此项的服务器仍支持旧的直连入场。

### 队友下载中断时

分发机向队友发送入场数据时，等每块数据写入系统套接字后再通知游戏主机继续发送。写入连续 15 秒无进展才中断该下载。游戏和房间控制流仍使用原有超时。

队友首次收到完整的席位号和文件长度后，下载中断会在原线路建立新的 TLS 连接。主机核对房间号、密码、同一客户端的有效预约、文件版本与偏移。匹配时只发送剩余内容，启动器对合并后的整份 ZIP 核对 SHA-256。该过程最多增加 7 次连接，所有尝试共用首次下载的 7 分钟期限。无有效预约、席位已入场或文件已更换时停止续传。首次领取请求不会自动重复提交。无需为续传另开端口。

## 避免保存时占满上行

在 5 Mbps 左右的游戏主机上，可用开房账号在安装根目录执行以下命令，把游戏中的每次拉档限制到约 1 Mbps。同一人连续保存会依次传输。多条并行 SSH 下载分别限速，其他软件的下载不受此设置影响。

```bash
(umask 077 && set -C && printf '1000\n' > tools/room-edge-v4/archive-kbps)
```

只放一个十进制正整数，单位为千比特每秒，文件权限为 600。此设置同时适用于保存后自动取回和手动取回最近存档。房间关闭后恢复全速。对接近 900 秒超时的大存档会按大小提高最低发送速率。未配置时按原速度发送。此选项只改变 SSH 发送速度，游戏自身创建存档的时间仍取决于地图规模和服务器性能。

<a id="v442-的带宽和补传"></a>

<a id="v443-的带宽和补传"></a>

<a id="v444-的带宽和补传"></a>

<a id="v445-的带宽和补传"></a>

<a id="v446-的带宽和补传"></a>

<a id="v447-的带宽和补传"></a>

<a id="v448-的带宽和补传"></a>

<a id="v449-的带宽和补传"></a>

<a id="v4410-的带宽和补传"></a>

## v4.4.11 的带宽和补传

### 上行只有 5 Mbps 时怎么设置

房主和队友保留默认分发。房间主机将公共内容去重后发给分发机，每位玩家各自接收一份完整状态。主机在收到延迟确认时仍执行原有的恢复流程。各玩家的网络和分发机出口仍会影响体验。

在游戏主机私有的 `try-room-v4411w.sh` 中，找到 `export TABMP_EDGE_UPLINK_KBPS`。例如游戏主机公网**上行**是 5 Mbps，把该行设为

```bash
export TABMP_EDGE_UPLINK_KBPS=${TABMP_EDGE_UPLINK_KBPS:-5000}
```

源码默认值为 0，沿用系统控制。启用 5000 时，游戏主机在共享连接上按去重后的报文计费，总发送预算约 4.4 Mbps。游戏正在发送状态时，所有同时进行的席位下载合计目标约 1 Mbps。房间等待玩家时，下载可以使用更多空闲带宽。支持内核限速的 Linux 另为这条 TCP 连接设置约 4.68 Mbps 的发送上限。主机日志中的 `uplinkKbps`、`gameBudgetKbps`、`liveEntryKbps` 和 `kernelPacing` 可核实实际配置。游戏状态流量超过预算仍会积压。SSH 取档用上节的设置单独控制。

### 分发机如何补传

升级前先保存并关闭房间，备份分发机的程序，更新同一版本的 `edge_link.py` 和 `edge_codec.py`，保留身份目录和地址配置。重启 `tabmp-edge` 后再开房。旧客户端仍能使用原来的单连接模式。

- 每席按需建立两条到同一个分发地址的 TLS 连接，沿用原有 TCP 游戏端口和证书校验。第二条连接需要第一条连接签发的一次性凭据，不会另占引擎席位。指令、投票和游戏确认仍只通过主连接上行。
- 分发机仅在内存中为这一席保留最近最多 1 MiB、768 段游戏下行数据。跳过前 1,024 字节，邀请请求和取票不进入该缓存。健康线路交换进度，发现缺口时一次最多补 96 KiB，每次都需等该席位确认。主路追上后停止连续补发。
- 客户端按字节偏移合并连续数据，忽略迟到的重复部分。副连接失效后主连接可以继续，主连接中断仍由原有回席逻辑处理。若两个连接同时拥堵、整条线路中断或游戏主机上行受阻，副连接不能补出尚未到达分发机的状态。
- 客户端日志中的 `EDGE REPAIR ready` 表示补传连接已建立。`recoveredBytes` 仅统计抢先送达并实际使用的字节，分发机断开时的 `repair channel` 则统计发出的副本，两个值可能不同。若需比较单连接，在启动客户端前设环境变量 `TABMP_EDGE_REPAIR=0`，下次启动前清除即可。该选项保持原有分发线路。

## 排查分发延迟

启用双段公网和房间号入口后，按下表核对连接。箭头表示**谁主动发起 TCP 连接**。建立连接后，游戏主机沿同一条连接发回状态，分发机再发给各个玩家。

| 连接方向 | 目标端口 | 什么时候需要 |
| --- | --- | --- |
| 玩家 → 分发机公网 | TCP 25565 | 多人房的邀请校验、领取队友席位和游戏数据 |
| 分发机 → 游戏主机公网 | TCP 25565 | 两台服务器之间的公网连接。若游戏主机限制来源，需包含分发机的公网出口地址 |
| 游戏主机 → 分发机 NetBird 地址 | TCP 25566 | 开房配对，以及公网回连不可用时的组网线路。只在内网放行 |
| 玩家 → 分发机 NetBird 地址 | TCP 25565 | 游戏线路回退到 NetBird 分发时使用。需要玩家已加入组网并获准访问 |
| 玩家 → 游戏主机公网 | TCP 25565 | 单人房、手动直连和回退。保留这些用途时，原有玩家来源也需要放行 |
| 房主 → 游戏主机 | 已有的 SSH 端口 | 房主管理房间、领取自己的席位和上传下载存档。队友无须 SSH |

先等带房间号的多人房就绪，确认分发机日志出现 `room ready`。关房后分发机停止监听玩家端口，此时测试 TCP 25565 失败是正常现象。若玩家连不上，分别检查分发机本机的入站规则和云防火墙。若玩家显示「公网分发」，房主窗口仍显示两台服务器走 NetBird，请检查分发机到游戏主机这一行。无需向公网开放 TCP 25566。

在 Linux 提供 TCP_INFO 时，v4.2 的两个发送端分别约每 200 毫秒采样一次，每 4 秒汇总，连接退出时补报。两端可以分别升级，旧程序每 4 秒只采样一次。可以按出现停顿的时间对照以下两处。

| 日志位置 | 发送方向 | 查看字段 |
| --- | --- | --- |
| 游戏机本局的 `public.log` | `engine-to-edge` | 游戏机发往分发机，通常只有一条连接 |
| 分发机的 `journalctl -u tabmp-edge` | `edge-to-player` | `path=public` 为公网，`path=netbird` 为组网，`channel` 是本次连接编号，重连会变 |

`retrans` 为汇总窗口内重传的 TCP 段数，`total` 为本条连接的累计值，`unsent` 为窗口结束时尚未送出的 TCP 字节数。`peakUnsent` 为窗口内采到的最高待发字节数，`peakSrttUs` 为该段 TCP 平滑往返时间的采样峰值，单位为微秒。客户端的主机 RTT 则覆盖完整的游戏往返路径。

发生重传、待发量达到 16 KiB、平滑往返时间达到 150 毫秒、采样间隔达到 500 毫秒或从异常恢复时记录。持续有流量但没有异常时约每分钟输出一次基线。`utcMs` 为窗口结束时的 Unix 毫秒时间戳，`intervalMs` 为窗口长度，`maxSampleGapMs` 为最长采样间隔。`sentBytes` 和 `kbps` 包含 TLS 开销和重传，旧内核缺失相应统计时为 -1。内核未提供待发字节计数时待发量显示 0。若第一段正常、第二段只有一路长时间积压，先检查该玩家到分发机的线路。

### 有人追帧时怎么看分发是否积压

游戏主机和分发机在每次建立数据连接时，通过双向 TLS 的 ALPN 协商两端可用的缓存大小。主机记录 `EDGE historyMiB=4` 时，两台机器可引用最近至多 2,048 个数据块，合计上限 4 MiB。协议名为 `tabmp-edge-4m-v1`。若一端较旧或不支持 ALPN，双方继续使用原来的 512 块、1 MiB 上限。旧版主机不会输出这条日志。缓存用于复用各席相同的游戏数据，断开后重新建立。无需开放新端口，也无需玩家配置。

每席单独排队。分发机检测到某席下行队列中已有 16 块时，可将该席尚未写出的游戏数据合并为最多 32 KiB 一块。不会等待下一块，也不会合并入场下载。单席仍有 384 块和 2 MiB 两个队列上限，达到上限后继续增加负载可能导致该席连接中断。日志中 `queue-drop=bytes` 或 `queue-drop=records` 说明触发了哪个限制，`queued` 和 `blocks` 是当时的字节和块数，`merged` 是该席累计合并次数。其他玩家继续使用各自的队列。

两端的转发程序都分批处理数据。一次连续读到 64 条或累计 256 KiB 后，程序会让写入任务处理已经收到的消息。若游戏主机日志里出现 `edge-to-engine channel=… queue-drop=…`，表示玩家发给游戏主机的那条队列已满。此时应检查回程和游戏主机的读取情况。连接编号按到达顺序分配，不能当作席位号。

### 按发送端选择拥塞控制

默认沿用系统选项。若管理员已让普通用户可以选用 BBR，可在相应机器的私有 `room-edge-v4` 目录放置一个名为 `tcp-congestion` 的普通文件。内容为 `bbr`，文件由该端运行账号持有，权限设为 600。游戏机在下次开房时读取，分发机在服务启动时读取。只在空房期间重启分发服务。两端可分别设置。

该选项只作用于已验证的游戏发送连接，不修改系统默认值。日志显示 `BBR enabled` 表示内核接受了设置，`BBR unavailable` 表示沿用系统默认。选项损坏或权限错误时也会沿用默认。将文件内容改为 `system` 可在下次加载时停用。是否有效取决于两段线路，建议使用相同地图、人数和时间长度对照确认延迟与重传记录。

## 使用和回退

- 单个分发实例同时服务一个房间。分发节点没上线、配对失败或端口占用时，发起房间会保留原有直连入口。房间就绪后再恢复分发机，先前仅含直连线路的席位需等下一局才能使用新线路。
- 分发服务中断会断开经过它的连接。主机尝试重建分发链路。客户端重新连接时依次尝试公网分发、NetBird 分发、原服务器直连。遇到长时间中断时按[重返流程](cloud-v4.zh-CN.md)操作。
- 若要停用，在结束所有测试房间后移走主机的 `tools/room-edge-v4` 私有目录并在分发机执行 `systemctl disable --now tabmp-edge`。不要把旧配对文件留在发布目录内。重新启用时恢复相同路径、所有权和权限。轮换证书时在两台机器上各建一套新身份，重新交换证书后再开房。
