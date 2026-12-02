# Build -> copy to bin\Deploy -> launch Space Engineers 2 with the plugin (the PrototypeEngineers dev loop).
# The game locks the DLLs it loaded, so it always runs a deploy COPY and the build output stays writable.
#   run-game.ps1            build, deploy, launch
#   run-game.ps1 -NoLaunch  build + deploy only (then start the game yourself, e.g. from Steam)
#   run-game.ps1 -NoBuild   deploy + launch the last build
#   run-game.ps1 -Release   build Release (what package.ps1 ships)
# Game folder: the retail Steam install - this machine's Game2Dir.local.props, else found through
# Steam by tools\find-game.ps1 (then remembered in Game2Dir.local.props).
# Vesper herself (voice, HUD updates, keys) runs inside the plugin; `no-companion` in the runtime folder keeps her
# off (then `vesper.cmd companion run` from the repo root runs her outside the game).
param([switch]$NoBuild, [switch]$NoLaunch, [switch]$Release)
$ErrorActionPreference = "Stop"

$plugin = $PSScriptRoot
$config = if ($Release) { "Release" } else { "Debug" }
$deployDir = Join-Path $plugin "bin\Deploy"
$entry = Join-Path $deployDir "SE2Vesper.Loader.dll"
$localProps = Join-Path $plugin "Game2Dir.local.props"

function Resolve-GameDir {
    # 1. this machine's remembered path, 2. find it through Steam.
    if (Test-Path $localProps) {
        $m = [regex]::Match((Get-Content $localProps -Raw), '<Game2Dir>([^<]+)</Game2Dir>')
        if ($m.Success -and (Test-Path (Join-Path $m.Groups[1].Value "Game2.Simulation.dll"))) { return $m.Groups[1].Value }
    }
    $line = & (Join-Path $plugin "tools\find-game.ps1") | Select-Object -First 1
    if ($line -notmatch '^Steam\|') { throw "$line" }
    $dir = ($line -split '\|')[1]
    $xml = "<Project><PropertyGroup><Game2Dir>$dir</Game2Dir></PropertyGroup></Project>"
    [IO.File]::WriteAllText($localProps, $xml, [Text.UTF8Encoding]::new($false))
    Write-Host "Found Space Engineers 2 at $dir (saved to Game2Dir.local.props)"
    return $dir
}

$gameDir = Resolve-GameDir
$gameExe = Join-Path $gameDir "SpaceEngineers2.exe"

if (Get-Process SpaceEngineers2 -ErrorAction SilentlyContinue) {
    throw "Space Engineers 2 is running and has the deployed DLLs locked. Close the game first."
}

if (-not $NoBuild) {
    foreach ($proj in "SE2Vesper.csproj", "Loader\SE2Vesper.Loader.csproj") {
        dotnet build (Join-Path $plugin $proj) -c $config "-p:Game2Dir=$gameDir" --nologo -v q
        if ($LASTEXITCODE -ne 0) { throw "Build failed ($proj)." }
    }
}

$built = Join-Path $plugin "bin\$config"
if (-not (Test-Path (Join-Path $built "SE2Vesper.dll"))) { throw "No build output at $built" }
New-Item -ItemType Directory -Force $deployDir | Out-Null
Copy-Item (Join-Path $built "*.dll") $deployDir -Force   # SE2Vesper.dll, 0Harmony.dll and hers (companion, voice, NAudio, sherpa-onnx)
Copy-Item (Join-Path $plugin "Loader\bin\$config\SE2Vesper.Loader.dll") $deployDir -Force
Get-ChildItem $deployDir -Filter *.pdb | Remove-Item -Force
Copy-Item (Join-Path $built "*.pdb") $deployDir -Force -ErrorAction SilentlyContinue
# The Vesper Holo Table block: a content project the plugin adds to the game's projects at startup.
$holo = Join-Path $deployDir "VesperHolo"
if (Test-Path $holo) { Remove-Item $holo -Recurse -Force }
Copy-Item (Join-Path $plugin "content\VesperHolo") $holo -Recurse
Write-Host "Deployed: $entry"
Write-Host "Plugin log: $env:APPDATA\SpaceEngineers2\Vesper\"
Write-Host "Game log:   $env:APPDATA\SpaceEngineers2\Temp\Logs\"

if ($NoLaunch) {
    Write-Host "Not launching. Steam Launch Options alternative:  -plugins:`"$entry`""
    exit 0
}

Write-Host "Launching: $gameExe"
# Quote the argument: a path with spaces is otherwise split by the OS argument parser.
# Launching the exe directly is fine: the game asks Steam to relaunch it and -plugins: survives.
Start-Process $gameExe -WorkingDirectory $gameDir -ArgumentList "`"-plugins:$entry`""
