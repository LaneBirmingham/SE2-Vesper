# Starts Space Engineers 2 (retail, Steam) with the Vesper plugin sitting next to this script. Vesper herself runs
# inside the plugin. The first time (no settings of hers yet) it waits for her settings page and opens it in the
# browser, so you can pick how she talks.
#   launch.ps1            check the game version, start the game, open her settings page the first time
#   launch.ps1 -NoPage    never open her settings page
# A plugin needs the game build it was made for or newer - an older game refuses it. built-for.txt records that
# build; if Steam's install is older, update the game in Steam.
param([switch]$NoPage)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$plugin = Join-Path $root "SE2Vesper.Loader.dll"
if (-not (Test-Path $plugin)) { throw "SE2Vesper.Loader.dll not found next to this script." }

$minVersion = [version]"0.0"
$builtFor = Join-Path $root "built-for.txt"
if (Test-Path $builtFor) { [void][version]::TryParse((Get-Content $builtFor -Raw).Trim(), [ref]$minVersion) }

# Judge by output, not $LASTEXITCODE: a script that succeeds without calling exit leaves it unset.
$line = & (Join-Path $root "find-game.ps1") | Select-Object -First 1
if ($line -notmatch '^Steam\|') { throw "$line" }
$p = $line -split '\|'
$gameDir = $p[1]
$version = $null
[void][version]::TryParse($p[2], [ref]$version)
if ($version -and $version -lt $minVersion) {
    throw "Vesper needs Space Engineers 2 $minVersion or newer; Steam has $version installed. Update the game in Steam and run again."
}

# An older Vesper (0.2) unzipped into this folder left its separate companion app here: nothing uses it any more.
if ((Test-Path (Join-Path $root "companion")) -or (Test-Path (Join-Path $root "setup.ps1"))) {
    Write-Warning "This folder still holds the 0.2 companion (companion\, .runtime\, setup.ps1, vesper.cmd): Vesper runs inside the game now, so you can delete them."
}

# Her data folder (settings, conversation, jobs): SE2_VESPER_HOME or %USERPROFILE%\.se2-vesper. No settings yet means
# she has never run here: her settings page opens once she is up.
$home_ = if ($env:SE2_VESPER_HOME) { $env:SE2_VESPER_HOME } else { Join-Path $env:USERPROFILE ".se2-vesper" }
$firstRun = -not (Test-Path (Join-Path $home_ "companion.json"))

# Her settings page while she runs: settings_page.json in her data folder (written by the game's process when she
# starts, removed when she stops). Only a page on this PC, from a process that is alive, written after $since.
function Get-PageUrl([datetime]$since) {
    $file = Join-Path $home_ "settings_page.json"
    try {
        $info = Get-Item $file -ErrorAction Stop
        if ($info.LastWriteTime -lt $since) { return $null }
        $page = Get-Content $file -Raw | ConvertFrom-Json
        if ("$($page.url)" -notlike "http://127.0.0.1:*") { return $null }
        if (-not (Get-Process -Id ([int]$page.pid) -ErrorAction SilentlyContinue)) { return $null }
        return "$($page.url)"
    } catch {
        return $null
    }
}

if (Get-Process SpaceEngineers2 -ErrorAction SilentlyContinue) {
    $url = Get-PageUrl ([datetime]::MinValue)
    if ($url -and -not $NoPage) {
        Write-Host "Space Engineers 2 is already running with Vesper: opening her settings page."
        Start-Process $url
    } else {
        Write-Warning "Space Engineers 2 is already running. If it was not started with Vesper, close it and run launch.cmd again."
    }
    exit 0
}

$gameExe = Join-Path $gameDir "SpaceEngineers2.exe"
Write-Host "Game:    $gameExe ($version)"
Write-Host "Plugin:  $plugin"
Write-Host "Logs:    $env:APPDATA\SpaceEngineers2\Vesper\"
$started = Get-Date
# Launching the exe directly is fine: the game asks Steam to relaunch it and -plugins: survives.
Start-Process $gameExe -WorkingDirectory $gameDir -ArgumentList "`"-plugins:$plugin`""

if (-not $firstRun -or $NoPage) { exit 0 }

# First run: wait for her settings page (she starts with the plugin, at the main menu) and open it.
Write-Host ""
Write-Host "First run: waiting for Vesper's settings page to pick how she talks (the game is starting)..." -ForegroundColor Cyan
$deadline = $started.AddMinutes(5)
$seenGame = $false
$gone = 0   # polls in a row without the game (Steam restarts it once right after the start)
while ((Get-Date) -lt $deadline) {
    Start-Sleep -Seconds 2
    $url = Get-PageUrl $started.AddSeconds(-5)
    if ($url) {
        Write-Host "Vesper: her settings page is $url"
        Start-Process $url
        exit 0
    }
    if (Get-Process SpaceEngineers2 -ErrorAction SilentlyContinue) { $seenGame = $true; $gone = 0 } else { $gone++ }
    if ($seenGame -and $gone -ge 5 -and ((Get-Date) - $started).TotalSeconds -gt 60) {
        Write-Warning "The game closed before Vesper came up. Its log: $env:APPDATA\SpaceEngineers2\Temp\Logs\ (search for `"Plugin NOT loaded`")"
        exit 0
    }
}
Write-Warning "Vesper's settings page did not come up yet. In game, type /settings on her chat line (ScrollLock), or open Vesper.url in $env:APPDATA\SpaceEngineers2\Vesper\ once she is up."
