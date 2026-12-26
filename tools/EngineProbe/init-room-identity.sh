#!/usr/bin/env bash
# One invitation endpoint per installation. Only RoomServer.txt goes to players.
set -euo pipefail
umask 077
cd "$HOME/tabmp-check/tools"
[[ $# == 2 && $2 =~ ^[1-9][0-9]{0,4}$ ]] && (( $2 <= 65535 )) ||
    { echo 'Usage: bash init-room-identity.sh PUBLIC_IPV4 PORT' >&2; exit 2; }
python3 - "$1" <<'PY'
from ipaddress import IPv4Address
import sys
ip = IPv4Address(sys.argv[1])
if (str(ip) != sys.argv[1] or not ip.is_global or ip.is_multicast or ip.is_reserved
        or str(ip).startswith(('192.0.0.', '192.88.99.'))):
    raise SystemExit('A public IPv4 address is required')
PY
target=room-identity-v39
if [[ -e $target || -L $target ]]; then
    echo 'Existing room identity left untouched. Reuse its RoomServer.txt.' >&2
    exit 1
fi
tmp=$(mktemp -d .room-identity-XXXXXXXX)
trap 'rm -f -- "$tmp"/{key.pem,cert.pem,RoomServer.txt}; rmdir "$tmp"' EXIT
openssl req -x509 -newkey rsa:2048 -sha256 -nodes -days 825 -subj /CN=tabmp-room \
    -addext "subjectAltName=DNS:tabmp-room,IP:$1" -keyout "$tmp/key.pem" -out "$tmp/cert.pem" </dev/null
chmod 600 "$tmp/key.pem" "$tmp/cert.pem"
pin=$(openssl x509 -in "$tmp/cert.pem" -outform DER | sha256sum | cut -d ' ' -f1 | tr a-f A-F)
printf 'TABMP-SERVER-1\n%s\n%s\n%s\n' "$1" "$2" "$pin" >"$tmp/RoomServer.txt"
mv -nT "$tmp" "$target"
[[ ! -d $tmp ]]
trap - EXIT
echo 'Created room-identity-v39. Distribute only RoomServer.txt.'
