#!/usr/bin/env bash
# Build the standalone helpers without a game install, SDK or NuGet.
set -euo pipefail
cd "$(dirname "$0")"
out=../dist/TABMP-relay
mkdir -p "$out"
export CGO_ENABLED=0
build_target() {
    GOOS="$1" GOARCH="$2" go build -trimpath -buildvcs=false -ldflags="-s -w" -o "$out/$3" .
}
build_target windows amd64 tabmp-relay.exe
build_target linux amd64 tabmp-relay-linux-amd64
build_target linux arm64 tabmp-relay-linux-arm64
cp README.md ../LICENSE tabmp-relay.service tabmp-relay.env.example start-sync.sh "$out/"
(
    cd "$out"
    files=(tabmp-relay.exe tabmp-relay-linux-amd64 tabmp-relay-linux-arm64 README.md LICENSE tabmp-relay.service tabmp-relay.env.example start-sync.sh)
    sha256sum "${files[@]}" > SHA256SUMS
    zip -q -X - "${files[@]}" SHA256SUMS > ../TABMP-relay.zip
)
echo "Built dist/TABMP-relay.zip"
