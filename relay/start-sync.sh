#!/usr/bin/env bash
# Start a foreground private TABMP room without modifying system services.
set -euo pipefail
cd -- "$(dirname -- "$0")"
case "$(uname -m)" in
    x86_64|amd64) exe=tabmp-relay-linux-amd64 ;;
    aarch64|arm64) exe=tabmp-relay-linux-arm64 ;;
    *) echo "只支持 Linux x86_64 或 ARM64。" >&2; exit 1 ;;
esac
if [[ ! -f "$exe" || ! -f SHA256SUMS ]]; then
    echo "请完整解压 TABMP-server.zip 或独立版 TABMP-relay.zip，并在解压目录运行 bash start-sync.sh。" >&2
    exit 1
fi
grep -F "  $exe" SHA256SUMS | sha256sum -c -
chmod u+x "$exe"

echo "请使用各台设备的 NetBird IPv4（例如 100.80.0.10）。不需要房间密码或公网 IP。"
detected=""
if command -v netbird >/dev/null; then
    detected="$(netbird status 2>/dev/null | awk '/^[[:space:]]*NetBird IP:/ {split($3,a,"/"); print a[1]; exit}' || true)"
fi
if [[ -n "$detected" ]]; then
    read -r -p "云服务器的 NetBird IP [回车使用 $detected] > " server
    if [[ -z "$server" ]]; then server="$detected"; fi
else
    read -r -p "云服务器的 NetBird IP > " server
fi
read -r -p "固定房主的 NetBird IP [回车允许名单内任一玩家开房] > " host
if [[ -z "$host" ]]; then
    host=players
    read -r -p "所有玩家的 NetBird IP（含可能开房的电脑，用英文逗号隔开）> " players
else
    read -r -p "其余队友的 NetBird IP（用英文逗号隔开）> " players
fi
if [[ -z "$server" || -z "$players" ]]; then
    echo "请填写云服务器地址和玩家名单，云服务器本身也需要加入 NetBird 网络。" >&2
    exit 1
fi
echo "房主在 Mod 启动器选“中心服务器同步”，填 $server，测试后开房。队友用邀请链接或 $server:27077 加入。"
echo "开局后查看 Frame sync active。请保留当前终端，结束游戏后按 Ctrl+C 关闭。"
exec "./$exe" server -sync -bind "$server" -host-ip "$host" -players "$players"
