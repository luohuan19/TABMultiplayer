#!/usr/bin/env bash
# Installed as tools/cloud-host-v37.sh on the host. SSH stdout is either a
# single archive or status markers, never Docker or room logs.
set -euo pipefail
umask 077
cd "$HOME/tabmp-check"
export DOCKER_HOST=unix:///var/run/docker.sock
export LC_COLLATE=C

fail() {
    printf '%s\n' "$1" >&2
    exit 1
}

action=${1:-}
id=${2:-}
[[ $id =~ ^[0-9a-f]{32}$ ]] || fail '无效的存档 ID。'
case $action in
    upload|new|verify|save|fetch|collect) [[ $# == 2 ]] || fail '无效的请求。' ;;
    start)
        [[ ( $# == 4 || $# == 6 || ( $# == 7 && $7 == 1 ) ||
             ( $# == 8 && $7 =~ ^[01]$ && $8 =~ ^[012]$ ) ) &&
            $3 =~ ^[1-6]$ && $4 =~ ^[1-9][0-9]{2,5}$ ]] &&
            (( $4 >= 240 && $4 <= 100000 )) || fail '无效的人数或帧数。'
        if (( $# >= 6 )); then
            [[ $5 =~ ^[0369]$ && $6 =~ ^[023468]$ ]] || fail '无效的延迟或线程数。'
        fi
        ;;
    *) fail '不支持的云端命令。' ;;
esac

directory() {
    [[ -d $1 && ! -L $1 && -O $1 && $(stat -c %a "$1") == 700 ]]
}

regular() {
    [[ -f $1 && ! -L $1 && -O $1 && -s $1 && $(stat -c %h "$1") == 1 ]]
}

# Host metadata is a single short line. Do not interpret paths from a client,
# or read arbitrary data via a special file, symlink or hard link.
metadata() {
    local value
    regular "$1" && (( $(stat -c %s "$1") <= 65 )) || return 1
    value=$(<"$1")
    [[ $value =~ $2 ]] || return 1
    cmp -s "$1" <(printf '%s' "$value") || cmp -s "$1" <(printf '%s\n' "$value") || return 1
    printf '%s' "$value"
}

base=cloud/$id
if [[ $action == upload || $action == new ]]; then
    mkdir -p -m 700 cloud
    directory cloud || fail '云端目录不可用。'
    mkdir -m 700 "$base" 2>/dev/null || fail '存档 ID 已被使用。'
    if ! python3 -B tools/cloud_archive.py "$action" "$base/input"; then
        rmdir "$base" 2>/dev/null || true
        if [[ $action == new ]]; then fail '请检查新游戏名称、种子和地图设置。'; fi
        fail '上传失败，请检查存档名称、大小和校验文件。'
    fi
    mkdir "$base/saves"
    exit 0
fi
directory cloud && directory "$base" && directory "$base/saves" || fail '未找到对应存档。'

if [[ $action == start ]]; then
    directory "$base/input" || fail '缺少开局存档。'
    if [[ -e $base/input/settings.txt || -L $base/input/settings.txt ]]; then
        regular "$base/input/settings.txt" &&
            [[ -z $(find "$base/input" -mindepth 1 ! -name settings.txt -printf x -quit) ]] ||
            fail '新游戏设置目录无效。'
    else
        for name in session.zxsav session.zxcheck slot.txt; do
            regular "$base/input/$name" || fail '开局存档不完整。'
        done
    fi
    # Keep this lock separate from the save lock needed by the running room.
    exec 7<"$base/input"
    flock -n 7 && [[ ! -e $base/room && ! -L $base/room && ! -e $base/container && ! -L $base/container ]] ||
        fail '此存档 ID 已开过房间，请重新上传。'
    [[ ! -e $base/password && ! -L $base/password ]] || fail '临时密码文件尚未释放。'
    if [[ ${7:-0} == 1 ]]; then
        # Only the flag is an SSH argument. The room helper consumes this
        # private file separately from the map, seat packages and snapshots.
        trap 'rm -f -- "$base/password"' EXIT
        trap 'exit 130' HUP INT TERM
        python3 -B -c '
import os, sys, unicodedata
data = sys.stdin.buffer.read(257)
if not 1 <= len(data) <= 256 or any(
        c == "\ufeff" or unicodedata.category(c) == "Cc" for c in data.decode("utf-8")):
    sys.exit(1)
with open(sys.argv[1], "xb") as stream:
    os.fchmod(stream.fileno(), 0o600)
    stream.write(data)
' "$base/password" 2>/dev/null || fail '请检查房间密码长度和字符。'
    fi
    # Keep the failure reason in this shell and drain the room's output
    # through cleanup. Only forward known markers, never raw diagnostic text.
    shopt -s lastpipe
    reason='房间未能正常运行，请检查云端运行日志。'
    TABMP_CLOUD_ID=$id TABMP_CLOUD_DELAY=${5:-0} TABMP_CLOUD_THREADS=${6:-0} \
        TABMP_CLOUD_PRIVATE=${7:-0} TABMP_CLOUD_QUICK=${8:-0} \
        bash tools/try-room-v37.sh "$3" "$4" --public </dev/null 2>&1 |
        while IFS= read -r line; do
            case $line in
                TABMP_READY|TABMP_FINAL) printf '%s\n' "$line" ;;
                TABMP_THEME_LOCKED) reason='云端未解锁该地图，请选择幽深森林或改用本地存档。' ;;
                TABMP_MULTI_BASE) reason='云端暂不支持独立基地，请选择共享基地存档。' ;;
                TABMP_PREPARE_FAILED) reason='云端生成地图或读取存档失败，请核对设置与存档。' ;;
            esac
        done || fail "$reason"
    exit 0
