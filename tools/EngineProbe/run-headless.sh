#!/usr/bin/env bash
# Run an offline test or a managed room in a prepared 64-bit Wine prefix.
set -euo pipefail
umask 077
if [[ ( $# != 3 && $# != 4 ) || ! $3 =~ ^(0|[1-9][0-9]{0,5})$ ]] || (( 10#$3 > 100000 )); then
    echo "Usage: $0 GAME_DIRECTORY RECORDING_COPY TICKS [--fast|--record|--capture|--resume|--recover|--authority|--benchmark|--extend|--sample|--warm-projectile] (1..100000)" >&2
    exit 2
fi

here=$(cd "$(dirname "$0")" && pwd -P)
game=$(cd "$1" && pwd -P)
recording=$(cd "$2" && pwd -P)
ticks=$3
managed=0
if [[ ${4:-} == --authority && ${TABMP_AUTHORITY_ROOM:-} == 1 && ${TABMP_PROBE_SLOT:-} == 0 && -n ${TABMP_CLOUD_STORAGE:-} ]]; then
    managed=1
fi
if (( ticks == 0 && !managed )); then
    echo 'Only a managed authority room can run without a tick limit' >&2
    exit 2
fi
start=0
import_phase=${TABMP_CLOUD_IMPORT:-}
if [[ -n $import_phase ]] && [[ ${4:-} != --record || $ticks != 1 || ! $import_phase =~ ^(convert|prepare|new)$ ]]; then
    echo 'Use cloud-prepare.sh for tick-zero imports' >&2
    exit 2
fi
case ${4:-} in
    '') export TABMP_ENGINE_PROBE=headless ;;
    --fast|--record|--capture|--recover|--resume|--authority|--benchmark|--extend|--sample|--warm-projectile) export TABMP_ENGINE_PROBE="headless-${4:2}" ;;
    *) echo 'Unknown probe mode' >&2; exit 2 ;;
