#!/usr/bin/env bash
# Run once on each node as the account that will read its identity. Use
# matching addresses and ports. Exchange only cert.pem via verified SSH,
# installing the other node's certificate as peer.pem (owner only).
set -euo pipefail
umask 077
if (( $# < 5 || $# > 7 )); then
    echo 'Usage: init-edge.sh gateway|engine DIRECTORY PUBLIC_IPV4 GATEWAY_NETBIRD_IPV4 ENGINE_NETBIRD_IPV4 [GAME_PORT [LINK_PORT]]' >&2
    exit 2
fi

exec python3 -IB - "$1" "$2" "$3" "$4" "$5" "${6-25565}" "${7-25566}" <<'PY'
from ipaddress import IPv4Address, IPv4Network
import os
from pathlib import Path
import re
import subprocess
import sys


def address(text):
    try:
        ip = IPv4Address(text)
    except ValueError:
        raise SystemExit('Invalid IPv4 address') from None
    if str(ip) != text:
        raise SystemExit('Use canonical dotted IPv4 addresses')
    return ip


role, directory, public, gateway, engine, game, link = sys.argv[1:]
if role not in ('gateway', 'engine'):
    raise SystemExit('Expected gateway or engine')
ip = address(public)
if (not ip.is_global or ip.is_multicast or ip.is_reserved
        or public.startswith(('192.0.0.', '192.88.99.'))):
    raise SystemExit('Expected a public unicast IPv4 address')
netbird = IPv4Network('100.64.0.0/10')
if gateway == engine or any(address(node) not in netbird for node in (gateway, engine)):
    raise SystemExit('Expected two distinct NetBird addresses in 100.64.0.0/10')
if game == link or any(not re.fullmatch('[1-9][0-9]{0,4}', p) or int(p) > 65535 for p in (game, link)):
    raise SystemExit('Expected distinct game and link ports in 1..65535')
profile = '\n'.join(('TABMP-EDGE-1', public, gateway, engine, game, link, '')).encode('ascii')

if role == 'gateway':
    name, usage = 'tabmp-room', 'serverAuth'
    names = 'DNS:tabmp-room,IP:' + public
else:
    name, usage = 'tabmp-engine', 'clientAuth'
    names = 'DNS:tabmp-engine'

# Reserve the directory before generating anything. This also refuses
# dangling symlinks and concurrent attempts at the same path.
target = Path(directory)
try:
    target.mkdir(mode=0o700)
except FileExistsError:
    raise SystemExit('Identity path already exists. Existing files left untouched.') from None
try:
    target.chmod(0o700)
    subprocess.run([
        'openssl', 'req', '-newkey', 'rsa:2048', '-sha256', '-x509', '-nodes', '-days', '825',
        '-config', os.devnull, '-subj', '/CN=' + name,
        '-addext', 'basicConstraints=critical,CA:FALSE',
        '-addext', 'keyUsage=critical,digitalSignature,keyEncipherment',
        '-addext', 'extendedKeyUsage=' + usage,
        '-addext', 'subjectAltName=' + names,
        '-keyout', 'key.pem', '-out', 'cert.pem',
    ], cwd=target, stdin=subprocess.DEVNULL, capture_output=True, check=True, timeout=30)
    with (target / 'profile.txt').open('xb') as f:
        f.write(profile)
    for name in ('cert.pem', 'key.pem', 'profile.txt'):
        (target / name).chmod(0o600)
except BaseException as error:
    for name in ('cert.pem', 'key.pem', 'profile.txt'):
        (target / name).unlink(missing_ok=True)
    target.rmdir()
    if isinstance(error, (OSError, subprocess.SubprocessError)):
        raise SystemExit('Identity creation failed. Check OpenSSL and directory permissions.') from None
    raise
print('Created', role, 'identity. Use verified SSH to install the remote cert.pem as peer.pem.')
PY