fi

revision='^([0-9a-f]{32}|final)$'
if [[ $action == fetch ]]; then
    # Both the snapshot directory and the pointer are published by rename.
    # A download can therefore read the previous version during a new save.
    req=$(metadata "$base/latest" "$revision") || fail '暂无可下载的存档。'
    directory "$base/saves/$req" || fail '未找到对应版本。'
    exec python3 -B tools/cloud_archive.py send "$base/saves/$req"
fi

# Serialize user saves with the automatic final collection. Never hold the
# lock across an SSH download, which can take much longer than a local save.
if [[ $action != verify ]]; then
    exec 8<"$base"
    flock -w 210 8 || fail '上一次保存尚未完成，请稍后重试。'
fi
c=$(metadata "$base/container" '^[0-9a-f]{64}$') || fail '房间容器不可用。'
room=$(metadata "$base/room" '^logs/room-[A-Za-z0-9]{8}$') || fail '房间记录无效。'
[[ -d logs && ! -L logs && -d $room && ! -L $room ]] &&
    bound=$(metadata "$room/container.id" '^[0-9a-f]{64}$') && [[ $bound == "$c" ]] ||
    fail '房间记录不匹配。'
if [[ $action == save || $action == verify ]]; then
    [[ -L current && $(readlink current) == "$room" ]] || fail '房间已关闭，请取回最近一次存档。'
fi
format='{{.Id}} {{index .Config.Labels "tabmp.check"}} {{index .Config.Labels "tabmp.cloud"}} {{index .Config.Labels "tabmp.room"}} {{.State.Running}}'
actual=$(timeout 10 docker inspect --format "$format" "$c" 2>/dev/null) &&
    [[ $actual == "$c managed $id $room true" ]] || fail '房间容器已关闭或归属不匹配。'
if [[ $action == verify ]]; then exit 0; fi

# Script text is fixed here. Pass only validated revision IDs and fixed file
# names as positional arguments. Do not attach a TTY or forward SSH stdin.
inside() {
    local seconds=$1 script=$2
    shift 2
    timeout "$seconds" docker exec -u 1000:1000 -w /home/probe "$c" bash -euc '
        [[ -d cloud && ! -L cloud ]] || exit 1
        cd cloud
    '"$script" cloud "$@" </dev/null 2>/dev/null
}

