# Builds TABMP (the mod and its launcher) on Windows.
#
#   .\build.ps1 -GameDir "C:\GOG Games\They Are Billions"
#   Add -WithCloudRoom to build both modes, or -CloudRoomZip <file> to use the server's matching room ZIP.
#
# Output: dist\TABMP-<version>\ (the files to play with) and dist\TABMP-<version>.zip (the release zip).
#
# Needs Go 1.21+ (for the bundled relay), the .NET SDK (any recent one; it builds .NET Framework 4.8) and your own copy of They Are Billions
# (GOG V1.1.4 or Steam). The mod is compiled against the game's engine with the mod's hooks woven in; that engine is
# the game's code, so it isn't in the repository: the first build makes it from your game with tools\MakeRefs and
# keeps it in refs\ (never committed). -RefreshEngine makes it again (e.g. after a game update).
param(
	[string]$GameDir = $env:TAB_GAME_DIR,
	[switch]$RefreshEngine,
	[switch]$WithCloudRoom,
	[ValidateNotNullOrEmpty()][string]$CloudRoomZip
)
# Native tools (dotnet, git, gh) are checked by their exit codes; cmdlets that matter stop on errors themselves.
$ErrorActionPreference = 'Continue'
if ($CloudRoomZip) { $CloudRoomZip = (Resolve-Path -LiteralPath $CloudRoomZip -ErrorAction Stop).Path }
Set-Location $PSScriptRoot

function Fail($msg) { Write-Host "BUILD FAILED: $msg" -ForegroundColor Red; exit 1 }

if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
	Fail "the .NET SDK isn't installed (https://dotnet.microsoft.com/download)"
}
if (-not (Get-Command go -ErrorAction SilentlyContinue)) {
	Fail "install Go 1.21+ to build the bundled relay (https://go.dev/dl/)"
}
$info = Get-Content 'mod\TABMP.LS2\TABMP\ModInfo.cs' -Raw
$ver = [regex]::Match($info, 'Version = "([^"]+)"').Groups[1].Value
if (-not $ver) { Fail "couldn't read the version from ModInfo.cs" }
$edition = [regex]::Match($info, 'Edition = "((?:stability|catchup)\.\d+)"').Groups[1].Value
if (-not $edition) { Fail "couldn't read the development build number" }
$ver = "$ver-$edition"
if ($WithCloudRoom -or $CloudRoomZip) {
	$ver = "$ver-cloud"
	if (Get-Command py -ErrorAction SilentlyContinue) { $python = 'py' }
	elseif (Get-Command python -ErrorAction SilentlyContinue) { $python = 'python' }
	else { Fail "install Python 3.9+ to package CloudRoom" }
}
Write-Host "TABMP $ver"

# 1. The engine to compile against (refs\DXVision.woven.dll), made from your own game.
$engine = 'refs\DXVision.woven.dll'
if ($RefreshEngine -or -not (Test-Path $engine)) {
	if (-not $GameDir) {
		# The usual install folders, if no folder was given.
		$GameDir = @(
			'C:\GOG Games\They Are Billions',
			'C:\Program Files (x86)\GOG Galaxy\Games\They Are Billions',
			'C:\Program Files (x86)\Steam\steamapps\common\They Are Billions'
		) | Where-Object { Test-Path (Join-Path $_ 'TheyAreBillions.exe') } | Select-Object -First 1
	}
	if (-not $GameDir -or -not (Test-Path (Join-Path $GameDir 'TheyAreBillions.exe'))) {
		Fail "the first build needs your They Are Billions folder: .\build.ps1 -GameDir `"<folder with TheyAreBillions.exe>`""
	}
	Write-Host "Making the engine to compile against from $GameDir ..."
	dotnet build -c Release tools\MakeRefs\MakeRefs.csproj -v q -nologo
	if ($LASTEXITCODE -ne 0) { Fail "building tools\MakeRefs" }
	& 'tools\MakeRefs\bin\Release\net48\MakeRefs.exe' --game-dir $GameDir --shim 'mod\TABMP.LS2\TABMP.SimShim.dll' --out $engine
	if ($LASTEXITCODE -ne 0) { Fail "making $engine" }
}

# 2. The mod and the launcher (Harmony and Mono.Cecil come from NuGet).
Write-Host "Building the mod and the launcher ..."
dotnet build -c Release 'mod\TABMP.LS2.Launcher\TABMP.LS2.Launcher.csproj' -v q -nologo
if ($LASTEXITCODE -ne 0) { Fail "building the mod" }

# 3. dist\TABMP-<version>\ and the zip.
$bin = 'mod\TABMP.LS2.Launcher\bin\Release\net48'
$out = "dist\TABMP-$ver"
$zip = "dist\TABMP-$ver.zip"
if (Test-Path $out) { Remove-Item $out -Recurse -Force -ErrorAction Stop }
if (Test-Path $zip) { Remove-Item $zip -Force -ErrorAction Stop }
New-Item -ItemType Directory $out -ErrorAction Stop | Out-Null
foreach ($f in 'They Are Billions Unofficial Multiplayer Mod.exe', 'TABMP.Multiplayer.dll', '0Harmony.dll', 'Mono.Cecil.dll') {
	Copy-Item (Join-Path $bin $f) $out -ErrorAction Stop
}
Copy-Item 'mod\dist-files\*' $out -ErrorAction Stop
Write-Host "Building the Windows host helper and Linux server package ..."
$target = (Resolve-Path $out -ErrorAction Stop).Path
Push-Location 'relay' -ErrorAction Stop
try {
	go run ./cmd/bundle $target
	if ($LASTEXITCODE -ne 0) { Fail "building relay components" }
} finally {
	Pop-Location
}
foreach ($file in 'relay\tabmp-relay.exe', 'server\TABMP-server.zip') {
	if (-not (Test-Path (Join-Path $target $file) -PathType Leaf)) { Fail "missing $file" }
}
if ($WithCloudRoom -or $CloudRoomZip) {
	$cloudArgs = @('-B', 'tools\EngineProbe\package_cloud.py', $target)
	if ($python -eq 'py') { $cloudArgs = @('-3') + $cloudArgs }
	if ($CloudRoomZip) { $cloudArgs += @('--room-zip', $CloudRoomZip) }
	& $python @cloudArgs
	if ($LASTEXITCODE -ne 0 -or -not (Test-Path "$target\CloudRoom\JoinRoom.exe" -PathType Leaf)) {
		Fail "packaging CloudRoom"
	}
}
Add-Type -AssemblyName System.IO.Compression.FileSystem -ErrorAction Stop
try { [System.IO.Compression.ZipFile]::CreateFromDirectory((Resolve-Path $out), (Join-Path (Resolve-Path 'dist') "TABMP-$ver.zip")) } catch { Fail $_ }

$sha = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLower()
Write-Host ""
Write-Host "Built $out" -ForegroundColor Green
Write-Host "      $zip  (sha256 $sha)"