esac
if [[ ${4:-} == --resume || ${4:-} == --recover ]]; then
    split=$(<"$recording/cut.txt")
    if [[ ! $split =~ ^[1-9][0-9]{0,4}$ ]] || (( 10#$split >= ticks )); then
        echo 'Expected 0 < cut < ticks' >&2
        exit 2
    fi
    if [[ $4 == --resume ]]; then start=$split; fi
fi
bin=$(cd "${TABMP_PROBE_BIN:-$here}" && pwd -P)
exe='They Are Billions Unofficial Multiplayer Mod.exe'
: "${WINEPREFIX:?Set WINEPREFIX to the test prefix with .NET Framework 4.8 installed}"
inputs=("$recording"/session.zx{sav,check})
timeout_base=240
if [[ ${4:-} == --record ]]; then
    if [[ $import_phase == new ]]; then
        inputs=("$recording/settings.txt")
        if [[ -n $(find "$recording" -mindepth 1 -maxdepth 1 ! -name settings.txt -print -quit) ]]; then
            echo 'Generate a new game only from a fresh map settings directory' >&2
            exit 2
        fi
    elif [[ -n $(find "$recording" -mindepth 1 -maxdepth 1 ! -name session.zxsav ! -name session.zxcheck -print -quit) ]]; then
        echo 'Record only into a fresh copy of the save pair' >&2
        exit 2
    fi
    args=(--record --bot-seed 451 --continue)
    # Use the original launcher's host update order in the room header.
    # Replay workers cannot enable tiled updates for a sequential recording.
    if [[ -n $import_phase ]]; then args=(--multicore "${args[@]}"); fi
elif [[ ${4:-} == --sample ]]; then
    if (( ticks < 240 )) || [[ ${TABMP_PROBE_BASELINE:-} != 1 ]] ||
       [[ -n $(find "$recording" -mindepth 1 -maxdepth 1 ! -name session.zxsav ! -name session.zxcheck \
              ! -name header.txt ! -name start.bin ! -name grid.bin ! -name console.log -print -quit) ]]; then
        echo 'Use extend.py --from-start on a fresh start directory for at least 240 ticks' >&2
        exit 2
    fi
    inputs+=("$recording"/{header.txt,start.bin,grid.bin})
    args=(--bot-seed 451 --replay)
elif [[ ${4:-} == --authority ]]; then
    timeout_base=480
    if [[ ${TABMP_AUTHORITY_ROOM:-} == 1 && ${TABMP_PROBE_SLOT:-} == 0 ]]; then
        timeout_base=960
    elif [[ ! ${TABMP_PROBE_PLAYERS:-} =~ ^[2-6]$ ]]; then
        echo 'Single-seat sessions require room.py' >&2
        exit 2
    fi
    if [[ ! ${TABMP_PROBE_SLOT:-} =~ ^[0-6]$ || ! ${TABMP_PROBE_PLAYERS:-} =~ ^[1-6]$ ]] ||
       (( (ticks != 0 && ticks < 240) || TABMP_PROBE_SLOT > TABMP_PROBE_PLAYERS )); then
        echo 'Use authority.py to start a bounded group' >&2
        exit 2
    fi
    inputs+=("$recording"/{header.txt,start.bin,grid.bin})
    args=(--bot-seed "$((450 + TABMP_PROBE_SLOT))" --replay)
else
    inputs+=("$recording"/{header.txt,hashes.bin})
    if [[ ${4:-} == --benchmark || ${4:-} == --extend ]]; then
        inputs+=("$recording"/{start.bin,grid.bin,commands.bin})
    fi
    args=(--replay)
fi
for file in "$bin/$exe" "$bin/TABMP.Multiplayer.dll" "$game/TheyAreBillions.exe" "${inputs[@]}"; do
    if [[ ! -s $file ]]; then
        echo "Missing test input $file" >&2
        exit 2
    fi
done
if [[ ${4:-} == --extend ]]; then
    size=$(stat -c %s "$recording/hashes.bin")
    if (( size % 528 != 0 || size >= ticks * 528 )) || [[ ${TABMP_PROBE_BASELINE:-} != 1 ]]; then
        echo "Use extend.py with a shorter, complete reference" >&2
        exit 2
    fi
elif [[ ${4:-} != --record && ${4:-} != --authority && ${4:-} != --sample ]] && (( $(stat -c %s "$recording/hashes.bin") < ticks * 528 )); then
    echo "Recording contains fewer than $ticks complete checksums" >&2
    exit 2
fi

unset DISPLAY WAYLAND_DISPLAY
export WINEDLLOVERRIDES='mshtml=;winemenubuilder.exe=;d3dcompiler_43,d3dx9_43=n,b;d3d9,d3d11,dxgi,opengl32='
# A private room clone is thrown away after the run. Background generation
# of .NET native images in that clone can compete with one of the four
# game workers. Keep this process-local and leave installed images intact.
if [[ ${TABMP_CLOUD_NO_NGEN:-0} == 1 ]]; then WINEDLLOVERRIDES+=';mscorsvw.exe='; fi
export WINEDEBUG=${WINEDEBUG:--all,err+all}
instance=probe$(date +%s)$$
cd "$bin"
# The default Wine Z: mapping points at the Linux filesystem root.
status=0
guard=(timeout -k 5s "$((timeout_base + ticks / 10))s")
# room.py supervises managed sessions, including intentional long pauses.
if (( managed )); then guard=(); fi
"${guard[@]}" wine "$exe" --auto --unattended \
    --game-dir "Z:${game//\//\\}" --window 800x600 --instance "$instance" \
    "${args[@]}" "Z:${recording//\//\\}" --max-ticks "$ticks" --ticks-per-frame 1 --no-draw-trace || status=$?
# room.py checks the engine's independent acknowledgement. A cancelled
# lobby or an explicitly abandoned empty ballot has no completed journal.
if (( managed && (status == 20 || status == 21) )); then exit "$status"; fi
if [[ ${4:-} == --record ]]; then
    if [[ -n $import_phase ]]; then
        log="$bin/logs/TABMP_record_woven_$instance.log"
        if [[ -f $log ]]; then cp "$log" "$recording/probe-record.log"; fi
        if (( status )); then exit "$status"; fi
        grep -Fq "CLOUD IMPORT phase=$import_phase ticks=0" "$recording/probe-record.log"
        if [[ -s $recording/hashes.bin || -s $recording/commands.bin ]]; then
            echo 'Import unexpectedly advanced the game' >&2
            exit 1
        fi
        if [[ $import_phase == convert ]]; then
            test -s "$recording/checkpoint/session.zxsav"
            test -s "$recording/checkpoint/session.zxcheck"
        else
            for name in session.zxsav session.zxcheck header.txt start.bin grid.bin; do test -s "$recording/$name"; done
        fi
        exit 0
    fi
    if (( status )); then exit "$status"; fi
    test -s "$recording/checkpoint/session.zxsav"
    test -s "$recording/checkpoint/session.zxcheck"
    cp "$bin/logs/TABMP_record_woven_$instance.log" "$recording/probe-record.log"
    exit 0
fi
if (( ticks == 0 )); then
    # A live session does not retain the per-tick reference recording.
    # room.finish moves the launch log out of the Wine prefix after exit.
    if (( status )); then exit "$status"; fi
    test -s "$bin/logs/TABMP_replay_woven_$instance.log"
    exit 0
fi
shopt -s nullglob
results=("$recording"/replay-*-"$instance"/hashes.bin)
if (( ${#results[@]} != 1 )); then
    echo "Expected exactly one result for $instance" >&2
    exit 1
fi
log="$bin/logs/TABMP_replay_woven_$instance.log"
cp "$log" "${results[0]%/*}/probe-replay.log"
if (( status )); then exit "$status"; fi
if [[ ${4:-} == --authority ]]; then exit 0; fi  # authority.py compares independent runs.
if [[ ${4:-} == --sample ]]; then
    grep -Eq "SAMPLE GENERATED seed=451 orders=[1-9][0-9]* ticks=$ticks " "$log"
    exit 0
fi
if [[ ${4:-} == --extend ]]; then
    # Only the prefix is known here. extend.py checks the generated journal
    # and starts a separate process to verify every frame before publishing.
    grep -q "EXTEND GENERATED prefix=$((size / 528)) ticks=$ticks " "$log"
    exit 0
fi
if [[ ${4:-} == --warm-projectile ]]; then
    grep -q 'CLOCK PROBE projectile template ready before tick 0, NextId=' "$log" || exit 1
fi
python3 "$here/check_replay.py" "$recording/hashes.bin" "${results[0]}" "$ticks" --start "$start" --headless-log "$log"