if [[ $action == save ]]; then
    # Publishing tickets starts the lobby. Only the first verified tick
    # makes the engine ready to consume an in-game save request.
    inside 10 '
        [[ -f started && ! -L started && $(stat -c %s started) == 1 && $(<started) == 1 ]]
    ' >/dev/null || fail '对局尚未开始，请等待所有玩家入场后再保存。'
    req=$(python3 -c 'import secrets; print(secrets.token_hex(16))')
    [[ $req =~ ^[0-9a-f]{32}$ ]] || fail '无法创建保存请求。'
    inside 130 '
        umask 077
        [[ ! -e save.request && ! -L save.request && ! -e saves/$1 ]] || exit 1
        [[ ! -e save.request.tmp && ! -L save.request.tmp ]] || exit 1
        set -C
        printf "%s" "$1" >save.request.tmp
        mv -T save.request.tmp save.request
        while (( SECONDS < 120 )); do
            if [[ ! -e save.request && -d saves/$1/checkpoint ]]; then exit 0; fi
            if [[ -f save.failed && ! -L save.failed && $(stat -c %s save.failed) -le 33 &&
                  $(<save.failed) == "$1" ]]; then exit 1; fi
            # A request racing with the last tick must release the lock so
            # the cleanup can collect the final checkpoint before shutdown.
            if [[ -f latest && ! -L latest && $(stat -c %s latest) -le 6 &&
                  $(<latest) == final ]]; then exit 1; fi
            sleep 0.25
        done
        exit 1
    ' "$req" >/dev/null || fail '本次保存失败或超时，可重试或取回之前的存档。'
else
    # Called by the room's cleanup before docker stop, possibly after current
    # was removed. Never issue another save request from cleanup.
    req=$(inside 10 '[[ -f latest && ! -L latest && $(stat -c %s latest) -le 33 ]] && cat latest') &&
        [[ $req =~ $revision ]] || fail '没有可归档的保存版本。'
fi

target=$base/saves/$req
stage=
pointer=
cleanup() {
    if [[ -n $stage ]]; then
        rm -f -- "$stage/session.zxsav" "$stage/session.zxcheck"
        rmdir -- "$stage"
    fi
    if [[ -n $pointer ]]; then rm -f -- "$pointer"; fi
}
trap cleanup EXIT
trap 'exit 130' HUP INT TERM
if [[ ! -e $target && ! -L $target ]]; then
    stage=$(mktemp -d "$base/saves/.partial-XXXXXXXX")
    remaining=$((256 * 1024 * 1024 - 288))
    for name in session.zxsav session.zxcheck; do
        inside 30 '
            for part in saves "saves/$1" "saves/$1/checkpoint"; do
                [[ -d $part && ! -L $part ]] || exit 1
            done
            path=saves/$1/checkpoint/$2
            [[ -f $path && ! -L $path && -s $path && $(stat -c %h "$path") == 1 ]] || exit 1
            cat -- "$path"
        ' "$req" "$name" | head -c $((128 * 1024 * 1024 + 1)) >"$stage/$name" || fail '未能完整读取存档。'
        size=$(stat -c %s "$stage/$name")
        (( size > 0 && size <= 128 * 1024 * 1024 && size <= remaining )) || fail '无效的存档大小。'
        remaining=$((remaining - size))
    done
    mv -T "$stage" "$target"
    stage=
fi
directory "$target" && regular "$target/session.zxsav" && regular "$target/session.zxcheck" ||
    fail '存档版本不完整。'
pointer=$(mktemp "$base/.latest-XXXXXXXX")
printf '%s\n' "$req" >"$pointer"
mv -T "$pointer" "$base/latest"
pointer=
# A final tick may complete an outstanding manual request. Only the engine
# can tell us that the archived revision really contains the final tick.
if [[ $action == collect ]] && published=$(metadata "$base/latest" "$revision") &&
    [[ $published == "$req" ]] && inside 10 '
        [[ -f finished && ! -L finished && $(stat -c %s finished) == ${#1} && $(<finished) == "$1" ]]
    ' "$published" >/dev/null; then
    printf '%s\n' finished
fi
exec 8<&-
if [[ $action == save ]]; then
    exec python3 -B tools/cloud_archive.py send "$target"
fi
