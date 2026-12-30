#!/usr/bin/env bash
# Installed as tools/cloud-host-v4411j.sh on the host. SSH stdout is either a
# single archive or status markers, never Docker or room logs.
set -euo pipefail
umask 077
helper=$(realpath -- "$0")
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
    upload|new|save|fetch|collect|recover|status|pause|resume|finish|cancel|begin) [[ $# == 2 ]] || fail '无效的请求。' ;;
    match)
        (( $# <= 33 )) || fail '开房记录过多，请分批查询。'
        for candidate in "${@:2}"; do
            [[ $candidate =~ ^[0-9a-f]{32}$ ]] || fail '无效的存档 ID。'
        done
        ;;
    verify) [[ $# == 2 || ( $# == 3 && $3 =~ ^[0-9a-f]{64}$ ) ]] || fail '无效的请求。' ;;
    abandon)
        [[ $# == 4 && $3 == --discard-unsaved && $4 =~ ^[0-9a-f]{32}$ && ! $4 =~ ^0+$ ]] ||
            fail '必须明确确认放弃本次无人投票期间的未保存进度。'
        ;;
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

# A shared SSH alias alone is not a room identifier. Never return the ID
# from Docker or enumerate other hosts' rooms. Match a supplied ID to the
# current path, then use the same protocol and ownership checks as verify.
if [[ $action == match ]]; then
    id=
    if directory cloud && [[ -L current ]] && active=$(readlink current) &&
        [[ $active =~ ^logs/room-[A-Za-z0-9]{8}$ ]]; then
        for candidate in "${@:2}"; do
            if directory "cloud/$candidate" &&
                recorded=$(metadata "cloud/$candidate/room" '^logs/room-[A-Za-z0-9]{8}$') &&
                [[ $recorded == "$active" ]]; then
                id=$candidate
                break
            fi
        done
    fi
    if [[ -z $id ]]; then echo TABMP_NO_MATCH; exit 0; fi
fi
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
    printf 'native\n' >"$base/protocol"
    exit 0
fi
directory cloud && directory "$base" && directory "$base/saves" || fail '未找到对应存档。'
# The legacy scripts use the same cloud root and Docker labels. Old
# archives remain downloadable, but do not drive an older live engine.
if [[ $action != fetch ]]; then
    metadata "$base/protocol" '^native$' >/dev/null ||
        fail '此房间缺少新版标记，请使用原版管理窗口或取回已有存档。'
fi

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
            bash tools/try-room-v4411j.sh "$@"
        ' cloud-room "$3" "$4" --public </dev/null >"$output" 2>&1 &
    worker=$!
    trap 'rm -f -- "$output"' EXIT
    exec 7<&-
    shopt -s lastpipe
    reason='房间未能正常运行，请检查云端运行日志。'
    preparing=1
    tail -n +1 --follow --sleep-interval=.1 --pid="$worker" "$output" |
        while IFS= read -r line; do
            case $line in
                # Only exact, argument-free preparation events may cross SSH.
                TABMP_PREP_RUNTIME|TABMP_PREP_WORLD|TABMP_PREP_ENGINE|TABMP_PREP_SEATS)
                    if (( preparing )); then printf '%s\n' "$line"; fi ;;
                TABMP_READY|TABMP_FINAL|TABMP_CANCELLED|TABMP_WON|TABMP_LOST|TABMP_ABANDONED)
                    preparing=0
                    printf '%s\n' "$line" ;;
                TABMP_CODE\ *)
                    if [[ ${9:-0} == 1 && $line =~ ^TABMP_CODE\ [1-9][0-9]{7}$ ]]; then
                        printf '%s\n' "$line"
                    fi ;;
                TABMP_ROOM_BUSY) reason='本次未开房。服务器已有房间。若是你开的，请点“查找本机活动房间”，再点“接管已有房间”。' ;;
                TABMP_ROOM_PENDING) reason='本次未开房。上一间房的席位尚未释放，请稍后重试。若一直如此，请联系服务器管理员。' ;;
                TABMP_PORT_BUSY) reason='本次未开房。云端游戏端口已被占用，请联系服务器管理员。' ;;
                TABMP_DISK_LOW) reason='本次未开房。服务器磁盘空间不足，至少需要 5500 MiB 可用空间。' ;;
                TABMP_MEMORY_LOW) reason='本次未开房。服务器可用内存不足，请释放到 4.1 GiB 以上再试。' ;;
                TABMP_THEME_LOCKED) reason='云端未解锁该地图，请选择幽深森林或改用本地存档。' ;;
                TABMP_MULTI_BASE) reason='云端暂不支持独立基地，请选择共享基地存档。' ;;
                TABMP_PREPARE_FAILED) reason='云端生成地图或读取存档失败，请核对设置与存档。' ;;
                TABMP_ARCHIVE_PENDING) reason='末帧归档暂未确认，请保留存档 ID 并点击“取回最近存档”重试。' ;;
            esac
        done
    wait "$worker" || fail "$reason"
    exit 0
fi

revision='^([0-9a-f]{32}|final)$'
# The supervisor promotes this receipt only after a successful collection.
# The checksum covers both file contents and their paths (including the
# revision). Cleanup retries must leave the original intact if either changes.
archive_receipt() {
    local pair=$base/saves/$1 digest
    directory "$pair" && regular "$pair/session.zxsav" && regular "$pair/session.zxcheck" || return 1
    digest=$(sha256sum -- "$pair/session.zxsav" "$pair/session.zxcheck" | sha256sum) || return 1
    printf '%s\n' "${digest%% *}"
}

no_host_archive() {
    local entries
    [[ ! -e $base/latest && ! -L $base/latest && ! -e $base/finished && ! -L $base/finished ]] &&
        entries=$(find "$base/saves" -mindepth 1 -printf x -quit) && [[ -z $entries ]]
}

