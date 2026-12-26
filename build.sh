#!/usr/bin/env bash
# Builds the mod and the launcher and assembles dist/TABMP-<version>/ (what goes into LS2 on the user's PC) and the
# release zip dist/TABMP-<version>.zip (build.ps1 does the same on Windows).
# Needs (not in git): refs/DXVision.woven.dll, the engine to compile against, made from your own copy of the game.
# On Windows, build.ps1 makes it (tools/MakeRefs); elsewhere copy it from a Windows build or from a mod install's
# engine\DXVision.TABMP.dll. Harmony and Mono.Cecil come from NuGet.
set -euo pipefail
cloud=0
room_args=()
if [[ $# == 1 && ${1:-} == --with-cloud-room ]]; then
    cloud=1
elif [[ $# == 2 && ${1:-} == --cloud-room-zip && -n ${2:-} ]]; then
    cloud=1
    room_zip=$(realpath -e -- "$2")
    room_args=(--room-zip "$room_zip")
elif (( $# )); then
    echo "Usage: $0 [--with-cloud-room | --cloud-room-zip <server-room.zip>]" >&2
    exit 2
fi
cd "$(dirname "$0")"
command -v go >/dev/null || { echo "Install Go 1.21+ to build the bundled relay." >&2; exit 1; }
export DOTNET_CLI_TELEMETRY_OPTOUT=1
VER=$(grep -oP 'Version = "\K[^"]+' mod/TABMP.LS2/TABMP/ModInfo.cs)
EDITION=$(grep -oP 'Edition = "\K(?:stability|catchup)\.\d+' mod/TABMP.LS2/TABMP/ModInfo.cs)
VER="$VER-$EDITION"
if (( cloud )); then
    command -v python3 >/dev/null || { echo "Install Python 3.9+ to package CloudRoom." >&2; exit 1; }
    VER="$VER-cloud"
fi
OUT=dist/TABMP-$VER
rm -rf "./$OUT"; mkdir -p "$OUT"
dotnet build -c Release mod/TABMP.LS2.Launcher/TABMP.LS2.Launcher.csproj -v q -nologo
B=mod/TABMP.LS2.Launcher/bin/Release/net48
cp "$B/They Are Billions Unofficial Multiplayer Mod.exe" "$B/TABMP.Multiplayer.dll" "$B/0Harmony.dll" "$B/Mono.Cecil.dll" "$OUT/"
cp mod/dist-files/* "$OUT/"
(cd relay && go run ./cmd/bundle "../$OUT")
if (( cloud )); then
    python3 -B tools/EngineProbe/package_cloud.py "$OUT" "${room_args[@]}"
fi
(cd "$OUT" && zip -q -X -r - . > "../TABMP-$VER.zip")
(cd "$OUT" && find . -type f -exec sha256sum {} +)
echo "== $OUT"
