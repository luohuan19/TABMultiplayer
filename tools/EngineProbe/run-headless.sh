#!/usr/bin/env bash
# Run a bounded offline replay in a prepared 64-bit Wine prefix.
set -euo pipefail
umask 077
if [[ ( $# != 3 && ( $# != 4 || $4 != --fast ) ) || ! $3 =~ ^[1-9][0-9]{0,5}$ ]] || (( 10#$3 > 100000 )); then
    echo "Usage: $0 GAME_DIRECTORY RECORDING_COPY TICKS [--fast] (1..100000)" >&2
    exit 2
fi

here=$(cd "$(dirname "$0")" && pwd -P)
game=$(cd "$1" && pwd -P)
recording=$(cd "$2" && pwd -P)
ticks=$3
bin=$(cd "${TABMP_PROBE_BIN:-$here}" && pwd -P)
exe='They Are Billions Unofficial Multiplayer Mod.exe'
: "${WINEPREFIX:?Set WINEPREFIX to the test prefix with .NET Framework 4.8 installed}"
for file in "$bin/$exe" "$bin/TABMP.Multiplayer.dll" "$game/TheyAreBillions.exe" \
            "$recording"/{header.txt,session.zxsav,session.zxcheck,hashes.bin}; do
    if [[ ! -s $file ]]; then
        echo "Missing test input $file" >&2
        exit 2
    fi
done
if (( $(stat -c %s "$recording/hashes.bin") < ticks * 528 )); then
    echo "Recording contains fewer than $ticks complete checksums" >&2
    exit 2
fi

unset DISPLAY WAYLAND_DISPLAY
export WINEDLLOVERRIDES='mshtml=;winemenubuilder.exe=;d3dcompiler_43,d3dx9_43=n,b;d3d9,d3d11,dxgi,opengl32='
export TABMP_ENGINE_PROBE=headless
if [[ ${4:-} == --fast ]]; then
    export TABMP_ENGINE_PROBE=headless-fast
fi
export WINEDEBUG=${WINEDEBUG:--all,err+all}
instance=probe$(date +%s)$$
cd "$bin"
# The default Wine Z: mapping points at the Linux filesystem root.
timeout -k 5s "$((240 + ticks / 10))s" wine "$exe" --auto --unattended \
    --game-dir "Z:${game//\//\\}" --window 800x600 --instance "$instance" \
    --replay "Z:${recording//\//\\}" --max-ticks "$ticks" --ticks-per-frame 1 --no-draw-trace
shopt -s nullglob
results=("$recording"/replay-*-"$instance"/hashes.bin)
if (( ${#results[@]} != 1 )); then
    echo "Expected exactly one result for $instance" >&2
    exit 1
fi
python3 "$here/check_replay.py" "$recording/hashes.bin" "${results[0]}" "$ticks" \
    --headless-log "$bin/logs/TABMP_replay_woven_$instance.log"