send_archive() {
    # The publication and recovery locks must be gone before the first SSH
    # write. Protect the active room even when fetching an older room's save.
    local edge=tools/room-edge-v4 active kbps save check
    if [[ -L current ]] && active=$(readlink current) &&
        [[ $active =~ ^logs/room-[A-Za-z0-9]{8}$ && -d $active && ! -L $active && -O $active ]] &&
        directory "$edge" && regular "$edge/archive-kbps" &&
        [[ $(stat -c %a "$edge/archive-kbps") == 600 ]] &&
        kbps=$(metadata "$edge/archive-kbps" '^[1-9][0-9]{0,6}$' 2>/dev/null) &&
        save=$(stat -c %s "$1/session.zxsav") && check=$(stat -c %s "$1/session.zxcheck"); then
        # Keep the existing packer and its validation. With pipefail, an
        # empty stream from a failed packer still fails the SSH command.
        python3 -B tools/cloud_archive.py send "$1" |
            python3 -B -c '
import os, shutil, sys, time

kbps, raw, elapsed = map(int, sys.argv[1:])
# The launcher allows 900 seconds for the entire operation. Account for the
# lock and engine waits already incurred, deflate overhead and ZIP headers.
budget = max(30, 780 - elapsed)
rate = max(125 * kbps, (raw * 1.01 + 1024) / budget)
block = min(8192, max(1, int(rate / 100)))
source, target = sys.stdin.buffer, sys.stdout.buffer
next_check = 0
while chunk := source.read(block):
    now = time.monotonic()
    if now >= next_check:
        if not os.path.islink("current"):
            target.write(chunk)
            shutil.copyfileobj(source, target)
            break
        next_check = now + .25
    # Pay for each chunk, including the short tail. A stalled SSH write
    # never earns credit for a burst once the connection starts draining.
    time.sleep(len(chunk) / rate)
    target.write(chunk)
    target.flush()
' "$kbps" "$((save + check))" "$SECONDS"
        exit 0
    fi
    exec python3 -B tools/cloud_archive.py send "$1"
}

download_archived() {
    # Both the snapshot directory and the pointer are published by rename.
    # A download can therefore read the previous version during a new save.
    local req receipt proof terminal unconfirmed=0
    exec 8<&- 7<&-
    # The supervisor sets closing before it copies the final pair. Until
    # it publishes an outcome or a recovery completes, latest can still
    # point at an older manual save. Check this *before* reading latest so
    # a concurrent final publication cannot certify an already-read pointer.
    if [[ -e $base/recovery || -L $base/recovery ]]; then
        unconfirmed=1
    elif [[ -e $base/closing || -L $base/closing ]]; then
        terminal=$(report_terminal_status) || exit 1
        # "recovered=prior" only confirms a checkpoint was copied after
        # an abnormal exit. It can predate the final tick. Keep the same
        # warning on the initial download and every subsequent fetch.
        if [[ -z $terminal ]]; then unconfirmed=1; fi
    fi
    req=$(metadata "$base/latest" "$revision") || {
        if (( unconfirmed )); then fail '末帧归档暂未确认，请保留存档 ID 并点击“取回最近存档”重试。'; fi
        fail '暂无可下载的存档。'
    }
    directory "$base/saves/$req" || fail '未找到对应版本。'
    if [[ -e $base/retire || -L $base/retire ]]; then
        # A Docker outage does not invalidate the host copy. A failed
        # comparison against that same copy does.
        if receipt=$(metadata "$base/retire" '^[0-9a-f]{64}$'); then
            proof=$(archive_receipt "$req") && [[ $proof == "$receipt" ]] || fail '同名归档内容不一致。'
        elif [[ -e $base/retire || -L $base/retire ]]; then
            fail '存档版本不完整。'
        fi
    fi
    if (( unconfirmed )); then printf '%s\n' TABMP_ARCHIVE_UNCONFIRMED >&2; fi
    send_archive "$base/saves/$req"
}

# Allow a reopened host window to check an already archived room even after
# Docker removed the container. The marker is only published on clean exit.
report_terminal_status() {
    if [[ -e $base/abandoned || -L $base/abandoned ]]; then
        regular "$base/abandoned" && [[ $(stat -c %s "$base/abandoned") == 1 &&
            $(<"$base/abandoned") == 1 && ! -e $base/result && ! -L $base/result &&
            ! -e $base/finished && ! -L $base/finished && ! -e $base/cancelled && ! -L $base/cancelled ]] ||
            fail '无法确认放弃未保存进度的状态。'
        echo TABMP_ABANDONED
        exit 0
    fi
    if [[ -e $base/result || -L $base/result ]]; then
        outcome=$(metadata "$base/result" '^(WON|LOST)$') &&
            [[ ! -e $base/finished && ! -L $base/finished && ! -e $base/cancelled && ! -L $base/cancelled ]] ||
            fail '无法确认本局胜负。'
        printf 'TABMP_%s\n' "$outcome"
        exit 0
    fi
    if [[ -e $base/finished || -L $base/finished ]]; then
        [[ ! -e $base/cancelled && ! -L $base/cancelled ]] && last=$(metadata "$base/finished" "$revision") &&
            [[ $(metadata "$base/latest" "$revision") == "$last" ]] &&
            directory "$base/saves/$last" && regular "$base/saves/$last/session.zxsav" &&
            regular "$base/saves/$last/session.zxcheck" || fail '末帧存档信息不完整。'
        echo TABMP_FINAL
        exit 0
    fi
}

