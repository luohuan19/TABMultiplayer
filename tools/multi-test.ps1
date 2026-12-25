# Multi-player stability test: starts one host and several joining games on this PC, all played by the test bot
# (--bot), lets them run for a few minutes, then collects a summary from their logs.
#
#   .\multi-test.ps1 [-Clients 4] [-Minutes 5] [-ModDir "<TABMP folder>"] [-GameDir "<game folder>"]
#                    [-Interval 3] [-Map 1] [-Days 100] [-Infected 2] [-Seed 0] [-Port 27077]
#                    [-Window 640x360] [-NoQuickStart] [-MapScale 1] [-Extra "--some-switch ..."] [-TestMemoryRepair | -TestMemorySnapshot | -TestPartyRepair | -TestColonyRepair | -TestQuickRepair | -TestBackgroundCatchUp | -TestRollingCheckpoint]
# At tick 300, force one mismatch on C1 only. -TestPartyRepair moves one zombie.
# -TestMemoryRepair moves a zombie and requires the compact unit patch, then 120 stable ticks.
# -TestMemorySnapshot asks C1 to skip the first patch and request the full in-memory snapshot.
# -TestColonyRepair changes wood and expects a correction without an entity dump.
# -TestQuickRepair requires one in-memory correction, continued host ticks and zero reloads.
# -TestBackgroundCatchUp expects C1 alone to reload, replay and rejoin while others keep playing.
# -TestRollingCheckpoint also requires C1 to save during a 7 s bot pause and use that checkpoint.
#
# -ModDir is the TABMP folder (the one with the launcher exe); default: the current folder. -GameDir picks the game
# for every instance (default: the mod folder's own TABMP_gamedir.txt). Each instance gets its own log
# (logs\TABMP_host_woven_H.log, logs\TABMP_join_woven_C1.log, ...). The summary is printed and written to
# logs\multi-test-<time>.txt. Every game closes itself after -Minutes (the host 15 s after the others); the script
# waits up to 5 minutes more, then closes any that are left.
#
# Several copies of the game on one PC are heavy: 1 host + 4 joining games need a fast CPU and about 8 GB of free
# memory. Fewer clients, a smaller -Window or a longer -Interval make it lighter.

param(
    [int]$Clients = 4,
    [double]$Minutes = 5,
    [string]$ModDir = (Get-Location).Path,
    [string]$GameDir = "",
    [double]$Interval = 3,
    [int]$Map = 1,
    [int]$Days = 100,
    [int]$Infected = 2,
    [long]$Seed = 0,
    [int]$Port = 27077,
    [string]$Window = "640x360",
    [switch]$NoQuickStart,
    [double]$MapScale = 1,
    [string]$Extra = "",
    [switch]$TestMemoryRepair,
    [switch]$TestMemorySnapshot,
    [switch]$TestPartyRepair,
    [switch]$TestColonyRepair,
    [switch]$TestQuickRepair,
    [switch]$TestBackgroundCatchUp,
    [switch]$TestRollingCheckpoint
)

$ErrorActionPreference = "Stop"
$exe = Join-Path $ModDir "They Are Billions Unofficial Multiplayer Mod.exe"
if (-not (Test-Path $exe)) { throw "The launcher isn't in $ModDir (use -ModDir)." }
if ($Clients -lt 1 -or $Clients -gt 7) { throw "-Clients must be 1 to 7 (8 players at most)." }
$tests = @($TestMemoryRepair, $TestMemorySnapshot, $TestQuickRepair, $TestBackgroundCatchUp, $TestRollingCheckpoint, $TestPartyRepair, $TestColonyRepair)
if (@($tests | Where-Object { [bool]$_ }).Count -gt 1) { throw "Choose one recovery test per run." }
$testMemory = $TestMemoryRepair -or $TestMemorySnapshot
if ($TestRollingCheckpoint -or $TestQuickRepair) { $TestBackgroundCatchUp = $true }
$testRepair = $TestPartyRepair -or $TestColonyRepair
$testRecovery = $testRepair -or $TestBackgroundCatchUp -or $testMemory
if ($testRecovery -and ($Clients -lt 2 -or $Extra -match "--memory-repair|--test-memory-retry|--no-quick-repair|--background-catchup|--rolling-checkpoints|--test-(checkpoint|desync|wood)|--no-repair(\s|$)|--no-auto-resync|--colonies")) {
    throw "Use at least two clients, one shared colony, automatic repair and no other forced mismatch."
}
$players = $Clients + 1
$logs = Join-Path $ModDir "logs"
$started = Get-Date

