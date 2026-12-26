#!/usr/bin/env bash
# Private one-room helper. Never export the local runtime, tickets, or game data.
set -euo pipefail
umask 077
cd "$HOME/tabmp-check"
export DOCKER_HOST=unix:///var/run/docker.sock
n=${1:-1}
ticks=${2:-1800}
usage() {
    echo '用法 bash tools/try-room-v394.sh [人数1-6] [帧数240-100000] [--public | --netbird 玩家IP [玩家IP ...]]' >&2
    echo '不限时开房请用云端房主窗口。' >&2
    echo "查看状态 bash tools/try-room-v394.sh --status" >&2
    exit 2
}
public_port=25565
room_status() {
    local active_id live_c opened cutoff now route
    active_id=$(readlink current 2>/dev/null || true)
    if [[ ! $active_id =~ ^logs/room-[[:alnum:]]{8}$ || ! -f $active_id/container.id ]]; then
        if flock -n 9; then
            echo '当前没有已发布的房间。'
        else
            echo '测试房间正在准备或关闭。等待原窗口显示房间就绪或关闭即可。'
        fi
        return 0
    fi
    live_c=$(cat "$active_id/container.id")
    if [[ ! $live_c =~ ^[0-9a-f]{64}$ || "$(docker inspect --format '{{index .Config.Labels "tabmp.room"}} {{.State.Running}}' "$live_c" 2>/dev/null)" != "$active_id true" ]]; then
        echo "席位目录仍在，但房间容器未在运行。请检查 $active_id 的运行摘要。"
        return 0
    fi
    echo "已有测试房间，日志在 $active_id。无需重复开房。"
    if docker exec -u 1000:1000 -w /home/probe "$live_c" test -f cloud/started </dev/null; then
        echo '云端对局已开始。请使用房主窗口和本局存档 ID 查询状态。'
        return 0
    fi
    if docker exec -u 1000:1000 -w /home/probe "$live_c" bash -c 'grep -q "AUTH START" active/room-*/tmp*/0/bin/logs/TABMP_replay*.log 2>/dev/null || grep -Eq "^[0-9]+," active/room-*/world-0/replay-*/progress.csv 2>/dev/null' </dev/null; then
        echo '对局已开始，已使用的席位无法重新加入。'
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
exec 9>>tools/room.lock
if [[ $n = --status && $# = 1 ]]; then room_status; exit 0; fi
if [[ ! $n =~ ^[1-6]$ || ! $ticks =~ ^(0|[1-9][0-9]{2,5})$ ]] ||
    (( ticks != 0 && (ticks < 240 || ticks > 100000) )); then usage; fi
if [[ $ticks == 0 && -z ${TABMP_CLOUD_ID:-} ]]; then usage; fi
flock -n 9 || { room_status; exit 2; }
nb=()
public_mode=0
public_ip=${TABMP_PUBLIC_IP:-}
if [[ ${3:-} == --public ]]; then
    [[ $# == 3 ]] || usage
    public_mode=1
    [[ -n $public_ip ]] || { echo '未设置公网地址。'; exit 2; }
    command -v openssl >/dev/null
    bind_ip=$(ip -j -4 addr show dev eth0 | python3 -c 'import sys,json,ipaddress; ip,=[a["local"] for iface in json.load(sys.stdin) for a in iface["addr_info"] if a["family"]=="inet" and a["scope"]=="global"];print(ipaddress.IPv4Address(ip))')
    if [[ -n "$(ss -Hlt "sport = :$public_port")" ]]; then echo "TCP $public_port 已被使用，未修改其他服务。"; exit 2; fi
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
if [[ -n "$(docker ps -q --filter label=tabmp.check=managed)" ]]; then echo "已有隔离测试在运行，本次未开房。"; exit 2; fi
if [[ -e current || -L current ]]; then echo '上次席位目录未释放，请检查 current。'; exit 2; fi
if (( $(df -m . | tail -1 | awk '{print $4}') < 5500 )); then echo '磁盘可用空间不足，未启动容器。'; exit 2; fi
if (( $(awk '/MemAvailable/{print $2}' /proc/meminfo) < 4250000 )); then echo '可用内存不足，未启动容器。'; exit 2; fi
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
fi
[[ $delay =~ ^[0369]$ && $workers =~ ^[023468]$ && $quick =~ ^[012]$ ]] || usage
if (( workers == 0 )); then
    # Use the dedicated node's fourth core without overriding manual choices.
    workers=${cpu_limit%%.*}
elif (( workers > 4 )); then
    workers=4
fi
route_args=()
container_cmd=(sleep 12500)
if [[ -n $cloud_id ]]; then
    [[ $cloud_id =~ ^[0-9a-f]{32}$ && -d cloud/$cloud_id/input && ! -e cloud/$cloud_id/room ]] || usage
    base=cloud/$cloud_id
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
pkg=tools/TABMP-catchup.7-room-v394.zip
test "$(sha256sum "$pkg" | cut -d ' ' -f1)" = "$expected" || { echo '实验包校验失败，未创建房间。'; exit 1; }
image=$(cat tools/runtime-10/image.id)
[[ $image =~ ^sha256:[0-9a-f]{64}$ ]]
test "$(docker image inspect --format '{{.Id}} {{index .Config.Labels "tabmp.role"}}' tabmp-local:wine48-v1)" = "$image wine48-v1"
d=$(mktemp -d logs/room-XXXXXXXX)
echo "正在从本机缓存创建隔离房间。日志在 $d。请保持当前窗口打开。"
bridge= c= room= gateway=
# Wine maps original slot names through the Unix locale. The minimal
# image otherwise uses POSIX, which cannot name a Chinese save on disk.
probe() {
    docker exec -i -u 1000:1000 -w /home/probe -e HOME=/home/probe -e LC_ALL=C.UTF-8 -e WINEARCH=win64 \
        -e WINEPREFIX=/home/probe/prefix -e WINEDEBUG=-all,err+all -e WINEDLLOVERRIDES=mshtml= "$c" "$@"
}
room_timing() {
    # Diag already samples every ten seconds. Export bounded numeric prefixes
    # only, after the game exits. Prefer the moved log, never its replay copy.
    probe sh -s -- "$1" <<'TIMING'
prefix='^[0-9]{2}:[0-9]{2}:[0-9]{2}\.[0-9]{3} \[INF\] \[T[0-9]+\] '
logic='stats: logic [0-9.]+ ticks/s, [0-9.]+ fps, game time x[0-9.]+ of wall, tick [0-9]+, entities [0-9]+, tick [0-9.]+ ms avg, paused=(True|False)'
cost='stats\+: tick [0-9.]+ ms avg / [0-9]+ ms max over [0-9]+ ticks \(of it: waiting for the frame.s scene update [0-9.]+ ms, checksum [0-9.]+ ms\)'
for log in "$1"/world-0/logs/TABMP_replay_woven_*.log "$1"/tmp*/0/bin/logs/TABMP_replay_woven_*.log; do
    [ -s "$log" ] || continue
    LC_ALL=C grep -oE "$prefix($logic|$cost)" "$log" | tail -240
    break
done
TIMING
}
cleanup() {
    status=$?; trap - EXIT HUP INT TERM; set +e
    if [[ -n $cloud_id && -s $base/room ]]; then touch "$base/closing"; fi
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
    if [[ $c =~ ^[0-9a-f]{64}$ && "$(cat "$d/container.id")" == "$c" && "$(docker inspect --format '{{index .Config.Labels "tabmp.room"}}' "$c" 2>/dev/null)" == "$d" ]]; then
        # One cgroup snapshot for the room lifetime, including load and saves.
        # Keep this optional on hosts without cgroup v2.
        {
            printf 'cpu_limit %s\nworkers %s\n' "$cpu_limit" "$workers"
            probe sh -c 'if [ -r /sys/fs/cgroup/cpu.stat ]; then grep -E "^(usage_usec|nr_periods|nr_throttled|throttled_usec) [0-9]+$" /sys/fs/cgroup/cpu.stat; fi' </dev/null
        } >"$d/cpu-stats.log"
        if [[ $room =~ ^/home/probe/active/room-[a-z0-9_-]+$ ]]; then
            room_timing "$room" >"$d/engine-stats.log"
            probe sh -c 'grep -hE "AUTH (ADMIT|FINAL|REJECT|START|PROBE|ORDER|READY|MAYOR|OPTIONS|RECONNECT|COMPLETE)|CLOUD (SAVE|PAUSE|RESUME)|CLOCK PROBE stopped|SEAT stopped|Room expired|Loading failed|Applying the recorded start state failed" "$1"/world-0/logs/TABMP_replay*.log "$1"/tmp*/0/bin/logs/TABMP_replay*.log "$1"/world-0/replay-*/probe-replay.log 2>/dev/null | tail -80' sh "$room" </dev/null >"$d/authority.log"
            if grep -q 'Room expired' "$d/authority.log"; then echo '十分钟内席位未到齐，房间已过期。请重新开房。'; fi
        fi
        keep=0
        if [[ -n $cloud_id && -s $base/room && -n $room ]]; then
            # A temporary Docker or filesystem error must not destroy the
            # only copy. A missing latest marker is normal in an empty lobby.
            for retry in 0 2 5; do
                sleep "$retry"
                if probe sh -c 'test ! -e cloud/latest && test ! -e cloud/started' </dev/null; then
                    keep=0
                    collected=
                    break
                fi
                if collected=$(bash tools/cloud-host-v394.sh collect "$cloud_id" </dev/null); then
                    keep=0
                    break
                fi
                keep=1
            done
            if (( keep )); then
                echo '存档归档失败。隔离容器暂留至看门狗超时，请尽快重试 collect。' >&2
                status=1
            elif [[ $collected == finished && $status == 0 ]]; then
                # Persist the successful archive marker for an SSH reconnect.
                if cp -- "$base/latest" "$base/.finished" && mv -T "$base/.finished" "$base/finished"; then
                    echo TABMP_FINAL
                else
                    status=1
                fi
            fi
        fi
        if (( !keep )); then docker stop -t 6 "$c" >/dev/null; fi
    fi
    echo "测试房间已关闭。运行摘要保留在 $d。"
    exit "$status"
}
trap cleanup EXIT
trap 'exit 130' HUP INT TERM
docker run --rm --init --network none -d --label tabmp.check=managed --label "tabmp.room=$d" --label "tabmp.cloud=$cloud_id" \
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
    if ! probe env "TABMP_CLOUD_QUICK=$quick" bash bin/cloud-prepare.sh /home/probe/gog-lq/game /home/probe/cloud </dev/null >"$d/import.log" 2>&1; then
        if probe sh -c 'grep -qh "is locked for this account" cloud/prepare-logs-*/engine/*record*.log' </dev/null; then
            echo TABMP_THEME_LOCKED
        elif probe sh -c 'grep -qh "CLOUD IMPORT multiple bases" cloud/prepare-logs-*/engine/*record*.log' </dev/null; then
            echo TABMP_MULTI_BASE
        else
            echo TABMP_PREPARE_FAILED
        fi
        exit 1
    fi
fi
probe env "${room_env[@]}" python3 -B bin/room.py /home/probe/gog-lq/game "$source_dir" /home/probe/active --players "$n" --ticks "$ticks" --server-workers "$workers" --smooth </dev/null >"$d/room.log" 2>&1 &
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
    python3 -B "$d/public_room.py" --bind "$bind_ip" --public "$public_ip" --port "$public_port" --target "$port" --seats "$d" "${route_args[@]}" "${invite_args[@]}" <"$invite_input" >"$d/public.log" 2>&1 &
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
echo "房间已就绪，用时 ${SECONDS} 秒。预计约 $(date -d "+10 minutes" "+%H:%M:%S %Z") 截止入场。请保持此窗口打开并预留载入时间。"
echo '可在启动器设置画面帧率上限。开局后按 Ctrl+Shift+I 切换帧率和主机延迟显示。'
if (( public_mode )); then
    echo "本次公网入口 $public_ip:$public_port 已在主机监听，仍需云防火墙允许 TCP $public_port。"
    echo '房主用 v3.9.4 的 JoinRoom.exe，选公网直连（TLS 加密），SSH 别名 mc，席位 1，ZIP 留空。SSH 只取票。'
    echo '可先点「只检查连接」。公网失败时，同一窗口可改选「自动 SSH 转发」，无需重开房间。'
    if (( invite )); then echo '队友选择房间号加入，输入本局房间号和密码。'
    else echo '队友用公网直连（TLS 加密）和各自的私有席位 ZIP。无需填写地址、端口或 SSH。'; fi
elif (( ${#nb[@]} )); then
    echo "房主打开 v3.9.4 的 JoinRoom.exe，选游戏目录、NetBird 直连，地址 $ip4，别名 mc，席位 1，留空 ZIP 和端口。"
    echo "队友选择 NetBird 直连，填 $ip4，使用房主私发的对应席位 ZIP，无需运行 SSH。"
else
    echo '房主打开 v3.9.4 的 JoinRoom.exe，选游戏目录、自动 SSH、别名 mc、席位 1，留空 ZIP。'
fi
if (( !invite && (n > 1 || ${#nb[@]}) )); then
    for i in $(seq "$n"); do echo "scp mc:tabmp-check/current/seat-$i.zip ."; done
fi
rc=0; wait "$pid" || rc=$?
tail -2 "$d/room.log"
if [[ $rc == 0 && -n $cloud_id ]] && grep -qxF CANCELLED "$d/room.log"; then
    printf 1 >"$base/.cancelled"
    mv -T "$base/.cancelled" "$base/cancelled"
    echo TABMP_CANCELLED
    exit 0
fi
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