if [[ $action == status ]]; then
    report_terminal_status
    # A status check must never read the next room's container or tickets.
    if [[ ! -e $base/room || ! -L current || $(readlink current) != "$(metadata "$base/room" '^logs/room-[A-Za-z0-9]{8}$')" ]]; then
        if directory "$base/input"; then
            exec 7<"$base/input"
            if ! flock -n 7; then
                if [[ -f $base/closing ]]; then echo TABMP_ENDING; exit 0; fi
                fail '房间尚未就绪，请稍后重试。'
            fi
            # Cleanup can publish the result and release the lock between
            # our first check and flock. Validate it before reporting CLOSED.
            report_terminal_status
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
if [[ $action == fetch ]]; then
    # A failed final transfer may be the only copy. Retry it before
    # returning an earlier save. Keep the binary download channel clean.
    if [[ -e $base/recovery || -L $base/recovery || -e $base/retire || -L $base/retire ]]; then
        bash "$helper" recover "$id" </dev/null >/dev/null 2>&1 || true
        download_archived
    fi
    # The SSH save may have ended after the engine committed its revision
    # but before both files reached the host. Only the current native room
    # can supply a missing revision. Old rooms never depend on Docker.
    [[ -L current && ! -e $base/closing && ! -e $base/finished && ! -e $base/result &&
       ! -e $base/cancelled && ! -e $base/abandoned ]] &&
        metadata "$base/protocol" '^native$' >/dev/null &&
        recorded=$(metadata "$base/room" '^logs/room-[A-Za-z0-9]{8}$') &&
        [[ $(readlink current) == "$recorded" ]] || download_archived
    # Join a concurrent recovery before reading the pointer. Only fetch
    # takes this lock. A normal in-flight save can still serve the last
    # archive immediately. Neither lock covers the binary SSH transfer.
    exec 7<"$base/saves"
    flock -w 90 7 || fail '未能完整读取存档。'
    exec 8<"$base"
    flock -n 8 || download_archived
elif [[ $action != verify && $action != status && $action != match ]]; then
    if [[ $action == recover ]]; then
        # Only revisit a stopped supervisor. Never interrupt an active
        # launch or issue a command to the game inside a retained container.
        directory "$base/input" && [[ -f $base/closing && ! -L $base/closing ]] ||
            fail '没有待恢复的归档。'
        exec 7<"$base/input"
        flock -w 30 7 || fail '房间尚未完成关房。'
        claim= receipt=
        if [[ -e $base/recovery || -L $base/recovery ]]; then
            claim=$(metadata "$base/recovery" '^(prior|final|WON|LOST|ABANDONED)$') || fail '没有待恢复的归档。'
        fi
        if [[ -e $base/retire || -L $base/retire ]]; then
            receipt=$(metadata "$base/retire" '^(empty|[0-9a-f]{64})$') || fail '没有待恢复的归档。'
        fi
        [[ -n $claim || -n $receipt ]] || fail '没有待恢复的归档。'
    fi
    exec 8<"$base"
    flock -w 210 8 || fail '上一次保存尚未完成，请稍后重试。'
fi
c=$(metadata "$base/container" '^[0-9a-f]{64}$') || fail '房间容器不可用。'
room=$(metadata "$base/room" '^logs/room-[A-Za-z0-9]{8}$') || fail '房间记录无效。'
[[ -d logs && ! -L logs && -d $room && ! -L $room ]] &&
    bound=$(metadata "$room/container.id" '^[0-9a-f]{64}$') && [[ $bound == "$c" ]] ||
    fail '房间记录不匹配。'
if [[ $action == recover ]]; then
    if [[ -e current || -L current ]]; then
        [[ -L current ]] && active=$(readlink current) && [[ $active =~ ^logs/room-[A-Za-z0-9]{8}$ &&
            $active != "$room" ]] || fail '房间尚未完成关房。'
    fi
elif [[ $action != collect ]]; then
    if [[ ! -L current || $(readlink current) != "$room" ]]; then
        if [[ $action == fetch ]]; then download_archived; fi
        fail '房间已关闭，请取回最近一次存档。'
    fi
fi
retire_container() {
    if [[ $actual == "$c managed $id $room true" ]]; then
        timeout 20 docker stop -t 6 "$c" >/dev/null 2>&1 || return 1
    fi
    timeout 20 docker rm "$c" >/dev/null 2>&1 || return 1
    unlink "$base/retire"
}

if [[ $action == recover && -n $receipt ]]; then
    terminal=$(report_terminal_status) || exit 1
    if [[ $receipt == empty ]]; then
        [[ -z $claim || $claim == WON || $claim == LOST || $claim == ABANDONED ]] && no_host_archive ||
            fail '存档版本不完整。'
    else
        req=$(metadata "$base/latest" "$revision") &&
            proof=$(archive_receipt "$req") && [[ $proof == "$receipt" ]] || fail '同名归档内容不一致。'
    fi
    # The release receipt is published before retiring the recovery claim.
    # An interrupted fetch can leave both. Require matching terminal state.
    case "$claim:$terminal" in
        :*|prior:|final:TABMP_FINAL|WON:TABMP_WON|LOST:TABMP_LOST|ABANDONED:TABMP_ABANDONED) ;;
        *) fail '本局已结束。' ;;
    esac
fi
format='{{.Id}} {{index .Config.Labels "tabmp.check"}} {{index .Config.Labels "tabmp.cloud"}} {{index .Config.Labels "tabmp.room"}} {{.State.Running}}'
if actual=$(timeout 10 docker inspect --format "$format" "$c" 2>/dev/null); then
    [[ $actual == "$c managed $id $room true" ||
       ( $action == recover && $actual == "$c managed $id $room false" ) ]] ||
        fail '房间容器已关闭或归属不匹配。'
