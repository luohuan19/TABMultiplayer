#!/usr/bin/env bash
# Private one-room helper. Never export the local runtime, tickets, or game data.
set -euo pipefail
umask 077
cd "$HOME/tabmp-check"
export DOCKER_HOST=unix:///var/run/docker.sock
n=${1:-1}
ticks=${2:-1800}
usage() {
    echo '用法 bash tools/try-room-v4411j.sh [人数1-6] [帧数240-100000] [--public | --netbird 玩家IP [玩家IP ...]]' >&2
    echo '不限时开房请用云端房主窗口。' >&2
    echo "查看状态 bash tools/try-room-v4411j.sh --status" >&2
    exit 2
}
public_port=25565
room_status() {
    local active_id live_c opened cutoff now route cloud_state
    active_id=$(readlink current 2>/dev/null || true)
    if [[ ! $active_id =~ ^logs/room-[[:alnum:]]{8}$ || ! -f $active_id/container.id ]]; then
        if flock -n 9; then
            echo '当前没有已发布的房间。'
        else
            echo '云端房间正在准备或关闭。等待原窗口显示房间就绪或关闭即可。'
        fi
        return 0
    fi
    live_c=$(cat "$active_id/container.id")
    if [[ ! $live_c =~ ^[0-9a-f]{64}$ || "$(timeout 10 docker inspect --format '{{index .Config.Labels "tabmp.room"}} {{.State.Running}}' "$live_c" 2>/dev/null)" != "$active_id true" ]]; then
        echo "席位目录仍在，但房间容器未在运行。请检查 $active_id 的运行摘要。"
        return 0
    fi
    echo "已有云端房间，日志在 $active_id。无需重复开房。"
    if cloud_state=$(timeout 10 docker exec -u 1000:1000 -w /home/probe "$live_c" bash -c '
        [[ -d cloud && ! -L cloud && -f cloud/started && ! -L cloud/started ]] || exit 1
        if [[ -f cloud/abandoned && ! -L cloud/abandoned ]]; then echo closing
        elif [[ ! -e cloud/finished && -f cloud/voting && ! -L cloud/voting && -O cloud/voting &&
              $(stat -c "%s %h" cloud/voting) == "1 1" && $(<cloud/voting) == 1 ]]; then
            if [[ -f cloud/voting.empty && ! -L cloud/voting.empty && -O cloud/voting.empty &&
                  $(stat -c "%s %h" cloud/voting.empty) == "32 1" && $(<cloud/voting.empty) =~ ^[a-f0-9]{32}$ ]]; then
                echo voting_empty
            elif [[ -e cloud/finish.request ]]; then echo voting_finish; else echo voting; fi
        elif [[ ! -e cloud/finished && -f cloud/waiting.empty && ! -L cloud/waiting.empty && -O cloud/waiting.empty &&
                $(stat -c "%s %h" cloud/waiting.empty) == "1 1" && $(<cloud/waiting.empty) == 1 ]]; then
            echo waiting_empty
        else echo started; fi
    ' </dev/null 2>/dev/null); then
        case $cloud_state in
            closing) echo '房主已确认放弃本局未保存进度。正在保留此前的存档并关闭房间。' ;;
            waiting_empty) echo '全员离线，模拟已冻结。可重返上局、保存或结束房间，连续无人 10 分钟后会尝试保存并关房。' ;;
            voting_empty) echo '执政官投票中，当前无人在线。云端会保持等待。请从原电脑重返上局投票。如确需放弃未保存进度，仅房主可在管理窗口确认关房。' ;;
            voting) echo '执政官投票中。请在游戏内完成投票后再保存或结束房间。已退出的玩家可在原电脑重返上局。' ;;
            voting_finish) echo '已请求结束房间。请重返上局完成执政官投票，投票后云端将尝试保存并结束。' ;;
            *) echo '云端对局已开始。请使用房主窗口和本局存档 ID 查询状态。' ;;
        esac
        return 0
    fi
    if timeout 10 docker exec -u 1000:1000 -w /home/probe "$live_c" bash -c 'grep -q "AUTH START" active/room-*/tmp*/0/bin/logs/TABMP_replay*.log 2>/dev/null || grep -Eq "^[0-9]+," active/room-*/world-0/replay-*/progress.csv 2>/dev/null' </dev/null; then
        echo '对局已开始。原玩家若保留了回席资料，可在原电脑点击“重返上局”。'
        return 0
    fi
    if [[ ! -s $active_id/seat-1.zip ]]; then echo '未找到本局席位，请确认房间仍在等待玩家。'; return 0; fi
    opened=$(stat -c %Y "$active_id/seat-1.zip")
    cutoff=$((opened+600))
    now=$(date +%s)
    if ((now+30>=cutoff)); then
        echo '本局入场时间即将结束或已经结束，请等待本局关闭。'
        return 0
    fi
    route='自动 SSH 转发'
    if [[ -s $active_id/public.log ]] && grep -qx "PUBLIC $public_port" "$active_id/public.log" && [[ -n "$(ss -Hlt "sport = :$public_port")" ]]; then
        route="公网直连（TCP $public_port）或自动 SSH 转发"
    fi
    echo "席位已发布，预计约 $(date -d "@$cutoff" '+%H:%M:%S %Z') 截止入场，请预留游戏载入时间。"
    echo "打开 JoinRoom.exe，选择${route}，点击「只检查连接」确认席位可用。"
}
# Managed launches send only a fixed refusal code, never a different room's
# status. Keep standalone diagnostics for the operator using this script.
refuse_start() {
    if [[ -n ${TABMP_CLOUD_ID:-} ]]; then echo "$1"; else echo "$2"; fi
    exit 2
}
exec 9>>tools/room.lock
if [[ $n = --status && $# = 1 ]]; then room_status; exit 0; fi
if [[ ! $n =~ ^[1-6]$ || ! $ticks =~ ^(0|[1-9][0-9]{2,5})$ ]] ||
    (( ticks != 0 && (ticks < 240 || ticks > 100000) )); then usage; fi
if [[ $ticks == 0 && -z ${TABMP_CLOUD_ID:-} ]]; then usage; fi
if ! flock -n 9; then
    if [[ -n ${TABMP_CLOUD_ID:-} ]]; then echo TABMP_ROOM_BUSY; else room_status; fi
    exit 2
fi
nb=()
public_mode=0
public_ip=${TABMP_PUBLIC_IP:-}
if [[ ${3:-} == --public ]]; then
    [[ $# == 3 ]] || usage
    public_mode=1
    [[ -n $public_ip ]] || { echo '未设置公网地址。'; exit 2; }
    command -v openssl >/dev/null
    bind_ip=$(ip -j -4 addr show dev eth0 | python3 -c 'import sys,json,ipaddress; ip,=[a["local"] for iface in json.load(sys.stdin) for a in iface["addr_info"] if a["family"]=="inet" and a["scope"]=="global"];print(ipaddress.IPv4Address(ip))')
    if [[ -n "$(ss -Hlt "sport = :$public_port")" ]]; then
        refuse_start TABMP_PORT_BUSY "TCP $public_port 已被使用，未修改其他服务。"
    fi
elif (( $# > 2 )); then
    shift 2
    [[ $1 == --netbird && $# -le 7 ]] || usage
    shift
    if (( $# == 0 )); then usage; fi
    ip4=$(ip -j -4 addr show dev wt0 | python3 -c 'import sys,json,ipaddress; a,=[a["local"] for i in json.load(sys.stdin) for a in i["addr_info"] if a["family"]=="inet" and ipaddress.ip_address(a["local"]) in ipaddress.ip_network("100.64.0.0/10")]; print(a)')
    nb=(--netbird "$ip4")
    python3 -c 'import sys,ipaddress; sys.exit(not all(ipaddress.IPv4Address(ip) in ipaddress.ip_network("100.64.0.0/10") for ip in sys.argv[1:]))' "$@" || usage
    for source in "$@"; do nb+=(--allow "$source"); done
fi
if [[ -n "$(docker ps -q --filter label=tabmp.check=managed)" ]]; then
    refuse_start TABMP_ROOM_BUSY '已有云端房间在运行，本次未开房。'
fi
if [[ -e current || -L current ]]; then
    refuse_start TABMP_ROOM_PENDING '上次席位目录未释放，请检查 current。'
fi
if (( $(df -m . | tail -1 | awk '{print $4}') < 5500 )); then
    refuse_start TABMP_DISK_LOW '磁盘可用空间不足，未启动容器。'
fi
if (( $(awk '/MemAvailable/{print $2}' /proc/meminfo) < 4250000 )); then
    refuse_start TABMP_MEMORY_LOW '可用内存不足，未启动容器。'
fi
cloud_id=${TABMP_CLOUD_ID:-}
# The operator sets a container budget independently of the host player's
# tile worker count. A four-vCPU dedicated node can give the room all cores.
cpu_limit=${TABMP_CLOUD_CPUS:-3.5}
case "$cpu_limit" in
    3.5|4) ;;
    *) echo 'TABMP_CLOUD_CPUS 仅支持 3.5 或 4。' >&2; exit 2 ;;
esac
workers=${TABMP_CLOUD_THREADS:-0}
delay=${TABMP_CLOUD_DELAY:-0}
quick=${TABMP_CLOUD_QUICK:-0}
invite=${TABMP_CLOUD_INVITE:-0}
invite_args=()
invite_input=/dev/null
[[ $invite =~ ^[01]$ ]] || usage
if (( invite )); then
    [[ -n $cloud_id && $public_mode == 1 && $n != 1 && ${TABMP_CLOUD_PRIVATE:-0} == 1 ]] || usage
    identity=tools/room-identity-v39
    [[ -d $identity && ! -L $identity && -O $identity && $(stat -c %a "$identity") == 700 ]] ||
        { echo '房间号服务尚未配置。'; exit 2; }
    invite_args=(--invite-identity "$identity")
    if [[ -d tools/room-edge-v4 ]]; then
        invite_args+=(--edge-identity tools/room-edge-v4)
    fi
fi
[[ $delay =~ ^[0369]$ && $workers =~ ^[023468]$ && $quick =~ ^[012]$ ]] || usage
auto_four=0
if (( workers == 0 )); then
    # Three workers leave room for the coordinator on a dedicated four-core
    # host. The coordinator helps with classification, never unit callbacks.
    workers=3
    if [[ $cpu_limit == 4 ]]; then auto_four=1; fi
elif (( workers > 4 )); then
    workers=4
fi
# Disposable Wine clones cannot reuse a background native-image build.
# Keep the options local to these two Docker exec calls. No settings are
# written to the original prefix, the host or a guest's desktop.
runtime_env=(TABMP_CLOUD_NO_NGEN=1 COMPlus_gcConcurrent=0 TABMP_PROBE_COVERAGE=1)
if [[ $cpu_limit == 4 && ( $workers == 4 || $auto_four == 1 ) ]]; then
    # Only on a dedicated four-core allocation. Avoid oversubscribing a
    # smaller quota or changing a host's explicit worker choice.
    # Give the optional three-worker profile up to 1 ms on the denser
    # late-wave passes. The shared phase has its own budget below.
    coord_us=500
    if (( auto_four )) && [[ ${TABMP_CLOUD_ASSIST:-0} == 1 ]]; then
        coord_us=1000
        runtime_env+=(TABMP_PROBE_CHECK_ASSIST=1 TABMP_PROBE_CAPTURE_ASSIST=1)
    fi
    runtime_env+=(TABMP_PROBE_ELASTIC=1 TABMP_PROBE_SPIN_US=2000
                 TABMP_PROBE_BATCH_ROUTES=1 TABMP_PROBE_ROUTE_HEAP=1
                 TABMP_PROBE_HANDLER_KEYS=1 TABMP_PROBE_LOCAL_MERGE=1 TABMP_PROBE_GEOMETRY=1
                 "TABMP_PROBE_COORD_US=$coord_us"
                 TABMP_PROBE_RESEED=1 TABMP_PROBE_SHORT_CHECK=1 TABMP_PROBE_CLASSIFY=1)
    # Only with a core available to the coordinator. The poll ends on
    # completion, and a long shared phase still uses the normal sleep path.
    if (( auto_four )); then
        # Evaluate engine changes independently. These options preserve
        # the regular worker count, the physics frequency and the wire format.
        if [[ ${TABMP_CLOUD_UNIT_COSTS:-0} == 1 ]]; then
            runtime_env+=(TABMP_PROBE_UNIT_COSTS=1)
        fi
        if [[ ${TABMP_CLOUD_SERVER_GC:-0} == 1 ]]; then
            runtime_env+=(TABMP_PROBE_SERVER_GC=1)
        fi
        # Reproduce the five-seat horde trial. Each explicit setting wins.
        wave=${TABMP_CLOUD_WAVE:-0}
        if [[ ${TABMP_CLOUD_STATS_LISTS:-0} == 1 ]]; then
            runtime_env+=(TABMP_PROBE_STATS_LISTS=1)
        fi
        if [[ ${TABMP_CLOUD_EVENT_SLOTS:-$wave} == 1 ]]; then
            runtime_env+=(TABMP_PROBE_EVENT_SLOTS=1)
        fi
        if [[ ${TABMP_CLOUD_SPRITE_LOOP:-$wave} == 1 ]]; then
            runtime_env+=(TABMP_PROBE_SPRITE_LOOP=1)
        fi
        if [[ ${TABMP_CLOUD_COLLECT_LOAD:-$wave} == 1 ]]; then
            runtime_env+=(TABMP_PROBE_COLLECT_LOAD=1)
        fi
        # Fixed CLR experiment for these game processes only. Keep the
        # container limit and the host runtime settings untouched.
        if [[ ${TABMP_CLOUD_GC_GEN0:-$wave} == 1 ]]; then
            runtime_env+=(COMPlus_GCgen0size=2000000)
        fi
        if [[ ${TABMP_CLOUD_BODY_READAHEAD:-$wave} == 1 ]]; then
            runtime_env+=(TABMP_PROBE_BODY_READAHEAD=1)
        fi
        if [[ ${TABMP_CLOUD_BODY_WRITEBACK:-$wave} == 1 ]]; then
            runtime_env+=(TABMP_PROBE_BODY_WRITEBACK=1)
        fi
        runtime_env+=(TABMP_PROBE_SHARED_COORD_US=5000 TABMP_PROBE_PLAIN_READ=1
                     TABMP_PROBE_CAPTURE_OVERLAP=1 TABMP_PROBE_ROUTE_DEDUP=1
                     TABMP_PROBE_MIXED_ROUTES=1 TABMP_PROBE_REMOTE_HITS=1
                     TABMP_PROBE_SHARED_LOOP=1 TABMP_PROBE_COVERAGE_SCAN=1
                     TABMP_PROBE_THREE_CELLS=1 TABMP_PROBE_ROUTE_BURST=1
                     TABMP_PROBE_ROUTE_ASSIST=1 TABMP_PROBE_UNIT_LOOP=1
                     TABMP_PROBE_TILE_BALANCE=1 TABMP_PROBE_CHECK_BALANCE=1
                     TABMP_PROBE_ROUTE_COMPARE=1 TABMP_PROBE_ROUTE_VISITED=1
                     TABMP_PROBE_ROUTE_STEPS=1)
    fi
fi
# Paired distribution already encodes one shared stream. Only opt direct
# public rooms into per-frame compression on a constrained uplink.
if [[ ${TABMP_CLOUD_COMPACT:-0} == 1 && $public_mode == 1 && $n -ge 4 &&
      ( $invite == 0 || ! -d tools/room-edge-v4 ) ]]; then
    runtime_env+=(TABMP_PROBE_COMPACT_DELTAS=1)
fi
route_args=()
container_cmd=(sleep 12500)
remove_on_exit=(--rm)
if [[ -n $cloud_id ]]; then
    [[ $cloud_id =~ ^[0-9a-f]{32}$ && -d cloud/$cloud_id/input && ! -e cloud/$cloud_id/room ]] || usage
    base=cloud/$cloud_id
    # Don't let the watchdog erase the only copy of a completed save if
    # collection fails. Normal cleanup removes the verified container.
    remove_on_exit=()
    # Timed rooms count game ticks, excluding host pauses and mayor votes.
    # Neither bridge can impose an independent wall-clock deadline.
    route_args=(--managed --unlimited)
    # No fixed lifetime for a managed room. Keep a fallback for a failed
    # bootstrap or abandoned container if the supervisor itself is killed.
    container_cmd=(python3 -c '
from pathlib import Path
from time import monotonic, sleep
beat = Path("/home/probe/cloud/runner.alive")
stamp = None
deadline = monotonic() + 1800
while monotonic() < deadline:
    if beat.is_file():
        current = beat.stat().st_mtime_ns
        if current != stamp:
            stamp = current
            deadline = monotonic() + 600
    sleep(30)
')
fi
expected=${TABMP_ROOM_SHA256:-}
[[ $expected =~ ^[0-9a-f]{64}$ ]] || { echo '尚未配置房间包校验值。'; exit 2; }
pkg=tools/TABMP-catchup.7-room-v4411j.zip
test "$(sha256sum "$pkg" | cut -d ' ' -f1)" = "$expected" || { echo '房间程序校验失败，未创建房间。'; exit 1; }
image=$(cat tools/runtime-10/image.id)
[[ $image =~ ^sha256:[0-9a-f]{64}$ ]]
test "$(docker image inspect --format '{{.Id}} {{index .Config.Labels "tabmp.role"}}' tabmp-local:wine48-v1)" = "$image wine48-v1"
d=$(mktemp -d logs/room-XXXXXXXX)
echo "正在从本机缓存创建隔离房间。日志在 $d。请保持当前窗口打开。"
bridge= c= room= gateway= outcome=
# Wine maps original slot names through the Unix locale. The minimal
# image otherwise uses POSIX, which cannot name a Chinese save on disk.
probe() {
    docker exec -i -u 1000:1000 -w /home/probe -e HOME=/home/probe -e LC_ALL=C.UTF-8 -e WINEARCH=win64 \
        -e WINEPREFIX=/home/probe/prefix -e WINEDEBUG=-all,err+all -e WINEDLLOVERRIDES=mshtml= "$c" "$@"
}
room_timing() {
    # Keep fixed feature markers separately from the rolling numeric
    # tail. Prefer the moved log, never its replay copy.
    probe sh -s -- "$1" <<'TIMING'
prefix='^[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3} \[INF\] \[T[0-9]+\] '
logic='stats: logic [0-9.]+ ticks/s, [0-9.]+ fps, game time x[0-9.]+ of wall, tick [0-9]+, entities [0-9]+, tick [0-9.]+ ms avg, paused=(True|False)'
cost='stats\+: tick [0-9.]+ ms avg / [0-9]+ ms max over [0-9]+ ticks \(of it: waiting for the frame.s scene update [0-9.]+ ms, checksum [0-9.]+ ms\)'
collections='; frames waiting for the other player \+[0-9]+; GCs gen0 \+[0-9]+, gen1 \+[0-9]+, gen2 \+[0-9]+; cores [0-9]+'
for log in "$1"/world-0/logs/TABMP_replay_woven_*.log "$1"/tmp*/0/bin/logs/TABMP_replay_woven_*.log; do
    [ -s "$log" ] || continue
    LC_ALL=C grep -m 2 -E "${prefix}COVERAGE (geometry enabled|typed getters bound=(True|False))$(printf '\r')?$" "$log" || [ "$?" = 1 ]
    LC_ALL=C grep -m 5 -E "${prefix}(BODY READAHEAD distance=6|BODY WRITEBACK enabled|UNIT COSTS enabled|EVENT SLOTS width=5|SPRITE LOOP enabled)$(printf '\r')?$" "$log" || [ "$?" = 1 ]
    LC_ALL=C grep -m 1 -E "${prefix}LOAD GC server=(True|False)$(printf '\r')?$" "$log" || [ "$?" = 1 ]
    LC_ALL=C grep -m 1 -E "${prefix}LOAD GC beforeMiB=[0-9]+ afterMiB=[0-9]+ elapsedMs=[0-9]+$(printf '\r')?$" "$log" || [ "$?" = 1 ]
    LC_ALL=C grep -oE "$prefix($logic|$cost($collections)?)" "$log" | tail -240
    break
done
TIMING
}
room_receipts() {
    # verify_native.py needs the first and every 300th publication, even
    # in multi-hour rooms. Keep exactly one log's numeric evidence. Avoid
    # sending paths, seat names or arbitrary failure messages to the host.
    probe sh -s -- "$1" <<'RECEIPTS'
prefix='[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3} \[INF\] \[T[0-9]+\] '
digest='[0-9A-F]{16}'
binding="NATIVE BEGIN source=True count=[1-9][0-9]* rows=$digest"
loaded="AUTH READY slot=0 players=[1-6] start=$digest"
start="AUTH START verified=[1-6] tick=0 hash=$digest( nativeOffline=[1-6](,[1-6]){0,4})?"
state="NATIVE (PUBLISH|SOURCE) ticks=[0-9]+ rows=[0-9]+ hash=$digest colony=$digest grid=$digest"
state="$state updates=[0-9]+ created=[0-9]+ removed=[0-9]+ poses=[0-9]+ bytes=[0-9]+ maxBytes=[0-9]+"
state="$state workMs=[0-9]+([.,][0-9]+)?( (positions|models|world|pack|merge|capture|emit)Ms=[0-9]+([.,][0-9]+)?)+( (row|colony|model|grid)Bytes=[0-9]+)*"
state="$state( captureOwnerFrames=[0-9]+ captureOwnerMs=[0-9]+([.,][0-9]+)?)?"
final='AUTH FINAL slot=[1-6] ack=[0-9]+ duplicates=[0-9]+ failure=none'
timing='AUTH TIMING ticks=[0-9]+ logicUs=[0-9]+ physicsOrdersUs=[0-9]+ deferredUs=[0-9]+ publishUs=[0-9]+ otherUs=[0-9]+ totalUs=[0-9]+ maxUs=[0-9]+'
phases='physicsUs=[0-9]+ colonyUs=[0-9]+ ordersUs=[0-9]+ beginUs=[0-9]+ localUs=[0-9]+ tilesUs=[0-9]+ sharedUs=[0-9]+ spritesUs=[0-9]+ systemsUs=[0-9]+ pathsUs=[0-9]+ interpUs=[0-9]+ checksumUs=[0-9]+'
timing="$timing|AUTH PHYSICS ticks=[0-9]+ steps=[1-9][0-9]* preUs=[0-9]+ solveUs=[0-9]+ postUs=[0-9]+"
timing="$timing|AUTH PHASES ticks=[0-9]+ $phases|AUTH SLOW ticks=[0-9]+ tick=[0-9]+ totalUs=[0-9]+ logicUs=[0-9]+ deferredUs=[0-9]+ publishUs=[0-9]+ $phases"
pace='AUTH PACE ticks=[0-9]+'
for width in 20 100 300; do
    pace="$pace end$width=[0-9]+ us$width=[0-9]+ low$width=[0-9]+ count$width=[0-9]+"
done
timing="$timing|$pace"
events='NATIVE EVENTS tick=[0-9]+ messages=[0-9]+ alerts=[0-9]+ effects=[0-9]+ unavailable=[0-9]+ droppedSounds=[0-9]+ droppedNotices=[0-9]+'
events="$events positional=[0-9]+ emptyGroups=[0-9]+ mixerCalls=[0-9]+ mixerAccepted=[0-9]+ soundMissing=[0-9]+ soundErrors=[0-9]+"
end='AUTH COMPLETE ticks=[1-9][0-9]* slot=0'
for log in "$1"/world-0/logs/TABMP_replay_woven_*.log "$1"/tmp*/0/bin/logs/TABMP_replay_woven_*.log; do
    [ -s "$log" ] || continue
    LC_ALL=C grep -E "^($(printf '\357\273\277'))?$prefix($binding|$loaded|$start|$state|$events|$timing|$final|$end)$(printf '\r')?$" "$log" || [ "$?" = 1 ]
    break
done
RECEIPTS
}
cleanup() {
    status=$?; trap - EXIT HUP INT TERM; set +e
    local expected=prior
    if [[ -n $cloud_id && $status == 0 && ${rc:-1} == 0 &&
          ! -e $base/cancelled && ! -L $base/cancelled ]]; then
        # Preserve the runner's verified outcome if its last manual save
        # must be copied later. An error exit never asserts a terminal state.
        expected=${outcome:-final}
    fi
    local recorded=0
    if [[ -n $cloud_id && -f $base/room && ! -L $base/room &&
          -f $base/container && ! -L $base/container &&
          $(<"$base/room") == "$d" && $(<"$base/container") == "$c" ]]; then
        recorded=1
        touch "$base/closing"
    fi
    if [[ -L current && "$(readlink current)" == "$d" ]]; then unlink current; fi
    if [ -n "$gateway" ]; then kill -TERM "$gateway" 2>/dev/null; wait "$gateway" 2>/dev/null; fi
    if [ -n "$bridge" ]; then kill -TERM "$bridge" 2>/dev/null; wait "$bridge" 2>/dev/null; fi
    for i in $(seq "$n"); do unlink "$d/seat-$i.zip" 2>/dev/null; done
    if (( invite )); then
        unlink "$d/code" 2>/dev/null
        if [[ -d $d/invited && ! -L $d/invited ]]; then
            for i in $(seq 2 "$n"); do unlink "$d/invited/seat-$i.zip" 2>/dev/null; done
            rmdir "$d/invited" 2>/dev/null
        fi
    fi
    # A temporary Docker outage during this first check must not bypass
    # collection and report success. Only retry inspection of our own ID.
    local owned=0 observed retry running=0
    local format='{{.Id}} {{index .Config.Labels "tabmp.check"}} {{index .Config.Labels "tabmp.cloud"}} {{index .Config.Labels "tabmp.room"}} {{.State.Running}}'
    if [[ $c =~ ^[0-9a-f]{64}$ && -f $d/container.id && ! -L $d/container.id && $(<"$d/container.id") == "$c" &&
          ( ! -L current || $(readlink current) != "$d" ) &&
          ( -z $cloud_id || $recorded == 1 || ( -z $room && ! -e $base/room && ! -L $base/room ) ) ]]; then
        for retry in 0 2 5; do
            sleep "$retry"
            if observed=$(timeout 10 docker inspect --format "$format" "$c" 2>/dev/null); then
                case "$observed" in
                    "$c managed $cloud_id $d true") owned=1; running=1 ;;
                    "$c managed $cloud_id $d false") owned=1 ;;
                esac
                break
            fi
        done
    fi
    if (( owned )); then
        # One cgroup snapshot for the room lifetime, including load and saves.
        # Keep this optional on hosts without cgroup v2.
        {
            printf 'cpu_limit %s\nworkers %s\n' "$cpu_limit" "$workers"
            probe sh -c 'if [ -r /sys/fs/cgroup/cpu.stat ]; then grep -E "^(usage_usec|nr_periods|nr_throttled|throttled_usec) [0-9]+$" /sys/fs/cgroup/cpu.stat; fi' </dev/null
        } >"$d/cpu-stats.log"
        if [[ $room =~ ^/home/probe/active/room-[a-z0-9_-]+$ ]]; then
            room_timing "$room" >"$d/engine-stats.log"
            room_receipts "$room" >"$d/native-authority.log"
            probe sh -c 'grep -hE "AUTH (ADMIT|GUEST|FINAL|REJECT|START|PROBE|ORDER|READY|MAYOR|OPTIONS|RECONNECT|COMPLETE)|NATIVE (BEGIN|END|EMPTY|SOURCE|CHECKPOINT)|CLOUD (SAVE|PAUSE|RESUME)|CLOCK PROBE stopped|SEAT stopped|Room expired|Loading failed|Applying the recorded start state failed" "$1"/world-0/logs/TABMP_replay*.log "$1"/tmp*/0/bin/logs/TABMP_replay*.log "$1"/world-0/replay-*/probe-replay.log 2>/dev/null | tail -80' sh "$room" </dev/null >"$d/authority.log"
            if grep -q 'Room expired' "$d/authority.log"; then echo '十分钟内席位未到齐，房间已过期。请重新开房。'; fi
        fi
        keep=0
        if [[ $recorded == 1 && -n $room ]]; then
            # A temporary Docker or filesystem error must not destroy the
            # only copy. A missing latest marker is normal in an empty lobby.
            for retry in 0 2 5 10 20; do
                # A signal can interrupt wait while the engine is still
                # publishing a newer revision. Leave the watchdog in charge.
                if [[ -n ${rc+x} && ${runner_done:-0} != 1 ]]; then keep=1; break; fi
                sleep "$retry"
                # On a verified result or acknowledged abandonment
                # there may be no usable save. Still collect any earlier
                # manual checkpoint. A transport error never means absent.
                if [[ $expected != final && ! -e $base/latest && ! -L $base/latest ]] &&
                    entries=$(find "$base/saves" -mindepth 1 -printf x -quit) && [[ -z $entries ]] &&
                    probe sh -c '
                        test ! -e cloud/latest && test ! -L cloud/latest &&
                        test ! -e cloud/finished && test ! -L cloud/finished &&
                        { test ! -e cloud/started || test -n "$1"; } || exit 1
                        if test ! -e cloud/saves && test ! -L cloud/saves; then exit 0; fi
                        # Rollback removes its own stage but leaves the parent.
                        # Only accept that parent after a verified outcome and
                        # an explicit failure. A hidden partial also blocks it.
                        test -n "$1" && test -f cloud/started && test ! -L cloud/started &&
                        test "$(stat -c %s cloud/started)" = 1 && grep -axq 1 cloud/started &&
                        test ! -e cloud/save.request && test ! -L cloud/save.request &&
                        test -d cloud/saves && test ! -L cloud/saves &&
                        test "$(stat -c %u cloud/saves)" = "$(id -u)" &&
                        entries=$(find cloud/saves -mindepth 1 -printf x -quit) &&
                        test -z "$entries" || exit 1
                        failed=0
                        for marker in cloud/save.failed cloud/finish.failed; do
                            if test ! -e "$marker" && test ! -L "$marker"; then continue; fi
                            test -f "$marker" && test ! -L "$marker" &&
                            test "$(stat -c "%u %h" "$marker")" = "$(id -u) 1" || exit 1
                            if test "$marker" = cloud/save.failed; then
                                test "$(stat -c %s "$marker")" = 32 &&
                                LC_ALL=C grep -axEq "[a-f0-9]{32}" "$marker" || exit 1
                            else
                                test "$(stat -c %s "$marker")" = 1 && grep -axq 1 "$marker" || exit 1
                            fi
                            failed=1
                        done
                        test "$failed" = 1
                    ' sh "$outcome" </dev/null; then
                    printf 'empty\n' >"$base/.retire" || { keep=1; continue; }
                    keep=0
                    collected=
                    break
                fi
                if collected=$(bash tools/cloud-host-v4411j.sh collect "$cloud_id" </dev/null) &&
                    [[ $collected == finished || -n $outcome || $status != 0 ]]; then
                    if [[ $expected == final ]] && ! {
                        cp -- "$base/latest" "$base/.finished" &&
                            mv -T "$base/.finished" "$base/finished"
                    }; then
                        keep=1
                        continue
                    fi
                    keep=0
                    break
                fi
                keep=1
            done
            if [[ $keep == 0 && $outcome == ABANDONED && $status == 0 ]]; then
                if [[ $collected != finished ]] && printf 1 >"$base/.abandoned" &&
                    mv -T "$base/.abandoned" "$base/abandoned"; then
                    echo TABMP_ABANDONED
                else
                    keep=1
                fi
            elif [[ $keep == 0 && -n $outcome && $status == 0 ]]; then
                # A natural outcome is not a new, resumable save revision.
                if [[ $collected != finished ]] && printf '%s\n' "$outcome" >"$base/.result" &&
                    mv -T "$base/.result" "$base/result"; then
                    echo "TABMP_$outcome"
                else
                    keep=1
                fi
            elif [[ $keep == 0 && $collected == finished && $expected == final ]]; then
                echo TABMP_FINAL
            fi
            # Archive retries and container cleanup have different completion
            # conditions. Publish the removal receipt before touching Docker.
            if (( !keep )); then
                mv -T "$base/.retire" "$base/retire" || keep=1
            fi
            if (( keep )); then
                if [[ -f $base/.retire && ! -L $base/.retire ]]; then unlink "$base/.retire"; fi
                printf '%s\n' "$expected" >"$base/.recovery" && mv -T "$base/.recovery" "$base/recovery"
                echo TABMP_ARCHIVE_PENDING
                echo '暂未确认归档，保留本局容器。请重试取回最近存档。' >&2
                status=1
            elif [[ -f $base/recovery ]]; then
                mv -T "$base/recovery" "$base/recovered"
            fi
        elif (( recorded )); then
            # Startup failed before publishing a single seat. Remember a
            # failed Docker release even though there is no game to collect.
            printf 'empty\n' >"$base/.retire" && mv -T "$base/.retire" "$base/retire" || status=1
        fi
        # The runner has exited and current is gone. Managed containers
        # survive stop, so a failed archive need not block the next room.
        # Do not stop an unconfirmed runner on behalf of a later fetch.
        if (( running )) && [[ $keep == 0 || ${runner_done:-0} == 1 ]]; then
            if (( keep )); then
                printf '%s\n' "$c" >"$base/.stop" && mv -T "$base/.stop" "$base/stop"
            fi
            if timeout 20 docker stop -t 6 "$c" >/dev/null; then
                running=0
                if (( keep )); then unlink "$base/stop"; fi
            else
                echo '房间已停止接入，未能确认隔离容器已退出。' >&2
                status=1
            fi
        fi
        if [[ -n $cloud_id && $keep == 0 && $running == 0 ]]; then
            if timeout 20 docker rm "$c" >/dev/null; then
                if [[ -f $base/retire ]]; then unlink "$base/retire"; fi
            else
                echo '房间容器已停止，请检查云端剩余磁盘空间。' >&2
                status=1
            fi
        fi
    elif [[ -n $c ]]; then
        if (( recorded )); then
            printf '%s\n' "$expected" >"$base/.recovery" && mv -T "$base/.recovery" "$base/recovery"
            echo TABMP_ARCHIVE_PENDING
        fi
        echo '无法确认房间容器的归属，未停止容器或确认归档。请尽快检查本局运行日志。' >&2
        status=1
    fi
    echo "本次开房已结束。运行摘要保留在 $d。"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' HUP INT TERM
if [[ -n $cloud_id ]]; then echo TABMP_PREP_RUNTIME; fi
docker run "${remove_on_exit[@]}" --init --network none -d --label tabmp.check=managed --label "tabmp.room=$d" --label "tabmp.cloud=$cloud_id" \
    --memory=5g --memory-swap=5g --cpus="$cpu_limit" --pids-limit=512 --shm-size=256m \
    --security-opt=no-new-privileges=true "$image" "${container_cmd[@]}" > "$d/container.id"
c=$(cat "$d/container.id")
test "$(docker inspect --format '{{.HostConfig.NetworkMode}} {{len .NetworkSettings.Networks}} {{len .Mounts}} {{.Image}}' "$c")" = "none 1 0 $image"
echo '正在断网容器内载入共享基地。'
tar -C runtime -cf - gog-lq | probe tar -xf - --no-same-owner
source_dir=/home/probe/tries/trial03
room_env=()
if [[ -n $cloud_id ]]; then
    printf '%s\n' "$c" >"$base/container"
    printf '%s\n' "$d" >"$base/room"
    probe mkdir -m 700 cloud </dev/null
    source_dir=/home/probe/cloud/prepared
    tar -C "$base" -cf - input | probe tar -C cloud -xf - --no-same-owner
    private=${TABMP_CLOUD_PRIVATE:-0}
    [[ $private =~ ^[01]$ ]] || usage
    if [[ $private == 1 ]]; then
        [[ -f $base/password && -s $base/password && ! -L $base/password ]] || exit 1
        probe sh -ec 'umask 077; cat >cloud/password' <"$base/password"
        if (( invite )); then invite_input=$base/password; else unlink "$base/password"; fi
    else
        [[ ! -e $base/password && ! -L $base/password ]] || exit 1
    fi
    room_env=('TABMP_CLOUD_STORAGE=Z:\home\probe\cloud' 'TABMP_CLOUD_WATCH=1'
              "TABMP_CLOUD_PRIVATE=$private" "TABMP_CLOUD_DELAY=$delay")
    if (( invite )); then room_env+=(TABMP_CLOUD_DROPIN=1); fi
else
    probe tar -xzf - --no-same-owner tries/trial03 < logs/headless-03/recordings.tar.gz
fi
probe sh -c 'cat > test.zip; unzip -q test.zip -d bin; cd bin; sha256sum --quiet -c SHA256SUMS' < "$pkg"
probe bash -se <<'PREPARE'
(cd gog-lq && sha256sum -c --quiet SHA256SUMS)
timeout 30s wineserver -w
documents="$WINEPREFIX/drive_c/users/ubuntu/Documents"
if test -L "$documents"; then unlink "$documents"; fi
docs="$documents/My Games/They Are Billions"
mkdir -p "$docs"; cp gog-lq/Configuration.txt "$docs/Configuration.txt"
PREPARE
unzip -p "$pkg" room_bridge.py > "$d/room_bridge.py"
if [[ -n $cloud_id ]]; then
    echo TABMP_PREP_WORLD
    if ! probe env "${runtime_env[@]}" "TABMP_CLOUD_QUICK=$quick" bash bin/cloud-prepare.sh /home/probe/gog-lq/game /home/probe/cloud </dev/null >"$d/import.log" 2>&1; then
        if probe sh -c 'grep -qh "is locked for this account" cloud/prepare-logs-*/engine/*record*.log' </dev/null; then
            echo TABMP_THEME_LOCKED
        elif probe sh -c 'grep -qh "CLOUD IMPORT multiple bases" cloud/prepare-logs-*/engine/*record*.log' </dev/null; then
            echo TABMP_MULTI_BASE
        else
            echo TABMP_PREPARE_FAILED
        fi
        exit 1
    fi
    echo TABMP_PREP_ENGINE
fi
probe env "${runtime_env[@]}" "${room_env[@]}" python3 -B bin/room.py /home/probe/gog-lq/game "$source_dir" /home/probe/active --players "$n" --ticks "$ticks" --server-workers "$workers" --smooth </dev/null >"$d/room.log" 2>&1 &
pid=$!
for _ in {1..330}; do
    grep -q "^SEAT  $n " "$d/room.log" && break
    kill -0 "$pid" 2>/dev/null || { cat "$d/room.log"; exit 1; }
    sleep 1
done
port=$(awk '/^PORT  /{print $2}' "$d/room.log")
[[ $port =~ ^[0-9]{1,5}$ ]]
room=$(awk '/^ROOM  /{print $2}' "$d/room.log")
[[ $room =~ ^/home/probe/active/room-[a-z0-9_-]+$ ]]
if [[ -n $cloud_id ]]; then echo TABMP_PREP_SEATS; fi
for i in $(seq "$n"); do
    probe cat "$room/seats/seat-$i.zip" </dev/null > "$d/seat-$i.zip"
    unzip -tq "$d/seat-$i.zip" >/dev/null
done
python3 -B "$d/room_bridge.py" "$c" "$port" "${nb[@]}" "${route_args[@]}" </dev/null >"$d/bridge.log" 2>&1 &
bridge=$!
for _ in {1..60}; do grep -q '^BRIDGE ' "$d/bridge.log" && break; kill -0 "$bridge" 2>/dev/null || break; sleep .2; done
grep -q '^BRIDGE ' "$d/bridge.log" || { cat "$d/bridge.log"; exit 1; }
if (( public_mode )); then
    unzip -p "$pkg" public_room.py > "$d/public_room.py"
    if (( invite )) && [[ -d tools/room-edge-v4 ]]; then
        for script in edge_link.py edge_codec.py; do
            unzip -p "$pkg" "$script" > "$d/$script"
        done
    fi
    # Per-installation uplink, in decimal kbit/s. Zero keeps automatic TCP
    # pacing. Live guest downloads also share a fraction on direct routes.
    export TABMP_EDGE_UPLINK_KBPS=${TABMP_EDGE_UPLINK_KBPS:-0}
    (
        if (( invite )); then
            # Only the gateway holds this private descriptor. No tickets
            # through room.log, process arguments, bind mounts or SSH.
            exec 3< <(exec 9>&- 7<&-; probe python3 -B -c '
import sys
sys.path.insert(0, "bin")
from room import guest_feed
guest_feed(*sys.argv[1:])
' "$room" "$n" "$port" </dev/null 2>/dev/null)
            invite_args+=(--guest-feed)
        fi
        exec python3 -B "$d/public_room.py" --bind "$bind_ip" --public "$public_ip" --port "$public_port" --target "$port" --seats "$d" "${route_args[@]}" "${invite_args[@]}" <"$invite_input"
    ) >"$d/public.log" 2>&1 &
    gateway=$!
    for _ in {1..120}; do
        grep -qxF "PUBLIC $public_port" "$d/public.log" && break
        kill -0 "$gateway" 2>/dev/null || break
        sleep .2
    done
    grep -qxF "PUBLIC $public_port" "$d/public.log" && kill -0 "$gateway" || { echo "无法启动加密公网入口。"; exit 1; }
    if (( invite )); then
        unlink "$invite_input"
        [[ -f $d/code && ! -L $d/code && $(stat -c %s "$d/code") == 8 ]]
        code=$(<"$d/code")
        [[ $code =~ ^[1-9][0-9]{7}$ ]]
    fi
fi
ln -sT "$d" current
if (( invite )); then echo "TABMP_CODE $code"; fi
if [[ -n $cloud_id ]]; then echo TABMP_READY; fi
echo "房间已就绪，用时 ${SECONDS} 秒。请在十分钟内开始对局，并保持此窗口打开。"
if (( invite )); then echo '房主入场后可提前开始，队友可凭房间号和密码中途加入空位。'; fi
echo '可在启动器设置画面帧率上限。开局后按 Ctrl+Shift+I 切换帧率和主机延迟显示。'
if (( public_mode )); then
    echo "本次公网入口 $public_ip:$public_port 已在主机监听，仍需云防火墙允许 TCP $public_port。"
    echo '房主用 v4.4.11 的 JoinRoom.exe，选公网直连（TLS 加密），SSH 别名 mc，席位 1，ZIP 留空。SSH 只取票。'
    echo '可先点「只检查连接」。公网失败时，同一窗口可改选「自动 SSH 转发」，无需重开房间。'
    if (( invite )); then echo '队友选择房间号加入，输入本局房间号和密码。'
    else echo '队友用公网直连（TLS 加密）和各自的私有席位 ZIP。无需填写地址、端口或 SSH。'; fi
elif (( ${#nb[@]} )); then
    echo "房主打开 v4.4.11 的 JoinRoom.exe，选游戏目录、NetBird 直连，地址 $ip4，别名 mc，席位 1，留空 ZIP 和端口。"
    echo "队友选择 NetBird 直连，填 $ip4，使用房主私发的对应席位 ZIP，无需运行 SSH。"
else
    echo '房主打开 v4.4.11 的 JoinRoom.exe，选游戏目录、自动 SSH、别名 mc、席位 1，留空 ZIP。'
fi
if (( !invite && (n > 1 || ${#nb[@]}) )); then
    for i in $(seq "$n"); do echo "scp mc:tabmp-check/current/seat-$i.zip ."; done
fi
rc=0; wait "$pid" || rc=$?
runner_done=1
tail -2 "$d/room.log"
if [[ $rc == 0 ]]; then
    # room.py verifies the last tick and its ACKs or, separately, the
    # engine's acknowledgement of a host-authorized abandonment.
    case $(tail -1 "$d/room.log") in
        'RESULT WON') outcome=WON ;;
        'RESULT LOST') outcome=LOST ;;
        ABANDONED) if [[ -n $cloud_id ]]; then outcome=ABANDONED; fi ;;
    esac
fi
if [[ $rc == 0 && -n $cloud_id ]] && grep -qxF CANCELLED "$d/room.log"; then
    [[ -z $outcome ]] || exit 1
    printf 1 >"$base/.cancelled"
    mv -T "$base/.cancelled" "$base/cancelled"
    echo TABMP_CANCELLED
    exit 0
fi
if [[ $outcome == ABANDONED ]]; then exit 0; fi
if [[ $rc == 0 && $ticks != 0 ]]; then
    probe python3 - "$room" <<'STATS' | tee "$d/timing.log" || echo '本局已完成，未生成帧间隔摘要。'
from pathlib import Path
import sys
file, = Path(sys.argv[1]).glob('world-0/replay-*/progress.csv')
rows = [list(map(int, row.split(','))) for row in file.read_text().splitlines()][30:]
times = [row[1] for row in rows]
gaps = sorted(b-a for a,b in zip(times,times[1:]))
if gaps and times[-1]>times[0]:
    rate = 1000*len(gaps)/(times[-1]-times[0])
    p95 = gaps[int(.95*(len(gaps)-1))]
    print(f'服务器稳定阶段每秒 {rate:.2f} 个逻辑帧，发帧间隔 P95 为 {p95} 毫秒，最大 {gaps[-1]} 毫秒，超过 50 毫秒的间隔有 {sum(d>50 for d in gaps)} 次。')
    for column in range(2,len(rows[0])):
        behind, tick = max((row[0]-row[column],row[0]) for row in rows)
        print(f'席位 {column-1} 最多有 {behind} 个逻辑帧未确认，出现在第 {tick} 帧。')
STATS
fi
exit "$rc"
