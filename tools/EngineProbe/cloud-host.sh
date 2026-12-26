#!/usr/bin/env bash
# Installed as tools/cloud-host-v394.sh on the host. SSH stdout is either a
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
    upload|new|verify|save|fetch|collect|status|pause|resume|finish|cancel) [[ $# == 2 ]] || fail '无效的请求。' ;;
    start)
        [[ ( $# == 4 || $# == 6 || ( $# == 7 && $7 == 1 ) ||
             ( $# == 8 && $7 =~ ^[01]$ && $8 =~ ^[012]$ ) ||
             ( $# == 9 && $3 != 1 && $7 == 1 && $8 =~ ^[012]$ && $9 == 1 ) ) &&
            $3 =~ ^[1-6]$ && $4 =~ ^(0|[1-9][0-9]{2,5})$ ]] &&
            (( $4 == 0 || ($4 >= 240 && $4 <= 100000) )) || fail '无效的人数或帧数。'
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
    # Only public lobby metadata goes here. Keep passwords, tickets and
    # machine-specific options out of the remote-control replies.
    options=$(mktemp "$base/.options-XXXXXXXX")
    printf '%s %s\n' "$3" "$4" >"$options"
    mv -T "$options" "$base/options"
    output=$(mktemp "$base/.launch-XXXXXXXX")
    trap 'rm -f -- "$output"' EXIT
    trap 'exit 130' HUP INT TERM
    [[ ! -e $base/password && ! -L $base/password ]] || fail '临时密码文件尚未释放。'
    if [[ ${7:-0} == 1 ]]; then
        # Only the flag is an SSH argument. The room helper consumes this
        # private file separately from the map, seat packages and snapshots.
        trap 'rm -f -- "$output" "$base/password"' EXIT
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
    # The room owns the launch lock, password cleanup and lifecycle. The
    # SSH command is only an observer: stdout closing must not end the game.
    command -v setsid >/dev/null || fail '服务器缺少开房工具。'
    TABMP_CLOUD_ID=$id TABMP_CLOUD_DELAY=${5:-0} TABMP_CLOUD_THREADS=${6:-0} \
        TABMP_CLOUD_PRIVATE=${7:-0} TABMP_CLOUD_QUICK=${8:-0} TABMP_CLOUD_INVITE=${9:-0} \
        setsid --wait bash -c '
            cleanup() { rm -f -- "cloud/$TABMP_CLOUD_ID/password"; }
            trap cleanup EXIT
            bash tools/try-room-v394.sh "$@"
        ' cloud-room "$3" "$4" --public </dev/null >"$output" 2>&1 &
    worker=$!
    trap 'rm -f -- "$output"' EXIT
    exec 7<&-
    shopt -s lastpipe
    reason='房间未能正常运行，请检查云端运行日志。'
    tail -n +1 --follow --sleep-interval=.1 --pid="$worker" "$output" |
        while IFS= read -r line; do
            case $line in
                TABMP_READY|TABMP_FINAL|TABMP_CANCELLED) printf '%s\n' "$line" ;;
                TABMP_CODE\ *)
                    if [[ ${9:-0} == 1 && $line =~ ^TABMP_CODE\ [1-9][0-9]{7}$ ]]; then
                        printf '%s\n' "$line"
                    fi ;;
                TABMP_THEME_LOCKED) reason='云端未解锁该地图，请选择幽深森林或改用本地存档。' ;;
                TABMP_MULTI_BASE) reason='云端暂不支持独立基地，请选择共享基地存档。' ;;
                TABMP_PREPARE_FAILED) reason='云端生成地图或读取存档失败，请核对设置与存档。' ;;
            esac
        done
    wait "$worker" || fail "$reason"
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