elif [[ $action == recover && -n $receipt ]] &&
    present=$(timeout 10 docker ps -aq --no-trunc --filter "id=$c" 2>/dev/null) && [[ -z $present ]]; then
    # The daemon may have completed rm before the previous SSH call died.
    # A failed inspect alone never proves absence.
    if [[ -n $claim ]]; then mv -T "$base/recovery" "$base/recovered"; fi
    unlink "$base/retire"
    exit 0
else
    fail '房间容器已关闭或归属不匹配。'
fi
if [[ $action == recover ]]; then
    if [[ -n $receipt ]]; then
        if [[ -n $claim ]]; then mv -T "$base/recovery" "$base/recovered"; fi
        retire_container
        exit 0
    fi
    for mark in cancelled abandoned result finished; do
        if [[ -e $base/$mark || -L $base/$mark ]]; then
            # Recheck an interrupted publication against the retained files.
            # A different terminal state must never be overwritten.
            case "$claim:$mark" in
                final:finished|WON:result|LOST:result|ABANDONED:abandoned) ;;
                *) fail '本局已结束。' ;;
            esac
        fi
    done
    if [[ -e $base/stop || -L $base/stop ]]; then
        # Only the owning supervisor can leave an interrupted stop request.
        [[ $(metadata "$base/stop" '^[0-9a-f]{64}$') == "$c" ]] || fail '房间记录不匹配。'
        if [[ $actual == "$c managed $id $room true" ]]; then
            timeout 20 docker stop -t 6 "$c" >/dev/null 2>&1 || fail '请等本局容器完全停止后重试。'
            actual="$c managed $id $room false"
        fi
        unlink "$base/stop"
    fi
fi
if [[ $action == match ]]; then
    printf 'TABMP_MATCH %s\n' "$id"
    exit 0
