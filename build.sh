#!/usr/bin/env bash
# Builds the mod and the launcher and assembles dist/TABMP-<version>/ (what goes into LS2 on the user's PC) and the
# release zip dist/TABMP-<version>.zip (build.ps1 does the same on Windows).
# Needs (not in git): refs/DXVision.woven.dll, the engine to compile against, made from your own copy of the game.
# On Windows, build.ps1 makes it (tools/MakeRefs); elsewhere copy it from a Windows build or from a mod install's
# engine\DXVision.TABMP.dll. Harmony and Mono.Cecil come from NuGet.
set -euo pipefail
cd "$(dirname "$0")"
command -v go >/dev/null || { echo "Install Go 1.21+ to build the bundled relay." >&2; exit 1; }
export DOTNET_CLI_TELEMETRY_OPTOUT=1
VER=$(grep -oP 'Version = "\K[^"]+' mod/TABMP.LS2/TABMP/ModInfo.cs)
EDITION=$(grep -oP 'Edition = "\K(?:stability|catchup)\.\d+' mod/TABMP.LS2/TABMP/ModInfo.cs)
VER="$VER-$EDITION"
OUT=dist/TABMP-$VER
rm -rf "./$OUT"; mkdir -p "$OUT"
dotnet build -c Release mod/TABMP.LS2.Launcher/TABMP.LS2.Launcher.csproj -v q -nologo 2>&1 | grep -E " error |Error\(s\)" | sort -u
B=mod/TABMP.LS2.Launcher/bin/Release/net48
cp "$B/They Are Billions Unofficial Multiplayer Mod.exe" "$B/TABMP.Multiplayer.dll" "$B/0Harmony.dll" "$B/Mono.Cecil.dll" "$OUT/"
cp mod/dist-files/* "$OUT/"
(cd relay && go run ./cmd/bundle "../$OUT")
(cd "$OUT" && zip -q -X -r - . > "../TABMP-$VER.zip")
(cd "$OUT" && find . -type f -exec sha256sum {} +)
echo "== $OUT"
