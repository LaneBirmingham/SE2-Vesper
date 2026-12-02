# Builds everything and zips the release a player runs without building anything: the PrototypeEngineers package
# format (plugin DLL, 0Harmony.dll, launch.cmd, find-game.ps1, README.md, built-for.txt at the top) plus Vesper's
# companion app. Output: dist\SE2Vesper_v<version>.zip
#
#   SE2Vesper.Loader.dll   what the game loads (guards the game's start), SE2Vesper.dll the plugin, 0Harmony.dll
#   Vesper.Companion.dll   Vesper herself inside the plugin, with Vesper.Voice.dll, Vesper.Core.dll (blueprint, world
#                          and Python-behaviour helpers), NAudio and sherpa-onnx (+ natives)
#   VesperHolo\           the Vesper Holo Table block (a content project the plugin adds at startup)
#   launch.cmd/.ps1        double-click: sets the companion up the first time, starts her and the game
#   setup.ps1              the companion's setup (uv, Python, packages, how she talks, models), rerunnable
#   vesper.cmd             the vesper command line from this folder
#   find-game.ps1          finds the Steam install (the skill's own script)
#   companion\             her Python app: pyproject.toml, uv.lock, src\se2_vesper, and AGENTS.md + the se2-vesper
#                          skill for the coding agent her background jobs run
#   README.md, built-for.txt, LICENSE.txt (Vesper), 0Harmony-LICENSE.txt and SE2Core-LICENSE.txt (Keen's prototype core)
#
#   package.ps1 [-Version 0.2.0] [-Source <url or text for the README; default: pyproject's Homepage>] [-Test]
#   -Version defaults to pyproject.toml's (one version for plugin and companion). -Test runs the plugin's offline
#   tests and the Python tests first.
param([string]$Version, [string]$Source = "", [switch]$Test)
$ErrorActionPreference = "Stop"
$repo = $PSScriptRoot
$plugin = Join-Path $repo "SE2Vesper"
$package = Join-Path $repo "package"

if (-not $Version) {
    $m = [regex]::Match((Get-Content (Join-Path $repo "pyproject.toml") -Raw), '(?m)^version\s*=\s*"([^"]+)"')
    if (-not $m.Success) { throw "no version in pyproject.toml" }
    $Version = $m.Groups[1].Value
}
if (-not $Source) {
    $m = [regex]::Match((Get-Content (Join-Path $repo "pyproject.toml") -Raw), '(?m)^Homepage\s*=\s*"([^"]+)"')
    if ($m.Success) { $Source = "Source code: $($m.Groups[1].Value)" }
}

# The game the plugin builds against: this machine's Steam install (remembered by the plugin build).
$line = & (Join-Path $plugin "tools\find-game.ps1") | Select-Object -First 1
if ($line -notmatch '^Steam\|') { throw "$line" }
$game2 = ($line -split '\|')[1]
$gameVersion = ($line -split '\|')[2]

if ($Test) {
    dotnet test (Join-Path $plugin "tests\SE2Vesper.Tests") --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "plugin tests failed" }
    Push-Location $repo
    try { uv run pytest -q; if ($LASTEXITCODE -ne 0) { throw "Python tests failed" } } finally { Pop-Location }
}

foreach ($proj in "SE2Vesper.csproj", "Loader\SE2Vesper.Loader.csproj") {
    dotnet build (Join-Path $plugin $proj) -c Release "-p:Game2Dir=$game2" "-p:Version=$Version" --nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "Release build failed ($proj)" }
}

$dist = Join-Path $repo "dist"
$stage = Join-Path $dist "stage"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null

# ---- the plugin, as every prototype ships it
Copy-Item (Join-Path $plugin "bin\Release\SE2Vesper.dll") $stage
Copy-Item (Join-Path $plugin "bin\Release\0Harmony.dll") $stage
Copy-Item (Join-Path $plugin "Loader\bin\Release\SE2Vesper.Loader.dll") $stage
# Vesper herself runs inside the plugin: her assemblies, NAudio and sherpa-onnx (with its native libraries)
foreach ($f in "Vesper.Companion.dll", "Vesper.Voice.dll", "Vesper.Core.dll", "NAudio.Core.dll", "NAudio.Wasapi.dll",
               "System.Numerics.Tensors.dll", "sherpa-onnx.dll", "sherpa-onnx-c-api.dll", "onnxruntime.dll") {
    Copy-Item (Join-Path $plugin "bin\Release\$f") $stage
}
Copy-Item (Join-Path $plugin "content\VesperHolo") (Join-Path $stage "VesperHolo") -Recurse
# MIT licences travel with the code they cover: Vesper's own, Harmony's (0Harmony.dll) and Keen's prototype core
# (SE2Core, compiled into SE2Vesper.dll).
Copy-Item (Join-Path $repo "LICENSE") (Join-Path $stage "LICENSE.txt")
Copy-Item (Join-Path $plugin "tools\0Harmony-LICENSE.txt") $stage
Copy-Item (Join-Path $plugin "tools\SE2Core-LICENSE.txt") $stage
Copy-Item (Join-Path $plugin "tools\find-game.ps1") $stage
Set-Content (Join-Path $stage "built-for.txt") $gameVersion -Encoding ascii
foreach ($f in "launch.cmd", "launch.ps1", "setup.ps1", "vesper.cmd") { Copy-Item (Join-Path $package $f) $stage }
$readme = (Get-Content (Join-Path $package "README.md") -Raw).Replace("__GAMEVERSION__", $gameVersion).Replace("__VERSION__", $Version).Replace("__SOURCE__", $Source).TrimEnd() + "`n"
[IO.File]::WriteAllText((Join-Path $stage "README.md"), $readme, [Text.UTF8Encoding]::new($false))

# ---- the companion: the Python project as uv installs it, and what her background jobs' agent reads
$companion = Join-Path $stage "companion"
New-Item -ItemType Directory -Force $companion | Out-Null
foreach ($f in "pyproject.toml", "uv.lock", ".python-version", "LICENSE") { Copy-Item (Join-Path $repo $f) $companion }
Copy-Item (Join-Path $package "companion\*") $companion -Recurse
New-Item -ItemType Directory -Force (Join-Path $companion "src") | Out-Null
Copy-Item (Join-Path $repo "src\se2_vesper") (Join-Path $companion "src\se2_vesper") -Recurse
Get-ChildItem $companion -Recurse -Directory -Filter __pycache__ | Remove-Item -Recurse -Force
foreach ($skills in ".claude\skills", ".agents\skills") {
    New-Item -ItemType Directory -Force (Join-Path $companion $skills) | Out-Null
    Copy-Item (Join-Path $repo "$skills\se2-vesper") (Join-Path $companion "$skills\se2-vesper") -Recurse
}

$zip = Join-Path $dist "SE2Vesper_v$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
# Zip with forward-slash entry names: Compress-Archive in Windows PowerShell 5.1 writes backslashes, which non-Windows
# unzip tools treat as part of the file name.
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$stageFull = (Get-Item $stage).FullName
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($f in Get-ChildItem $stageFull -Recurse -File -Force) {
        $entry = $f.FullName.Substring($stageFull.Length + 1).Replace('\', '/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally { $archive.Dispose() }
Remove-Item $stage -Recurse -Force
$size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "Package created: $zip ($size MB, Vesper $Version, built for Space Engineers 2 $gameVersion)"