fi
if [[ $action == verify ]]; then
    # A stale host dialog may fetch a ticket from a newer 'current' room.
    # Check the exact bytes the dialog holds against this ID's fixed seat.
    if (( $# == 3 )); then
        ticket=$room/seat-1.zip
        regular "$ticket" && (( $(stat -c %s "$ticket") <= 257 * 1024 * 1024 )) &&
            sum=$(sha256sum < "$ticket") && [[ ${sum%% *} == "$3" ]] ||
            fail '房主席位与本局不匹配，请重新接管房间。'
    fi
    exit 0
fi

# Script text is fixed here. Pass only validated revision IDs and fixed file
# names as positional arguments. Do not attach a TTY or forward SSH stdin.
inside() {
    local seconds=$1 script=$2
    shift 2
    timeout "$seconds" docker exec -u 1000:1000 -w /home/probe "$c" bash -euc '
        [[ -d cloud && ! -L cloud ]] || exit 1
        cd cloud
        waiting_empty() {
            [[ -e waiting.empty || -L waiting.empty ]] || return 1
            if [[ -f waiting.empty && ! -L waiting.empty && -O waiting.empty &&
                  $(stat -c "%s %h" waiting.empty) == "1 1" && $(<waiting.empty) == 1 ]]; then return 0; fi
            [[ ! -e waiting.empty && ! -L waiting.empty ]] || exit 1
            return 1
        }
        voting() {
            [[ -e voting || -L voting ]] || return 1
            if [[ -f voting && ! -L voting && -O voting &&
                  $(stat -c "%s %h" voting) == "1 1" && $(<voting) == 1 ]]; then return 0; fi
            # A ballot can end during a poll. Reject a malformed marker
            # only when it still exists, never follow a link.
            [[ ! -e voting && ! -L voting ]] || exit 1
            return 1
        }
        empty_vote() {
            local key
            [[ -f voting.empty && ! -L voting.empty && -O voting.empty &&
                $(stat -c "%s %h" voting.empty) == "32 1" ]] || return 1
            key=$(<voting.empty)
            [[ $key =~ ^[a-f0-9]{32}$ && ! $key =~ ^0+$ ]] || return 1
            printf "%s" "$key"
        }
        checkpoint_file() {
            local part path=saves/$1/checkpoint/$2
            for part in saves "saves/$1" "saves/$1/checkpoint"; do
                [[ -d $part && ! -L $part ]] || return 1
            done
            [[ -f $path && ! -L $path && -s $path && $(stat -c %h "$path") == 1 ]]
        }
    '"$script" cloud "$@" </dev/null 2>/dev/null
}

control_error() {
    if [[ $1 == 75 ]]; then
        printf '%s\n' '执政官投票中，请先在游戏内完成投票，再保存或结束房间。' >&2
        exit 75
    fi
    if [[ $1 == 76 ]]; then
        printf '%s\n' '全员离线，游戏已冻结，请等玩家回席后再暂停或继续。' >&2
        exit 76
    fi
    fail "$2"
}

# docker cp can read a stopped container. Read a single bounded, regular
# member, never extract a tar tree or run the retained image again.
retained_file() {
    local path=$1 limit=$2
    timeout 45 docker cp "$c:/home/probe/cloud/$path" - 2>/dev/null |
        head -c $((limit + 65536)) | python3 -B -c '
import re, shutil, sys, tarfile
with tarfile.open(fileobj=sys.stdin.buffer, mode="r|") as stream:
    item = stream.next()
    if not (item and item.isfile() and not item.issparse() and
            item.name == sys.argv[1] and 0 < item.size <= int(sys.argv[2])):
        sys.exit(1)
    with stream.extractfile(item) as data:
        if sys.argv[1] == "latest":
            revision = data.read()
            if not re.fullmatch(rb"(?:final|[a-f0-9]{32})\n?", revision):
                sys.exit(1)
            sys.stdout.buffer.write(revision)
        else:
            shutil.copyfileobj(data, sys.stdout.buffer)
    if stream.next() is not None:
        sys.exit(1)
sys.stdin.buffer.read()
' "${path##*/}" "$limit" 2>/dev/null
}

# A failed copy of latest is not proof that there were no saves. Only for
# a verified outcome on a stopped container, check its complete directory
# stream without extracting anything. Reject unknown files, links, orphaned
# saves, incomplete tar termination and any Docker failure, including late EOF.
retained_empty() {
    [[ $actual == "$c managed $id $room false" &&
       ( $claim == WON || $claim == LOST || $claim == ABANDONED ) ]] && no_host_archive || return 1
    timeout 60 docker cp "$c:/home/probe/cloud" - 2>/dev/null | python3 -B -c '
import re, sys, tarfile
source = sys.stdin.buffer
seen = set()
remaining = 576 * 1024 * 1024  # input, prepared start and bounded diagnostics
logs = r"cloud/prepare-logs-[a-z0-9_-]{8}(?:/first)?(?:/engine)?"
extended = False
def require(ok):
    if not ok:
        sys.exit(1)

for _ in range(512):
    header = source.read(512)
    if header == bytes(512):
        tail = source.read(65537)
        require(not extended and 512 <= len(tail) <= 65536 and len(tail) % 512 == 0 and not any(tail))
        require("cloud/started" in seen and ("cloud/abandoned" in seen) == (sys.argv[1] == "ABANDONED"))
        # A failed first write may leave only its parent and failure notice.
        # No descendant of saves is permitted anywhere in this manifest.
        require("cloud/saves" not in seen or bool({"cloud/save.failed", "cloud/finish.failed"} & seen))
        sys.exit(0)
    item = tarfile.TarInfo.frombuf(header, "utf-8", "strict")
    # High-resolution timestamps can use a PAX extension. Do not accept
    # extensions that can override the name, size or type being checked.
    if item.type == tarfile.XHDTYPE:
        require(not extended and 0 < item.size <= 512)
        block = source.read(512)
        require(len(block) == 512 and not any(block[item.size:]))
        for line in block[:item.size].splitlines(True):
            require(re.fullmatch(rb"[1-9][0-9]* [acm]time=-?[0-9]+(?:[.][0-9]+)?\n", line)
                    and int(line.split()[0]) == len(line))
        extended = True
        continue
    extended = False
    name = item.name
    require(name not in seen and (name == "cloud" or name.rpartition("/")[0] in seen))
    seen.add(name)
    if item.isdir():
        require(item.size == 0 and (name in ("cloud", "cloud/input", "cloud/prepared", "cloud/saves") or re.fullmatch(logs, name)))
        continue
    require(item.type in (tarfile.REGTYPE, tarfile.AREGTYPE) and 0 <= item.size <= min(remaining, 128 * 1024 * 1024))
    remaining -= item.size
    if name == "cloud/save.failed":
        require(item.size == 32 and re.fullmatch(rb"[a-f0-9]{32}\x00{480}", source.read(512)))
        continue
    if name in ("cloud/started", "cloud/start.accepted", "cloud/abandoned", "cloud/finish.request",
                "cloud/pause.request", "cloud/finish.failed"):
        require(item.size == 1 and source.read(512) == b"1" + bytes(511))
        continue
    require((name == "cloud/runner.alive" and not item.size)
            or re.fullmatch(r"cloud/(?:input|prepared)/(?:session[.]zx(?:sav|check)|slot[.]txt|settings[.]txt|header[.]txt|start[.]bin|grid[.]bin)", name)
            or re.fullmatch(logs + r"/(?:[^/]+[.]log|ZXLog_[^/]+[.]txt)", name))
    size = (item.size + 511) // 512 * 512
    while size:
        count = min(size, 65536)
        require(len(source.read(count)) == count)
        size -= count
sys.exit(1)
' "$claim" 2>/dev/null
}

if [[ $action == status ]]; then
    state=$(inside 10 '
        ballot() {
            if voting; then
                printf _VOTE
                if key=$(empty_vote); then printf ":%s" "$key"; fi
            fi
        }
        if [[ -e finished || -e abandoned ]]; then echo TABMP_ENDING
        elif [[ -e finish.request ]]; then
            printf TABMP_ENDING
            ballot
        elif [[ -f cancelled && ! -L cancelled && $(stat -c %s cancelled) == 1 && $(<cancelled) == 1 ]]; then echo TABMP_ENDING
        elif [[ ! -f started || -L started || $(stat -c %s started) != 1 || $(<started) != 1 ]]; then echo TABMP_LOBBY
        else
            if ! voting && waiting_empty; then
                if [[ -f pause.request && ! -L pause.request ]]; then printf TABMP_PAUSED_EMPTY
                else printf TABMP_RUNNING_EMPTY; fi
            else
                if [[ -f paused && ! -L paused ]]; then printf TABMP_PAUSED; else printf TABMP_RUNNING; fi
                ballot
            fi
            if [[ -f finish.failed && ! -L finish.failed && $(stat -c %s finish.failed) == 1 && $(<finish.failed) == 1 ]]; then printf _FAILED; fi
        fi
    ') || fail '无法读取房间状态。'
    challenge=
    if [[ $state =~ ^TABMP_(ENDING|PAUSED|RUNNING)_VOTE:([a-f0-9]{32})(_FAILED)?$ ]]; then
        challenge=${BASH_REMATCH[2]}
        state=${state/:$challenge/}
    fi
    [[ $state =~ ^TABMP_(ENDING(_VOTE)?|LOBBY|(PAUSED|RUNNING)(_VOTE|_EMPTY)?(_FAILED)?)$ ]] || fail '无法读取房间状态。'
    options=$(metadata "$base/options" '^[1-6] (0|[1-9][0-9]{2,5})$') &&
        (( ${options#* } == 0 || (${options#* } >= 240 && ${options#* } <= 100000) )) ||
        fail '无法读取房间参数。'
    code=
    if [[ -e $room/code || -L $room/code ]]; then
        code=$(metadata "$room/code" '^[1-9][0-9]{7}$') || fail '房间号无效。'
    fi
    # Keep the original status line for clients which do not know about
    # ballots. A queued finish cannot proceed until the vote is resolved.
    basic=${state%_FAILED}
    status=${basic%_EMPTY}
    printf '%s\nTABMP_OPTIONS %s\n' "${status%_VOTE}" "$options"
    if [[ $basic == *_EMPTY ]]; then echo TABMP_EMPTY; fi
    if [[ $basic == *_VOTE ]]; then echo TABMP_VOTING; fi
    if [[ -n $challenge ]]; then printf 'TABMP_VOTING_EMPTY %s\n' "$challenge"; fi
    if [[ -n $code ]]; then printf 'TABMP_CODE %s\n' "$code"; fi
    # Report the server-to-server leg separately from each player's route.
    # Never echo log text. Keep status usable on older rooms and during cleanup.
    if [[ ${options%% *} != 1 ]] && regular "$room/public.log"; then
        LC_ALL=C awk '
            /^EDGE data path=public$/ {route="PUBLIC"}
            /^EDGE data path=netbird$/ {route="NETBIRD"}
            /^EDGE sessions=[0-9]+ raw=[0-9]+ encoded=[0-9]+$/ {route="RECONNECTING"}
            /^EDGE unavailable, using direct connections$/ {route="DIRECT"}
            END {if (route) print "TABMP_EDGE_" route}
        ' "$room/public.log" 2>/dev/null || true
    fi
    # The host may leave and reclaim seat 1 more than once before game start.
    if [[ $state == TABMP_LOBBY ]] && regular "$room/room.log"; then
        awk '/^TAKEN  1$/ {host="TABMP_HOST_TAKEN"}
             /^VACANT  1$/ {host=""}
             /^RECALL  1$/ {host="TABMP_HOST_RECALL"}
             END {if (host) print host}' "$room/room.log"
    fi
    if [[ $state == *_FAILED ]]; then echo TABMP_FINISH_FAILED; fi
    exit 0
fi

if [[ $action == begin ]]; then
    # SSH has already selected and locked this exact room. Only an
    # invitation room has a way to grant the vacant seats after launch.
    metadata "$room/code" '^[1-9][0-9]{7}$' >/dev/null &&
        metadata "$base/options" '^[2-6] (0|[1-9][0-9]{2,5})$' >/dev/null ||
        fail '仅支持房间号邀请的房间提前开始。'
    # The engine checks seat 1 on the admission thread. A TAKEN line
    # alone is stale as soon as a lobby socket disconnects. Do not leave
    # a pending start for a later host if the operation times out.
    inside 10 '
        umask 077
        set -C
        mark() {
            [[ -f $1 && ! -L $1 && -O $1 && $(stat -c "%s %h" "$1") == "1 1" && $(<"$1") == 1 ]]
        }
        waiting() {
            for f in started finished abandoned cancelled cancel.request finish.request voting; do
                [[ ! -e $f && ! -L $f ]] || return 1
            done
        }
        waiting || exit 2
        if mark start.accepted; then exit 0; fi
        for f in start.accepted start.request start.request.tmp; do
            [[ ! -e $f && ! -L $f ]] || exit 1
        done
        clear_request() {
            if mark start.request; then unlink start.request; fi
        }
        trap clear_request EXIT
        printf 1 >start.request.tmp
        mv -T start.request.tmp start.request
        while (( SECONDS < 5 )); do
            if mark start.accepted || mark started; then exit 0; fi
            waiting && mark start.request || exit 2
            sleep .1
        done
        exit 2
    ' >/dev/null || fail '未能提前开始。请先让房主入场，再确认房间仍在等候。'
    echo TABMP_STARTING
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
                ! -e voting && ! -L voting && ! -e abandoned && ! -L abandoned &&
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

if [[ $action == fetch ]]; then
    # Read only a published manual revision. The engine releases the
    # request after writing latest and any failure notice. Neither a
    # renamed directory alone nor a pending final save is sufficient.
    req=$(inside 10 '
        archived() { echo archived; exit 0; }
        marker() {
            [[ -f $1 && ! -L $1 && -O $1 && $(stat -c "%s %h" "$1") == "$2 1" ]]
        }
        marker started 1 && [[ $(<started) == 1 ]] || archived
        for name in save.request finish.request finished abandoned cancelled; do
            [[ ! -e $name && ! -L $name ]] || archived
        done
        marker latest 32 || archived
        key=$(<latest)
        [[ $key =~ ^[a-f0-9]{32}$ ]] || archived
        if [[ -e save.failed || -L save.failed ]]; then
            marker save.failed 32 || archived
            failed=$(<save.failed)
            [[ $failed =~ ^[a-f0-9]{32}$ && $failed != "$key" ]] || archived
        fi
        for name in session.zxsav session.zxcheck; do
            checkpoint_file "$key" "$name" || archived
        done
        printf "%s" "$key"
    ') || fail '未能完整读取存档。'
    # A failed Docker command cannot tell us whether a newer save exists.
    if [[ $req == archived ]]; then download_archived; fi
    [[ $req =~ ^[0-9a-f]{32}$ ]] || fail '未能完整读取存档。'
    if [[ -e $base/latest || -L $base/latest ]]; then
        prior=$(metadata "$base/latest" "$revision") || fail '暂无可下载的存档。'
        if [[ $prior == "$req" ]]; then download_archived; fi
    fi
elif [[ $action != collect && $action != recover ]]; then
    # Publishing tickets starts the lobby. Only the first verified tick
    # makes the engine ready to consume an in-game save request.
    inside 10 '
        [[ -f started && ! -L started && $(stat -c %s started) == 1 && $(<started) == 1 ]]
        if [[ -e abandoned || -L abandoned ]]; then exit 76; fi
    ' >/dev/null || {
        if [[ $? == 76 ]]; then fail '房间正在关闭，请取回此前保存的版本。'; fi
        if [[ $action == save ]]; then fail '对局尚未开始，请等待所有玩家入场后再保存。'; fi
        fail '对局尚未开始，请等待所有玩家入场。'
    }
fi
if [[ $action == abandon ]]; then
    # The SSH host confirms the exact vacancy observed in status. Only the
    # running engine can acknowledge that all players are still absent.
    inside 10 '
        set -C
        umask 077
        eligible() {
            voting && [[ $(empty_vote) == "$1" && ! -e finished && ! -L finished &&
                ! -e cancelled && ! -L cancelled && ! -e abandoned && ! -L abandoned ]]
        }
        acknowledged() {
            [[ -f abandoned && ! -L abandoned && -O abandoned &&
               $(stat -c "%s %h" abandoned) == "1 1" && $(<abandoned) == 1 ]]
        }
        eligible "$1" || exit 2
        [[ ! -e abandon.request && ! -L abandon.request &&
           ! -e abandon.request.tmp && ! -L abandon.request.tmp ]] || exit 2
        printf "%s" "$1" >abandon.request.tmp
        mv -T abandon.request.tmp abandon.request
        while (( SECONDS < 5 )); do
            if acknowledged; then exit 0; fi
            if ! eligible "$1"; then acknowledged || exit 2; exit 0; fi
            sleep .1
        done
        exit 2
    ' "$4" >/dev/null || fail '未确认放弃未保存进度。房间状态可能已变化，请重新查看房间。'
    # Wait for the runner to preserve older checkpoints before announcing
    # the terminal result. This is never a new save or lobby cancellation.
    echo TABMP_ENDING
    exit 0
fi
if [[ $action == pause || $action == resume || $action == finish ]]; then
    # Do not trust an existing marker, and never replace an unexpected
    # object. Pause/resume only acknowledge a state seen by the engine.
    state=$(inside 30 '
        set -C
        umask 077
        if voting; then exit 75; fi
        [[ ! -e abandoned && ! -L abandoned ]] || exit 1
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
        if waiting_empty; then exit 76; fi
        changed=0
        if [[ $1 == pause ]]; then
            if [[ ! -e pause.request && ! -L pause.request ]]; then changed=1; fi
            mark pause.request
        elif [[ -e pause.request || -L pause.request ]]; then
            [[ -f pause.request && ! -L pause.request && -O pause.request &&
                $(stat -c "%s %h" pause.request) == "1 1" && $(<pause.request) == 1 ]] || exit 1
            unlink pause.request
            changed=1
        fi
        while (( SECONDS < 20 )); do
            [[ ! -L paused && ! -e finish.request && ! -e finished ]] || exit 1
            # A disconnect may win between the initial check and engine
            # acknowledgement. Only undo changes made by this request.
            if waiting_empty; then
                if (( changed )); then
                    if [[ $1 == resume ]]; then mark pause.request
                    elif [[ -f pause.request && ! -L pause.request && -O pause.request &&
                        $(stat -c "%s %h" pause.request) == "1 1" && $(<pause.request) == 1 ]]; then
                        unlink pause.request
                    fi
                fi
                exit 76
            fi
            if [[ $1 == pause && -f paused ]]; then echo TABMP_PAUSED; exit 0; fi
            if [[ $1 == resume && ! -e paused ]]; then echo TABMP_RUNNING; exit 0; fi
            if voting; then exit 75; fi
            sleep .15
        done
        exit 1
    ' "$action") && [[ $state =~ ^TABMP_(ENDING|PAUSED|RUNNING)$ ]] ||
        control_error "$?" '房间尚未确认操作，请刷新状态后重试。'
    printf '%s\n' "$state"
    exit 0
fi
if [[ $action == save ]]; then
    req=$(python3 -c 'import secrets; print(secrets.token_hex(16))')
    [[ $req =~ ^[0-9a-f]{32}$ ]] || fail '无法创建保存请求。'
    inside 130 '
        umask 077
        if voting; then exit 75; fi
        [[ ! -e finish.request && ! -L finish.request && ! -e finished &&
           ! -e abandoned && ! -L abandoned ]] || exit 1
        [[ ! -e save.request && ! -L save.request && ! -e saves/$1 ]] || exit 1
        [[ ! -e save.request.tmp && ! -L save.request.tmp ]] || exit 1
        set -C
        printf "%s" "$1" >save.request.tmp
        mv -T save.request.tmp save.request
        failed() {
            [[ -f save.failed && ! -L save.failed && $(stat -c %s save.failed) -le 33 &&
               $(<save.failed) == "$1" ]]
        }
        while (( SECONDS < 120 )); do
            # The engine renames the pair before publishing the revision.
            # A failure updating latest or finished can leave a complete
            # directory. Wait for the engine to release the request and
            # require positive publication even if writing save.failed failed.
            if [[ ! -e save.request ]]; then
                if [[ ! -L save.request && -d saves/$1/checkpoint && -f latest && ! -L latest &&
                      -O latest && $(stat -c "%s %h" latest) == "32 1" && $(<latest) == "$1" ]]; then
                    if failed "$1"; then exit 1; fi
                    exit 0
                fi
                if voting; then exit 75; fi
                exit 1
            fi
            # Once published the request belongs to the engine. Do not
            # unlink metadata while it could be reading the revision.
            if voting; then exit 75; fi
            if failed "$1"; then exit 1; fi
            # A request racing with the last tick must release the lock so
            # the cleanup can collect the final checkpoint before shutdown.
            if [[ -e finished || -e abandoned ]]; then exit 1; fi
            sleep 0.25
        done
        exit 1
    ' "$req" >/dev/null || control_error "$?" '本次保存失败或超时，可重试或取回之前的存档。'
elif [[ $action == recover ]]; then
    # A prior checkpoint may be recovered, but no error exit or ordinary
    # save can ever be upgraded to a confirmed final tick.
    if [[ $claim != final && $actual != "$c managed $id $room false" ]]; then
        fail '请等本局容器完全停止后重试。'
    fi
    if req=$(retained_file latest 33); then
        [[ $req =~ $revision ]] || fail '没有可归档的保存版本。'
    elif [[ $claim == WON || $claim == LOST || $claim == ABANDONED ]]; then
        retained_empty || fail '未能完整读取存档。'
        req=empty
    else
        fail '没有可归档的保存版本。'
    fi
    if [[ $claim == final ]]; then
        retained_file finished 32 | cmp -s - <(printf '%s' "$req") ||
            fail '无法核对末帧存档标记。'
    fi
    if [[ -e $base/finished || -L $base/finished ]]; then
        [[ $(metadata "$base/finished" "$revision") == "$req" ]] || fail '末帧存档信息不完整。'
    elif [[ -e $base/result || -L $base/result ]]; then
        [[ $(metadata "$base/result" '^(WON|LOST)$') == "$claim" ]] || fail '无法确认本局胜负。'
    elif [[ -e $base/abandoned || -L $base/abandoned ]]; then
        regular "$base/abandoned" && [[ $(stat -c %s "$base/abandoned") == 1 && $(<"$base/abandoned") == 1 ]] ||
            fail '无法确认放弃未保存进度的状态。'
    fi
elif [[ $action == collect ]]; then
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
publish_recovery() {
    # The supervisor records the verified game outcome separately from the
    # contents of any earlier save. Retry interrupted publication only once.
    case $claim in
        final) mark=finished; value=$req ;;
        WON|LOST) mark=result; value=$claim ;;
        ABANDONED) mark=abandoned; value=1 ;;
        prior) mark= ;;
    esac
    if [[ -n $mark && ! -e $base/$mark ]]; then
        pointer=$(mktemp "$base/.$mark-XXXXXXXX")
        printf '%s' "$value" >"$pointer"
        mv -T "$pointer" "$base/$mark"
        pointer=
    fi
    pointer=$(mktemp "$base/.retire-XXXXXXXX")
    if [[ $req == empty ]]; then printf 'empty\n' >"$pointer"
    else archive_receipt "$req" >"$pointer"; fi
    mv -T "$pointer" "$base/retire"
    pointer=
    mv -T "$base/recovery" "$base/recovered"
    if [[ $claim == final ]]; then printf '%s\n' finished; fi
    # The terminal state and archive are durable even if Docker is unavailable.
    # A subsequent fetch will retry only stop/rm, never copy the save again.
    retire_container || true
}
if [[ $action == recover && $req == empty ]]; then
    publish_recovery
    exit 0
fi
# Before retiring a container, even a previously archived revision must
# still match both original files. Never replace a conflicting local copy.
if [[ $action == recover || ( $action == collect && -f $base/closing ) || ( ! -e $target && ! -L $target ) ]]; then
    stage=$(mktemp -d "$base/saves/.partial-XXXXXXXX")
    remaining=$((256 * 1024 * 1024 - 288))
    for name in session.zxsav session.zxcheck; do
        if [[ $action == recover ]]; then
            retained_file "saves/$req/checkpoint/$name" $((128 * 1024 * 1024)) >"$stage/$name" ||
                fail '未能完整读取存档。'
        else
            inside 30 '
                checkpoint_file "$1" "$2" || exit 1
                cat -- "saves/$1/checkpoint/$2"
            ' "$req" "$name" | head -c $((128 * 1024 * 1024 + 1)) >"$stage/$name" || fail '未能完整读取存档。'
        fi
        size=$(stat -c %s "$stage/$name")
        (( size > 0 && size <= 128 * 1024 * 1024 && size <= remaining )) || fail '无效的存档大小。'
        remaining=$((remaining - size))
    done
    if [[ -e $target || -L $target ]]; then
        directory "$target" || fail '存档版本不完整。'
        for name in session.zxsav session.zxcheck; do
            regular "$target/$name" && cmp -s "$stage/$name" "$target/$name" || fail '同名归档内容不一致。'
        done
        cleanup
    else
        mv -T "$stage" "$target"
    fi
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
if [[ $action == recover ]]; then
    publish_recovery
elif [[ $action == collect ]]; then
    published=$(metadata "$base/latest" "$revision") && [[ $published == "$req" ]] ||
        fail '无法确认已归档的存档版本。'
    # A failed docker exec is not evidence that the marker was absent.
    # Require an explicit answer for *both* cases so cleanup can retry.
    state=$(inside 10 '
        if [[ -f finished && ! -L finished ]]; then
            size=$(stat -c %s finished) || exit 1
            if [[ $size == ${#1} ]]; then
                value=$(cat finished) || exit 1
                if [[ $value == "$1" ]]; then echo finished; exit 0; fi
            fi
        fi
        echo prior
    ' "$published") || fail '无法核对末帧存档标记。'
    if [[ -f $base/closing && ! -L $base/closing ]]; then
        archive_receipt "$published" >"$base/.retire" || fail '无法确认已归档的存档版本。'
    fi
    case "$state" in
        finished) printf '%s\n' finished ;;
        prior) ;;
        *) fail '末帧存档标记响应无效。' ;;
    esac
fi
if [[ $action == fetch ]]; then download_archived; fi
exec 8<&- 7<&-
if [[ $action == save ]]; then
    send_archive "$target"
fi
