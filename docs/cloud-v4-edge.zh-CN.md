# 可选的第二台分发服务器

适用于主机上行有限、另有高带宽 Linux 节点的多人房。游戏服务器继续负责开房、席位、所有游戏规则和存档。分发机可转发游戏和入场连接，无需游戏文件和开房权限。两台机器之间复用同一条双向 TLS 连接。发给多个玩家的相同字节只需通过这条连接发送一次，其他内容逐字节原样传递。不同席位的输入独立送回原服务器。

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

入口缺失或建立连接失败时，启动器在发送房间号及密码前可回退到游戏主机。提交后遇到密码错误、无空位或下载中断，界面会报告结果。要保留直连回退，请继续允许玩家访问游戏机原端口。移走客户端的 `RoomEntry.txt` 可恢复直连取票，无需修改游戏连接。未启用此项的服务器仍支持旧的直连入场。

## 避免保存时占满上行

在 5 Mbps 左右的游戏主机上，可用开房账号在安装根目录执行以下命令，把游戏中的每次拉档限制到约 1 Mbps。同一人连续保存会依次传输。多条并行 SSH 下载分别限速，其他软件的下载不受此设置影响。

```bash
(umask 077 && set -C && printf '1000\n' > tools/room-edge-v4/archive-kbps)
```

只放一个十进制正整数，单位为千比特每秒，文件权限为 600。此设置同时适用于保存后自动取回和手动取回最近存档。房间关闭后恢复全速。对接近 900 秒超时的大存档会按大小提高最低发送速率。未配置时按原速度发送。此选项只改变 SSH 发送速度，游戏自身创建存档的时间仍取决于地图规模和服务器性能。

## 排查分发延迟

游戏机和分发机都需要各自的玩家端口。即便两台都使用 TCP 25565，游戏机开放该端口也只能说明玩家有机会从它领取席位。测试分发机的公网入口前，先确认带房间号的多人房正在开放，且服务日志有 `room ready`。从玩家电脑连接公网超时时，分别查看分发机本机的入站规则和云服务商的防火墙或安全组。TCP 25566 仍只通过组网供配对使用。

在 Linux 提供 TCP_INFO 时，两个发送端约每 4 秒采样一次，连接退出时再采样一次。可以按出现停顿的时间对照以下两处。

| 日志位置 | 发送方向 | 查看字段 |
| --- | --- | --- |
| 游戏机本局的 `public.log` | `engine-to-edge` | 游戏机发往分发机，通常只有一条连接 |
| 分发机的 `journalctl -u tabmp-edge` | `edge-to-player` | `path=public` 为公网，`path=netbird` 为组网，`channel` 是本次连接编号，重连会变 |

`retrans` 为两次采样间重传的 TCP 段数，`total` 为本条连接的累计值，`unsent` 为当时尚未送出的 TCP 字节数。内核未提供待发字节计数时该项显示 0。发生重传、待发数据达到 64 KiB 或从该积压恢复时才输出。没有日志也可能是采样间发生了短暂波动。若第一段正常、第二段只有一路长时间积压，先检查该玩家到分发机的线路。

### 按发送端选择拥塞控制

默认沿用系统选项。若管理员已让普通用户可以选用 BBR，可在相应机器的私有 `room-edge-v4` 目录放置一个名为 `tcp-congestion` 的普通文件。内容为 `bbr`，文件由该端运行账号持有，权限设为 600。游戏机在下次开房时读取，分发机在服务启动时读取。只在空房期间重启分发服务。两端可分别设置。

该选项只作用于已验证的游戏发送连接，不修改系统默认值。日志显示 `BBR enabled` 表示内核接受了设置，`BBR unavailable` 表示沿用系统默认。选项损坏或权限错误时也会沿用默认。将文件内容改为 `system` 可在下次加载时停用。是否有效取决于两段线路，建议使用相同地图、人数和时间长度对照确认延迟与重传记录。

## 使用和回退

- 单个分发实例同时服务一个房间。分发节点没上线、配对失败或端口占用时，发起房间会保留原有直连入口。房间就绪后再恢复分发机，先前仅含直连线路的席位需等下一局才能使用新线路。
- 分发服务中断会断开经过它的连接。主机尝试重建分发链路。客户端重新连接时依次尝试公网分发、NetBird 分发、原服务器直连。遇到长时间中断时按[重返流程](cloud-v4.zh-CN.md)操作。
- 若要停用，在结束所有测试房间后移走主机的 `tools/room-edge-v4` 私有目录并在分发机执行 `systemctl disable --now tabmp-edge`。不要把旧配对文件留在发布目录内。重新启用时恢复相同路径、所有权和权限。轮换证书时在两台机器上各建一套新身份，重新交换证书后再开房。
