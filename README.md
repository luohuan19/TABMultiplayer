# They Are Billions Unofficial Multiplayer Mod (TABMP)

**0.20.2-catchup.5** · [简体中文使用说明](mod/dist-files/README-zh-CN.txt) · [优先内存修复](docs/memory-repair.zh-CN.md) · [后台追帧](docs/background-catchup.zh-CN.md) · [常规多人修复](docs/party-repair.zh-CN.md) · [NetBird 云端帧同步](relay/README.md)

This experimental branch of [Tanaille/TABMultiplayer](https://github.com/Tanaille/TABMultiplayer)
offers a choice between a short synchronized repair and single-client background replay.
In memory mode the host sends unit corrections to affected clients, with one snapshot retry before a full resync.
The prototype has passed simulations and still needs testing in the game. Use a copy of your save.
Build it once on Windows and share the same zip with the group.
The optional relay builds separately on Linux.

A fan-made co-op multiplayer mod for **They Are Billions**: two or more players run the same colony together over
the internet or a LAN.

> **Unofficial.** This mod is not made, affiliated with or endorsed by Numantian Games. "They Are Billions" is a
> trademark of Numantian Games.
>
> **You need your own copy of the game.** Every player needs They Are Billions installed (GOG V1.1.4 or the Steam
> version). The mod contains none of the game's code or files. It works with the game installed on each player's
> PC.

## What it does

This mod adds co-op multiplayer functionality to They Are Billions.

- **Co-op for 2+ players.** Players can either control the same colony or have their own separate ones.
  3 to 8 players is an experimental mode.
- **Hosting and joining:** generate an invite link to share, auto UPnP port forwarding, a firewall check, and hosting or joining
  from the launcher or the game's own main menu.
- **Staying in sync.** The host attempts to repair a difference and can send its current save to everyone if recovery fails.
- **Seeing your partner:** their order markers, building placements ("ghosts") and map pings in their colour.
- **Larger maps:** up to twice the normal map's area, with options for how many zombies they get and of which
  types (see [docs/map-size-and-zombies.md](docs/map-size-and-zombies.md)).
- **The launcher:** it remembers your settings, keeps a list of the maps you've played and builds bug reports.
  Automatic updates are disabled for this experimental build.

## Installing and playing

中文版直接双击 `They Are Billions Unofficial Multiplayer Mod.exe`。5～6 人共享基地时，所有人可在左侧“失步处理”中选择“优先内存修复”。初次试用请用存档副本。

1. Follow [Building from source](#building-from-source) in this checkout. Give each player a copy of
   `dist\TABMP-0.20.2-catchup.5.zip` to extract into a fresh folder.
2. Open **They Are Billions Unofficial Multiplayer Mod.exe**. The launcher defaults to Simplified Chinese.
   Switch to English in **语言 / Language** on the left. Each PC remembers its language.
   Under **Desync recovery**, choose **Memory repair** on every PC to try a short synchronized hold for unit repairs.
   Choose **Background catch-up** or **Rolling checkpoints** for individual replays, or **Standard repair** for
   regular co-op. The launcher remembers manual choices. The optional Start-*.cmd shortcuts select a mode for one launch.
   If the launcher cannot find your game, select its install folder when prompted.
3. **Host:** pick Host, configure the map settings in **Game setup**, then copy the invite link and send it to the other player(s). Start a game.

   **Join:** pick Join and paste the invite link, or type the host's address, port and (optional) password manually.

Every player needs the same TABMP build. GOG and Steam players can play together. For NetBird,
use private addresses as described in the [relay guide](relay/README.md). For direct public hosting,
allow the launcher through the Windows firewall and open its router port. UPnP usually does this
automatically. If UPnP fails or the host uses a double-NATed network topology they will need to manually configure port
forwarding. Consult your router/firewall manual for help configuring port forwarding.

`README-TABMP.txt` in the release has the version history, and `COMMAND-LINE.txt` lists the command-line options.

### Memory repair

For 3–8 players on matching game builds sharing one colony, keep repair, per-tick checksums and automatic resync
enabled. A single numbers-only discrepancy can be corrected while others play. For unit drift the host stops
everyone at the same tick, checks compact unit summaries, sends targeted state and verifies every client.
The host budgets five seconds for this process, including a possible snapshot retry. A blocking engine call
or full resync can take longer. See the [Windows test and timing guide](docs/memory-repair.zh-CN.md).

### Background catch-up

Use a shared colony, 3–8 players, matching game builds, per-tick checksums, repair and automatic resync.
If exactly one client's checksum differs and quick repair fails, that client reloads its most recent confirmed checkpoint or
the shared start and replays buffered orders while the host and other clients keep playing. It must
replay faster than the live game and match eight consecutive host checksums near the current tick.
If recovery fails, the host automatically resyncs everyone from the current host save. A disconnected
client can rejoin through a resync when it reconnects. Ctrl+Shift+R requests a manual resync. See the
[test guide](docs/background-catchup.zh-CN.md) for time limits and logs.

### Default party repair

For 3–8 players, build this checkout and use it on every PC. With automatic resync and repair enabled,
the host holds everyone at one tick and sends corrections only to clients that still differ. For a shared
colony with matching entity rows and next ID, the host can try colony values alone first. A client
whose correction fails verification can request one in-memory snapshot of the existing entities.
The host waits for all clients to verify. Repeated corrections are limited per player.
The host falls back to a full save transfer on failure or if anyone runs the
original 0.20.2 build. This works both directly and through the optional relay.
The host records interruptions and recovery counts in `logs\<map_time>\host\TABMP.stability.txt`.
See the [setup and test guide in Chinese](docs/party-repair.zh-CN.md).

### Optional party relay for a private NetBird network

For a group of 3–8 players, the [standalone relay and host helper](relay/README.md) let a Linux VM distribute
copies of commands, checksums and saves over NetBird. The host runs a small Windows helper alongside TABMP.
Joiners use the VM's NetBird address in the existing launcher. Run `bash start-sync.sh` from the extracted zip
on the VM for optional frame coordination. When every player has submitted a tick, the VM can deliver verified
idle inputs early. Game orders and saves still come through the host. The relay can reduce upload traffic but
adds a network hop and cannot repair simulation
differences. Build the separate package with `./relay/build.sh` on Linux with Go 1.21+ and zip.

## How it works (briefly)

- On each player's PC, the mod takes the engine (`DXVision.dll`) out of that player's own `TheyAreBillions.exe` and
  adds the mod's hook calls to it with Mono.Cecil (the "woven" engine, cached in `engine\`). Nothing of the game is
  redistributed.
- The game's own code is patched at runtime with Harmony. The game is obfuscated, so the mod uses a name map per
  supported game build (`TABMP.namemap*.tsv`) to find the members it patches.
- The hooks make the simulation deterministic: seeded random numbers, simulation ids, path finding at fixed points in
  the tick, a physics world rebuilt in a fixed order, and a fixed update order. A multi-core option updates map tiles
  in parallel without changing the result.

The source is commented throughout. Good places to start are `TABMP.MP/Session.cs` (the multiplayer session),
`TABMP.Sim/Driver.cs` (the tick) and `TABMP.Sim/SimContext.cs`.

## Building from source

You need Windows, the [.NET SDK](https://dotnet.microsoft.com/download) (any recent version; it builds for .NET
Framework 4.8) and your own copy of They Are Billions (GOG V1.1.4 or Steam).

```
build.cmd -GameDir "C:\GOG Games\They Are Billions"
```

The result is `dist\TABMP-<version>\` (run the exe in it) and `dist\TABMP-<version>.zip`.

The mod is compiled against the game's engine with the mod's hooks woven in. That engine is the game's code, so
it isn't in this repository. On the first build, `tools/MakeRefs` makes it from your copy of the game, exactly
as the mod does at runtime, and keeps it in `refs/`, which is never committed. Run with `-RefreshEngine` after a
game update. Harmony and Mono.Cecil come from NuGet. On Linux, `build.sh` builds the same, but it needs a
`refs/DXVision.woven.dll` made on Windows.

With the .NET 8 SDK, run `dotnet run --project tools/LauncherTests` for language and recovery settings,
and `dotnet run --project tools/PartyRepairTests` for simulated multiplayer recovery. Both run without game files.
Check the actual Windows launcher separately, including language switching, the lobby, and in-game text.

### Layout

```
mod/TABMP.LS2/            the mod (TABMP.Multiplayer.dll)
  TABMP/                  start-up, configuration, game patches, overlay, logs
  TABMP.Game/             access to the game's obfuscated code
  TABMP.Net/              connections, handshake, messages, UPnP, status server
  TABMP.Sim/              the deterministic simulation: tick driver, checksums, state capture, tracing
  TABMP.MP/               the multiplayer session, lockstep, repair, in-game menu and co-op features
  TABMP.Weaving/          weaving the hooks into the player's engine
mod/TABMP.LS2.Launcher/   the launcher (the exe)
mod/dist-files/           files shipped with the release
tools/MakeRefs/           build tool: makes the engine to compile against from your game
tools/LauncherTests/      bilingual text, settings and recovery selection
tools/PartyRepairTests/   simulated multiplayer recovery
tools/multi-test.ps1      multi-player stability test: a host and several joining games played by the test bot
tools/zombie-test.ps1     zombie population test: the same map with every combination of the larger-map options
relay/                    optional private party relay, Windows host helper and TCP integration tests
docs/                     player-facing write-ups (larger maps and zombie scaling)
```

## Bug reports

Include the stability build number and the actions just before the problem. The launcher's **Diagnostics >
Create bug report** makes a zip on your desktop with logs and optional recordings. Review it for personal
information before sharing. Please keep issues specific to this fork separate from upstream reports.

The project and the support link below are from the original TABMP author.

[![ko-fi](https://ko-fi.com/img/githubbutton_sm.svg)](https://ko-fi.com/H8C52BME31)