# Windows in a grid, left to right, top to bottom.
$w, $h = $Window.Split("x") | ForEach-Object { [int]$_ }
Add-Type -AssemblyName System.Windows.Forms
$area = [System.Windows.Forms.Screen]::PrimaryScreen.WorkingArea
$cols = [Math]::Max(1, [Math]::Floor($area.Width / ($w + 8)))
function Pos([int]$i) {
    $x = $area.X + ($i % $cols) * ($w + 8)
    $y = $area.Y + [Math]::Floor($i / $cols) * ($h + 32)
    return "$x,$y"
}

function Start-Instance([string]$name, [string[]]$roleArgs, [int]$index) {
    $a = @($roleArgs) + @("--bot", "--bot-minutes", "$Minutes", "--bot-interval", "$Interval",
        "--window", $Window, "--window-pos", (Pos $index), "--instance", $name, "--auto")
    if ($testRecovery) { $a += @("--colonies", "1") }
    if ($testMemory) { $a += "--memory-repair" }
    if ($TestMemorySnapshot -and $index -eq 1) { $a += "--test-memory-retry" }
    if ($TestBackgroundCatchUp) { $a += "--background-catchup" }
    if ($TestBackgroundCatchUp -and !$TestQuickRepair) { $a += "--no-quick-repair" }
    if ($TestRollingCheckpoint -and $index -le 1) { $a += "--test-checkpoint" }
    if ($TestRollingCheckpoint -and $index -eq 1) { $a += "--rolling-checkpoints" }
    if (($TestColonyRepair -or $TestBackgroundCatchUp) -and $index -eq 1) { $a += @("--test-wood", "300") }
    if (($TestPartyRepair -or $testMemory) -and $index -eq 1) { $a += @("--test-desync", "300") }
    if ($GameDir -ne "") { $a += @("--game-dir", "`"$GameDir`"") }
    if ($Extra -ne "") { $a += $Extra.Split(" ", [StringSplitOptions]::RemoveEmptyEntries) }
    Write-Host "Starting $name : $($a -join ' ')"
    return Start-Process -FilePath $exe -ArgumentList $a -WorkingDirectory $ModDir -PassThru
}

$hostArgs = @("--host", "$Port", "--players", "$players", "--new-game", "--map", "$Map", "--days", "$Days", "--infected", "$Infected")
if ($Seed -ne 0) { $hostArgs += @("--seed", "$Seed") }
if ($MapScale -ne 1) { $hostArgs += @("--map-scale", ([string]$MapScale).Replace(",", ".")) }
if (-not $NoQuickStart) { $hostArgs += "--quick-start" }

$procs = @()
$procs += Start-Instance "H" $hostArgs 0
Start-Sleep -Seconds 8
for ($i = 1; $i -le $Clients; $i++) {
    $procs += Start-Instance "C$i" @("--join", "localhost:$Port") $i
    Start-Sleep -Seconds 3
}

# The games close themselves after -Minutes once the game has begun; loading takes a while, so wait generously.
$limit = $started.AddMinutes($Minutes + 10)
Write-Host "Waiting for the games to finish (at most until $($limit.ToString('HH:mm:ss')))..."
while ((Get-Date) -lt $limit -and ($procs | Where-Object { -not $_.HasExited }).Count -gt 0) {
    Start-Sleep -Seconds 5
}
$left = $procs | Where-Object { -not $_.HasExited }
foreach ($p in $left) { Write-Host "Closing PID $($p.Id) (still running)"; Stop-Process -Id $p.Id -Force -ErrorAction SilentlyContinue }

# Summary from each instance's log.
$lines = @("TABMP multi-player test, $($started.ToString('yyyy-MM-dd HH:mm:ss')): 1 host + $Clients joining, $Minutes min, bot every ~$Interval s, map x$MapScale")
$problems = 0
$names = @("H") + (1..$Clients | ForEach-Object { "C$_" })
foreach ($n in $names) {
    $role = if ($n -eq "H") { "host" } else { "join" }
    $log = Get-ChildItem $logs -Filter "TABMP_${role}_*_$n.log" -ErrorAction SilentlyContinue | Sort-Object LastWriteTime -Descending | Select-Object -First 1
    if ($null -eq $log -or $log.LastWriteTime -lt $started) { $lines += "  ${n}: NO LOG"; $problems++; continue }
    $t = Get-Content $log.FullName
    $desync = ($t | Select-String "\[WRN\].*DESYNC").Count
    $resync = ($t | Select-String "RESYNC #").Count
    $repair = ($t | Select-String "Co-op: REPAIR:").Count
    $errors = ($t | Select-String "\[ERR\]").Count
    $lost = ($t | Select-String "connection .* lost|disconnected").Count
    $bot = ($t | Select-String "Bot: done").Line
    $ends = $t | Select-String "session ended" | ForEach-Object { $_.Line }
    $matched = ($ends | Where-Object { $_ -match "ALL MATCHED" }).Count
    $lines += ("  {0}: sessions {1} (all matched {2}), desyncs {3}, repairs {4}, resyncs {5}, errors {6}, connection drops {7}" -f $n, $ends.Count, $matched, $desync, $repair, $resync, $errors, $lost)
    if ($bot) { $lines += "      " + ($bot -replace "^.*Bot: ", "bot: ") } else { $lines += "      bot: didn't finish (closed by the script, or never began)"; $problems++ }
    foreach ($e in ($t | Select-String "\[ERR\]" | Select-Object -First 3)) { $lines += "      " + $e.Line }
    if ($testMemory) {
        $expectedClient = [int]($n -eq "C1")
        $expectedHost = [int]($n -eq "H")
        $armed = @($t | Select-String "Memory repair armed:").Count
        $injected = @($t | Select-String "Test desync: moved zombie .* after tick 300 ").Count
        $patches = @($t | Select-String "Memory repair patch applied:").Count
        $full = @($t | Select-String "Memory repair snapshot applied:").Count
        $requested = @($t | Select-String "Memory repair test requested snapshot").Count
        $numFull = [int]$TestMemorySnapshot.IsPresent
        $verified = @($t | Select-String "Memory repair verified at \d+: 1 corrected, $numFull snapshots, \d+ ms").Count
        $stable = @($t | Select-String "Memory repair stable for 120 ticks").Count
        $failed = @($t | Select-String "Party repair failed|Unit sample unavailable|Background catch-up (loading|detached)|LockstepN: player \d+ input gap").Count
        $lines += "      armed: $armed, moved: $injected, patches: $patches, snapshots: $full, verified: $verified, stable: $stable"
        foreach ($record in ($t | Select-String "Memory repair verified at ")) { $lines += "      " + $record.Line }
        if ($armed -ne 1 -or $repair -ne 1 -or $injected -ne $expectedClient -or $failed -ne 0 -or
            $verified -ne $expectedHost -or $stable -ne $expectedHost -or $errors -ne 0 -or $resync -ne 0 -or
            $patches -ne ($expectedClient * (1 - $numFull)) -or $full -ne ($expectedClient * $numFull) -or $requested -ne $full) {
            $lines += "      Expected one verified in-memory repair, no detachment, no loading."
            $problems++
        }
    } elseif ($TestBackgroundCatchUp) {
        $expectedClient = [int]($n -eq "C1")
        $expectedHost = [int]($n -eq "H")
        $injected = @($t | Select-String "Test key: \+10 wood after tick 300 ").Count
        $loading = @($t | Select-String "Background catch-up loading (cached start|rolling checkpoint)").Count
        $expectedLoads = $expectedClient
        if ($TestQuickRepair) {
            $expectedLoads = 0
            $quick = @($t | Select-String "Quick repair boundary verified at \d+, corrected [1-9]\d* fields").Count
            $enabled = @($t | Select-String "Quick repair live without loading, orders enabled after ").Count
            $quickReturn = @($t | Select-String "Quick repair returned slot ").Count
            $skipped = @($t | Select-String "Quick repair (skipped|fallback|unavailable)").Count
            $lines += "      verified: $quick, enabled: $enabled, quick return: $quickReturn, skipped: $skipped"
            if ($quick -ne $expectedClient -or $enabled -ne $expectedClient -or
                $quickReturn -ne $expectedHost -or $skipped -ne 0) {
                $lines += "      Expected C1 to correct wood without any load or party hold."
                $problems++
            }
        }
        if ($TestRollingCheckpoint) {
            $testPause = @($t | Select-String "Rolling checkpoint test pause").Count
            $captured = @($t | Select-String "Rolling checkpoint captured at ").Count
            $confirmed = @($t | Select-String "Rolling checkpoint confirmed at ").Count
            $restored = @($t | Select-String "Rolling checkpoint restored at ").Count
            $replayed = @($t | Select-String "Rolling checkpoint replay verified through ").Count
            $lines += "      pauses: $testPause, captured: $captured, confirmed: $confirmed, restored: $restored, verified: $replayed"
            if ($testPause -ne $expectedHost -or $captured -ne $expectedClient -or $confirmed -ne $expectedClient -or
                $restored -ne $expectedClient -or $replayed -ne $expectedClient) {
                $lines += "      Expected only C1 to save, reload and verify the rolling checkpoint."
                $problems++
            }
        }
        $live = @($t | Select-String "Background catch-up live at ").Count
        $returned = @($t | Select-String "Background catch-up returned slot \d+ at \d+, host advanced [1-9]\d* ticks").Count
        $continued = @($t | Select-String "Background catch-up stable after 120 ticks").Count
        $failed = @($t | Select-String "Background catch-up (failed|stopped)|LockstepN: player \d+ input gap").Count
        $lines += "      forced: $injected, local loads: $loading, live: $live, rejoined: $returned, stable: $continued"
        if ($injected -ne $expectedClient -or $loading -ne $expectedLoads -or $live -ne $expectedClient -or
            $returned -ne $expectedHost -or $continued -ne $expectedHost -or $failed -ne 0 -or
            $repair -ne 0 -or $resync -ne 0 -or $errors -ne 0) {
            $lines += "      Expected C1 alone to catch up, continuing host ticks and no full resync."
            $problems++
        }
    } elseif ($testRepair) {
        $desync = @($t | Select-String "\[WRN\].*Co-op: DESYNC:").Count
        $verified = @($t | Select-String "REPAIRED - 1 of $Clients clients corrected").Count
        $expectedPatch = [int]($n -eq "C1")
        $entities = @($t | Select-String "Party repair applied:").Count
        $levels = @($t | Select-String "Party repair colony verified:").Count
        $snapshots = @($t | Select-String "Party repair snapshot applied:").Count
        $patched = $entities + $levels
        $injection = if ($TestColonyRepair) { "Test key: \+10 wood after tick 300 " } else { "Test desync: moved zombie .* after tick 300 " }
        $nudged = @($t | Select-String $injection).Count
        $expectedLevel = [int]$TestColonyRepair.IsPresent
        $hostSummary = @($t | Select-String "Party repair verified at tick \d+: corrected=1 level=$expectedLevel snapshots=0").Count
        $expectedDesync = [int]($n -eq "H" -or $n -eq "C1")
        $lines += "      forced: $nudged, entities: $entities, colony: $levels, snapshots: $snapshots, confirmed: $verified"
        if ($verified -ne 1 -or $resync -ne 0 -or $repair -ne 1 -or $desync -ne $expectedDesync -or
            $nudged -ne $expectedPatch -or $patched -ne $expectedPatch -or $snapshots -ne 0 -or
            $levels -ne ($expectedPatch * $expectedLevel) -or $hostSummary -ne [int]($n -eq "H")) {
            $lines += "      Expected one confirmed repair for C1 and no full resync."
            $problems++
        }
        $problems += $errors
    } else {
        $problems += $desync + $errors
    }
}
$lines += if ($problems -eq 0) { "RESULT: OK" } else { "RESULT: $problems problem(s) - see the logs above" }
$out = Join-Path $logs ("multi-test-" + $started.ToString("yyyyMMdd-HHmmss") + ".txt")
$lines | Set-Content -Path $out -Encoding UTF8
$lines | ForEach-Object { Write-Host $_ }
Write-Host "Summary written to $out"
if ($testRecovery -and $problems -ne 0) { exit 1 }
