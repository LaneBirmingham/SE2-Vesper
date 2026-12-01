# Starts Vesper: the companion (her voice, push-to-talk, the HUD's content) and Space Engineers 2 (retail, Steam)
# with the Vesper plugin sitting next to this script. The first run sets the companion up (setup.ps1).
#   launch.ps1               set up if needed, start the companion, start the game
#   launch.ps1 -NoCompanion  the game with the plugin only (holo tables, drone missions through `vesper.cmd`)
#   launch.ps1 -NoGame       the companion only (the game is already running with the plugin)
# A plugin needs the game build it was made for or newer - an older game refuses it. built-for.txt records that
# build; if Steam's install is older, update the game in Steam.
param([switch]$NoCompanion, [switch]$NoGame)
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

# ---------------------------------------------------------------- the companion
$vesper = Join-Path $root "companion\.venv\Scripts\vesper.exe"
if (-not $NoCompanion) {
    if (-not (Test-Path $vesper)) {
        Write-Host "First run: setting Vesper up (once)..." -ForegroundColor Cyan
        & (Join-Path $root "setup.ps1")
    }
    if (-not (Test-Path $vesper)) {
        Write-Warning "Vesper's companion is not set up (see above): starting the game with the plugin only. Run setup.ps1 to try again."
    } else {
        # Already running? (companion.pid in her data folder holds the live one.)
        $home_ = if ($env:SE2_VESPER_HOME) { $env:SE2_VESPER_HOME } else { Join-Path $env:USERPROFILE ".se2-vesper" }
        $running = $false
        try {
            $pidFile = Join-Path $home_ "companion.pid"
            if (Test-Path $pidFile) {
                $id = (Get-Content $pidFile -Raw | ConvertFrom-Json).pid
                $running = [bool](Get-Process -Id $id -ErrorAction SilentlyContinue)
            }
        } catch { $running = $false }
        if ($running) {
            Write-Host "Vesper:  already running"
        } else {
            # What her background jobs need: this folder's uv and Python on PATH for `uv run vesper`, frozen and
            # without dev tools. Child processes inherit it.
            $rt = Join-Path $root ".runtime"
            if (Test-Path (Join-Path $rt "uv\uv.exe")) { $env:PATH = (Join-Path $rt "uv") + ";" + $env:PATH }
            $env:UV_PYTHON_INSTALL_DIR = Join-Path $rt "python"
            $env:UV_FROZEN = "1"
            $env:UV_NO_DEV = "1"
            # Her own window (minimized): it shows what she hears and says, and takes typed lines.
            Start-Process $vesper -ArgumentList "companion", "run" -WorkingDirectory (Join-Path $root "companion") -WindowStyle Minimized
            Write-Host "Vesper:  started (minimized window 'vesper'; close it to stop her)"
        }
    }
}

# ---------------------------------------------------------------- the game
if ($NoGame) { exit 0 }
if (Get-Process SpaceEngineers2 -ErrorAction SilentlyContinue) {
    Write-Warning "Space Engineers 2 is already running. If it was not started with Vesper, close it and run launch.cmd again."
    exit 0
}
$gameExe = Join-Path $gameDir "SpaceEngineers2.exe"
Write-Host "Game:    $gameExe ($version)"
Write-Host "Plugin:  $plugin"
Write-Host "Logs:    $env:APPDATA\SpaceEngineers2\Vesper\"
# Launching the exe directly is fine: the game asks Steam to relaunch it and -plugins: survives.
Start-Process $gameExe -WorkingDirectory $gameDir -ArgumentList "`"-plugins:$plugin`""