# Allow a reopened host window to check an already archived room even after
# Docker removed the container. The marker is only published on clean exit.
if [[ $action == status ]]; then
    if [[ -e $base/finished || -L $base/finished ]]; then
        last=$(metadata "$base/finished" "$revision") &&
            [[ $(metadata "$base/latest" "$revision") == "$last" ]] &&
            directory "$base/saves/$last" && regular "$base/saves/$last/session.zxsav" &&
            regular "$base/saves/$last/session.zxcheck" || fail '末帧存档信息不完整。'
        echo TABMP_FINAL
        exit 0
    fi
    # A status check must never read the next room's container or tickets.
    if [[ ! -e $base/room || ! -L current || $(readlink current) != "$(metadata "$base/room" '^logs/room-[A-Za-z0-9]{8}$')" ]]; then
        if directory "$base/input"; then
            exec 7<"$base/input"
            if ! flock -n 7; then
                if [[ -f $base/closing ]]; then echo TABMP_ENDING; exit 0; fi
                fail '房间尚未就绪，请稍后重试。'
            fi
        fi
        if [[ -e $base/cancelled || -L $base/cancelled ]]; then
            regular "$base/cancelled" && [[ $(stat -c %s "$base/cancelled") == 1 && $(<"$base/cancelled") == 1 ]] ||
                fail '无法确认取消开房的状态。'
            echo TABMP_CANCELLED
        else
            echo TABMP_CLOSED
        fi
        exit 0
    fi
fi

# Serialize user saves with the automatic final collection. Never hold the
# lock across an SSH download, which can take much longer than a local save.
if [[ $action != verify && $action != status ]]; then
    exec 8<"$base"
    flock -w 210 8 || fail '上一次保存尚未完成，请稍后重试。'
fi
c=$(metadata "$base/container" '^[0-9a-f]{64}$') || fail '房间容器不可用。'
room=$(metadata "$base/room" '^logs/room-[A-Za-z0-9]{8}$') || fail '房间记录无效。'
[[ -d logs && ! -L logs && -d $room && ! -L $room ]] &&
    bound=$(metadata "$room/container.id" '^[0-9a-f]{64}$') && [[ $bound == "$c" ]] ||
    fail '房间记录不匹配。'
if [[ $action != collect ]]; then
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

if [[ $action == status ]]; then
    state=$(inside 10 '
        if [[ -e finish.request || -e finished ]]; then echo TABMP_ENDING
        elif [[ -f cancelled && ! -L cancelled && $(stat -c %s cancelled) == 1 && $(<cancelled) == 1 ]]; then echo TABMP_ENDING
        elif [[ ! -f started || -L started || $(stat -c %s started) != 1 || $(<started) != 1 ]]; then echo TABMP_LOBBY
        else
            if [[ -f paused && ! -L paused ]]; then printf TABMP_PAUSED; else printf TABMP_RUNNING; fi
            if [[ -f finish.failed && ! -L finish.failed && $(stat -c %s finish.failed) == 1 && $(<finish.failed) == 1 ]]; then printf _FAILED; fi
        fi
    ') && [[ $state =~ ^TABMP_(ENDING|LOBBY|(PAUSED|RUNNING)(_FAILED)?)$ ]] || fail '无法读取房间状态。'
    options=$(metadata "$base/options" '^[1-6] (0|[1-9][0-9]{2,5})$') &&
        (( ${options#* } == 0 || (${options#* } >= 240 && ${options#* } <= 100000) )) ||
        fail '无法读取房间参数。'
    code=
    if [[ -e $room/code || -L $room/code ]]; then
        code=$(metadata "$room/code" '^[1-9][0-9]{7}$') || fail '房间号无效。'
    fi
    printf '%s\nTABMP_OPTIONS %s\n' "${state%_FAILED}" "$options"
    if [[ -n $code ]]; then printf 'TABMP_CODE %s\n' "$code"; fi
    # The host may leave and reclaim seat 1 more than once before game start.
    if [[ $state == TABMP_LOBBY ]] && regular "$room/room.log" &&
        awk '/^TAKEN  1$/ {taken=1} /^VACANT  1$/ {taken=0} END {exit !taken}' "$room/room.log"; then
        echo TABMP_HOST_TAKEN
    fi
    if [[ $state == *_FAILED ]]; then echo TABMP_FINISH_FAILED; fi
    exit 0
fi

if [[ $action == cancel ]]; then
    # Only the admission loop may decide whether the lobby is still open.
    # Never stop Docker based on an earlier status reply or a missing file.
    inside 10 '
        umask 077
        set -C
        mark() {
            [[ -f $1 && ! -L $1 && -O $1 && $(stat -c "%s %h" "$1") == "1 1" && $(<"$1") == 1 ]]
        }
        waiting() {
            [[ ! -e started && ! -L started && ! -e finished && ! -L finished &&
                ! -e finish.request && ! -L finish.request ]]
        }
        clear_request() {
            if mark cancel.request; then unlink cancel.request; fi
        }
        trap clear_request EXIT
        waiting || exit 2
        if [[ -e cancelled || -L cancelled ]]; then mark cancelled || exit 2; exit 0; fi
        if [[ -e cancel.request || -L cancel.request ]]; then
            mark cancel.request
        else
            [[ ! -e cancel.request.tmp && ! -L cancel.request.tmp ]] || exit 1
            printf 1 >cancel.request.tmp
            mv -T cancel.request.tmp cancel.request
        fi
        while (( SECONDS < 5 )); do
            waiting || exit 2
            if mark cancelled; then exit 0; fi
            sleep .1
        done
        exit 2
    ' >/dev/null || {
        result=$?
        # Cleanup can retire the container before docker exec returns. The
        # runner logs this line only after receiving the engine acknowledgement.
        # An explicit lobby refusal (2) always takes precedence.
        [[ $result != 2 ]] && regular "$room/room.log" && grep -qxF CANCELLED "$room/room.log" ||
            fail '请确认房间状态，对局开始后请使用保存并结束房间。'
    }
    echo TABMP_ENDING
    exit 0
fi

if [[ $action != collect ]]; then
    # Publishing tickets starts the lobby. Only the first verified tick
    # makes the engine ready to consume an in-game save request.
    inside 10 '
        [[ -f started && ! -L started && $(stat -c %s started) == 1 && $(<started) == 1 ]]
    ' >/dev/null || {
        if [[ $action == save ]]; then fail '对局尚未开始，请等待所有玩家入场后再保存。'; fi
        fail '对局尚未开始，请等待所有玩家入场。'
    }
fi
if [[ $action == pause || $action == resume || $action == finish ]]; then
    # Do not trust an existing marker, and never replace an unexpected
    # object. Pause/resume only acknowledge a state seen by the engine.
    state=$(inside 30 '
        set -C
        umask 077
        mark() {
            if [[ -e $1 || -L $1 ]]; then
                [[ -f $1 && ! -L $1 && $(stat -c %s "$1") == 1 && $(<"$1") == 1 ]] || exit 1
            else
                [[ ! -e $1.tmp && ! -L $1.tmp ]] || exit 1
                printf 1 >"$1.tmp"
                mv -T "$1.tmp" "$1"
            fi
        }
        if [[ $1 == finish ]]; then
            if [[ -e finish.failed || -L finish.failed ]]; then
                [[ -f finish.failed && ! -L finish.failed ]] || exit 1
                unlink finish.failed
            fi
            mark finish.request
            echo TABMP_ENDING
            exit 0
        fi
        [[ ! -e finish.request && ! -L finish.request && ! -e finished ]] || exit 1
        if [[ $1 == pause ]]; then
            mark pause.request
        elif [[ -e pause.request || -L pause.request ]]; then
            [[ -f pause.request && ! -L pause.request ]] || exit 1
            unlink pause.request
        fi
        while (( SECONDS < 20 )); do
            [[ ! -L paused && ! -e finish.request && ! -e finished ]] || exit 1
            if [[ $1 == pause && -f paused ]]; then echo TABMP_PAUSED; exit 0; fi
            if [[ $1 == resume && ! -e paused ]]; then echo TABMP_RUNNING; exit 0; fi
            sleep .15
        done
        exit 1
    ' "$action") && [[ $state =~ ^TABMP_(ENDING|PAUSED|RUNNING)$ ]] ||
        fail '房间尚未确认操作，请刷新状态后重试。'
    printf '%s\n' "$state"
    exit 0
fi
if [[ $action == save ]]; then
    req=$(python3 -c 'import secrets; print(secrets.token_hex(16))')
    [[ $req =~ ^[0-9a-f]{32}$ ]] || fail '无法创建保存请求。'
    inside 130 '
        umask 077
        [[ ! -e finish.request && ! -L finish.request && ! -e finished ]] || exit 1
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
            if [[ -f finished && ! -L finished ]]; then exit 1; fi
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
