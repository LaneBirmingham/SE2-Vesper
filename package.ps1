# Builds everything and zips the release a player runs without building or installing anything: the PrototypeEngineers
# package format (plugin DLLs, 0Harmony.dll, launch.cmd, find-game.ps1, README.md, built-for.txt at the top) plus
# Vesper's own parts. Output: dist\SE2Vesper_v<version>.zip
#
#   SE2Vesper.Loader.dll   what the game loads (guards the game's start), SE2Vesper.dll the plugin, 0Harmony.dll
#   Vesper.Companion.dll   Vesper herself inside the plugin, with Vesper.Voice.dll, Vesper.Core.dll, NAudio,
#                          System.Numerics.Tensors and sherpa-onnx (+ sherpa-onnx-c-api.dll, onnxruntime.dll)
#   vesper.exe             the command line for her background jobs and coding agents (framework-dependent .NET 9:
#                          vesper.dll, .deps.json, .runtimeconfig.json), sharing the DLLs above
#   workspace\             where her background jobs run: AGENTS.md + CLAUDE.md and the se2-vesper skill
#                          (.claude\skills, .agents\skills)
#   VesperHolo\            the Vesper Holo Table block (a content project the plugin adds at startup)
#   launch.cmd/.ps1        double-click: checks the game version, starts the game with the plugin, opens her settings
#                          page the first time
#   find-game.ps1          finds the Steam install (the PrototypeEngineers skill's own script)
#   README.md, built-for.txt, LICENSE.txt, THIRD-PARTY-NOTICES.txt
#
#   package.ps1 [-Version 0.3.0] [-Source <url or text for the README>] [-Test]
#   -Version defaults to version.props (one version for everything). -Test runs the unit tests first, then unzips
#   the result into a temp folder and proves it there: the plugin loads offline, vesper.exe runs, her jobs find their
#   workspace and vesper.exe, no Python is left, and it prints the zip's files with their sizes.
param([string]$Version, [string]$Source = "", [switch]$Test)
$ErrorActionPreference = "Stop"
$repo = $PSScriptRoot
$plugin = Join-Path $repo "SE2Vesper"
$package = Join-Path $repo "package"
$Homepage = "https://github.com/LaneBirmingham/SE2-Vesper"

if (-not $Version) {
    $Version = ([xml](Get-Content (Join-Path $repo "version.props") -Raw)).Project.PropertyGroup.VesperVersion
    if (-not $Version) { throw "no VesperVersion in version.props" }
}
if (-not $Source) { $Source = "Source code: $Homepage" }

# Runs a native program; throws with its output when it fails. Windows PowerShell turns a program's stderr into error
# records, so judge by the exit code.
function Invoke-Checked([string]$what, [string]$exe, [string[]]$arguments) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { $out = & $exe @arguments 2>&1 | ForEach-Object { "$_" }; $code = $LASTEXITCODE }
    finally { $ErrorActionPreference = $old }
    if ($code -ne 0) { throw "$what failed (exit $code):`n$(($out | Select-Object -Last 40) -join "`n")" }
    return $out
}

# The game the plugin builds against: this machine's Steam install (remembered by the plugin build).
$line = & (Join-Path $plugin "tools\find-game.ps1") | Select-Object -First 1
if ($line -notmatch '^Steam\|') { throw "$line" }
$game2 = ($line -split '\|')[1]
$gameVersion = ($line -split '\|')[2]

if ($Test) {
    Write-Host "Testing: the plugin (flight, planners, missions, holo, HUD)..."
    Invoke-Checked "plugin tests" dotnet @("test", (Join-Path $plugin "tests\SE2Vesper.Tests"), "--nologo", "-v", "q") | Out-Null
    Write-Host "Testing: Vesper (codec, model, CLI, companion, voice)..."
    Invoke-Checked "Vesper tests" dotnet @("test", (Join-Path $repo "Vesper.slnx"), "--nologo", "-v", "q") | Out-Null
}

# ---- build: the plugin (which builds her libraries too) and vesper.exe, all Release, one version
foreach ($proj in "SE2Vesper.csproj", "Loader\SE2Vesper.Loader.csproj") {
    Invoke-Checked "Release build ($proj)" dotnet @("build", (Join-Path $plugin $proj), "-c", "Release", "-p:Game2Dir=$game2", "-p:Version=$Version", "--nologo", "-v", "q") | Out-Null
}
$dist = Join-Path $repo "dist"
$cliOut = Join-Path $dist "cli"
if (Test-Path $cliOut) { Remove-Item $cliOut -Recurse -Force }
Invoke-Checked "vesper.exe build" dotnet @("publish", (Join-Path $repo "src\Vesper.Cli\Vesper.Cli.csproj"), "-c", "Release", "-o", $cliOut, "-p:Version=$Version", "--nologo", "-v", "q") | Out-Null

$stage = Join-Path $dist "stage"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
New-Item -ItemType Directory -Force $stage | Out-Null
$built = Join-Path $plugin "bin\Release"

# ---- the plugin, as every prototype ships it, and Vesper herself (she runs inside it)
$pluginFiles = @("SE2Vesper.dll", "0Harmony.dll", "Vesper.Companion.dll", "Vesper.Voice.dll", "Vesper.Core.dll", "NAudio.Core.dll",
                 "NAudio.Wasapi.dll", "System.Numerics.Tensors.dll", "sherpa-onnx.dll", "sherpa-onnx-c-api.dll", "onnxruntime.dll")
foreach ($f in $pluginFiles) { Copy-Item (Join-Path $built $f) $stage }
Copy-Item (Join-Path $plugin "Loader\bin\Release\SE2Vesper.Loader.dll") $stage
Copy-Item (Join-Path $plugin "content\VesperHolo") (Join-Path $stage "VesperHolo") -Recurse

# ---- vesper.exe: its own files; every DLL it needs is one of the plugin's above (the same build)
$cliFiles = @("vesper.exe", "vesper.dll", "vesper.deps.json", "vesper.runtimeconfig.json")
foreach ($f in $cliFiles) { Copy-Item (Join-Path $cliOut $f) $stage }
foreach ($f in Get-ChildItem $cliOut -File) {
    if ($cliFiles -contains $f.Name -or $f.Extension -in ".pdb", ".txt") { continue }
    if (-not (Test-Path (Join-Path $stage $f.Name))) { throw "vesper.exe needs $($f.Name), which the plugin build does not ship" }
}

# ---- her jobs' workspace: what the coding agent reads, and the skill where Claude Code and other agents find it
$workspace = Join-Path $stage "workspace"
New-Item -ItemType Directory -Force $workspace | Out-Null
Copy-Item (Join-Path $package "workspace\*") $workspace
foreach ($skills in ".claude\skills", ".agents\skills") {
    New-Item -ItemType Directory -Force (Join-Path $workspace $skills) | Out-Null
    Copy-Item (Join-Path $repo "skill\se2-vesper") (Join-Path $workspace "$skills\se2-vesper") -Recurse
}

# ---- start scripts, docs and licences
foreach ($f in "launch.cmd", "launch.ps1") { Copy-Item (Join-Path $package $f) $stage }
Copy-Item (Join-Path $plugin "tools\find-game.ps1") $stage
Set-Content (Join-Path $stage "built-for.txt") $gameVersion -Encoding ascii
Copy-Item (Join-Path $repo "LICENSE") (Join-Path $stage "LICENSE.txt")
$utf8 = [Text.UTF8Encoding]::new($false)
$readme = (Get-Content (Join-Path $package "README.md") -Raw).Replace("__GAMEVERSION__", $gameVersion).Replace("__VERSION__", $Version).Replace("__SOURCE__", $Source).TrimEnd() + "`n"
[IO.File]::WriteAllText((Join-Path $stage "README.md"), $readme, $utf8)
# ours, then ONNX Runtime's own notices for the third-party code inside onnxruntime.dll (from its NuGet package)
$ortNotices = Join-Path $built "onnxruntime-ThirdPartyNotices.txt"
if (-not (Test-Path $ortNotices)) { throw "no ${ortNotices}: the Vesper.Voice build copies it from the onnxruntime package" }
$notices = (Get-Content (Join-Path $package "THIRD-PARTY-NOTICES.txt") -Raw).TrimEnd() + "`n`n`n" +
           "ONNX Runtime third-party notices (onnxruntime.dll)`n" + ("-" * 49) + "`n`n" + (Get-Content $ortNotices -Raw).TrimEnd() + "`n"
[IO.File]::WriteAllText((Join-Path $stage "THIRD-PARTY-NOTICES.txt"), $notices.Replace("`r`n", "`n").Replace("`n", "`r`n"), $utf8)

# ---- zip, with forward-slash entry names: Compress-Archive in Windows PowerShell 5.1 writes backslashes, which
# non-Windows unzip tools treat as part of the file name.
$zip = Join-Path $dist "SE2Vesper_v$Version.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Add-Type -AssemblyName System.IO.Compression, System.IO.Compression.FileSystem
$stageFull = (Get-Item $stage).FullName
$archive = [IO.Compression.ZipFile]::Open($zip, 'Create')
try {
    foreach ($f in Get-ChildItem $stageFull -Recurse -File -Force | Sort-Object FullName) {
        $entry = $f.FullName.Substring($stageFull.Length + 1).Replace('\', '/')
        [IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, $f.FullName, $entry, [IO.Compression.CompressionLevel]::Optimal) | Out-Null
    }
} finally { $archive.Dispose() }
Remove-Item $stage -Recurse -Force
Remove-Item $cliOut -Recurse -Force
$size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "Package created: $zip ($size MB, Vesper $Version, built for Space Engineers 2 $gameVersion)"
if (-not $Test) { exit 0 }

# ---------------------------------------------------------------- -Test: the zip as a player gets it
$tmp = Join-Path ([IO.Path]::GetTempPath()) "se2vesper-package-test-$([Guid]::NewGuid().ToString('N').Substring(0, 8))"
$root = Join-Path $tmp "SE2Vesper_v$Version"
New-Item -ItemType Directory -Force $root | Out-Null
$failures = [Collections.Generic.List[string]]::new()
function Test-That([bool]$ok, [string]$what) {
    Write-Host ("{0} {1}" -f $(if ($ok) { "ok  " } else { "FAIL" }), $what)
    if (-not $ok) { $failures.Add($what) }
}
# Everything vesper.exe reads or writes goes to temp folders, never the player's data.
$envBefore = @{}
function Set-TestEnv([string]$name, [string]$value) {
    if (-not $envBefore.ContainsKey($name)) { $envBefore[$name] = [Environment]::GetEnvironmentVariable($name) }
    [Environment]::SetEnvironmentVariable($name, $value)
}
try {
    [IO.Compression.ZipFile]::ExtractToDirectory($zip, $root)

    Write-Host "`nThe zip's files:"
    $files = Get-ChildItem $root -Recurse -File -Force | Sort-Object FullName
    foreach ($f in $files) {
        $rel = $f.FullName.Substring($root.Length + 1)
        Write-Host ("  {0,12:N0}  {1}" -f $f.Length, $rel)
    }
    Write-Host ("  {0,12:N0}  total in {1} files ({2} MB zipped)`n" -f ($files | Measure-Object Length -Sum).Sum, $files.Count, $size)

    # nothing of the Python version: no Python files, no uv, no setup step, no companion app folder
    $pythonFiles = $files | Where-Object { $_.Extension -in ".py", ".pyc", ".pyd" -or $_.Name -in "pyproject.toml", "uv.lock", ".python-version", "setup.ps1", "vesper.cmd", "uv.exe" }
    Test-That (-not $pythonFiles) "no Python files ($(($pythonFiles | ForEach-Object Name) -join ', '))"
    Test-That (-not (Test-Path (Join-Path $root "companion"))) "no companion\ app folder"
    $mentions = $files | Where-Object { $_.Extension -in ".md", ".cmd", ".ps1", ".json" -and $_.Name -ne "THIRD-PARTY-NOTICES.txt" } |
        Where-Object { (Get-Content $_.FullName -Raw) -match '(?i)\buv (run|sync)\b|python|pyproject' }
    Test-That (-not $mentions) "no text file mentions uv or Python ($(($mentions | ForEach-Object Name) -join ', '))"
    foreach ($f in @("SE2Vesper.Loader.dll") + $pluginFiles + $cliFiles + @("launch.cmd", "launch.ps1", "find-game.ps1", "README.md", "built-for.txt", "LICENSE.txt", "THIRD-PARTY-NOTICES.txt")) {
        if (-not (Test-Path (Join-Path $root $f))) { Test-That $false "$f is in the zip" }
    }
    Test-That ((Get-Content (Join-Path $root "README.md") -Raw) -notmatch "__[A-Z]+__") "README placeholders filled"

    # the plugin loads the way the game loads it, from this folder, against the installed game (no game start)
    if (Get-Process SpaceEngineers2 -ErrorAction SilentlyContinue) {
        Test-That $false "load check (close the game first: it opens the same pipe the running plugin uses)"
    } else {
        $loadCheck = Join-Path $plugin "tools\LoadCheck"
        Invoke-Checked "building the load check" dotnet @("build", (Join-Path $loadCheck "LoadCheck.csproj"), "-c", "Release", "--nologo", "-v", "q") | Out-Null
        $old = $ErrorActionPreference
        $ErrorActionPreference = "Continue"
        $report = & dotnet (Join-Path $loadCheck "bin\Release\net9.0\VesperLink.LoadCheck.dll") $root $game2 2>&1 | ForEach-Object { "$_" }
        $code = $LASTEXITCODE
        $ErrorActionPreference = $old
        $report | Where-Object { $_ -match '^(ok  |FAIL)' } | ForEach-Object { Write-Host "    $_" }
        Test-That ($code -eq 0) "the plugin loads offline from the unzipped folder (LoadCheck)"
    }

    # vesper.exe from the unzipped folder, on copies of the test blueprints and temp folders only
    $data = Join-Path $tmp "data"
    $blueprints = Join-Path $data "AppData\Blueprints"
    New-Item -ItemType Directory -Force $blueprints | Out-Null
    Copy-Item (Join-Path $repo "tests\fixtures\blueprints\*") $blueprints -Recurse
    Set-TestEnv "SE2_DATA_DIR" $data
    Set-TestEnv "SE2_VESPER_HOME" (Join-Path $tmp "home")
    Set-TestEnv "SE2_VESPER_CACHE" (Join-Path $tmp "cache")
    Set-TestEnv "SE2_VESPER_LINK" (Join-Path $tmp "runtime")
    Set-TestEnv "SE2_VESPER_PIPE" "se2-vesper-package-test-$PID"
    Set-TestEnv "SE2_VESPER_PLUGIN" $null
    Set-TestEnv "VESPER_API_KEY" "package-test"   # no credential store lookups
    $vesper = Join-Path $root "vesper.exe"

    $v = (Invoke-Checked "vesper.exe --version" $vesper @("--version")) -join ""
    Test-That ($v.Trim() -eq "vesper $Version") "vesper.exe --version: $($v.Trim())"
    $bps = (Invoke-Checked "vesper.exe blueprints" $vesper @("--json", "blueprints")) -join "`n" | ConvertFrom-Json
    $names = @($bps | ForEach-Object { $_.name })
    Test-That ($names.Count -eq 2 -and $names -contains "Grasshopper") "vesper.exe blueprints reads the blueprints folder ($($names -join ', '))"
    $info = (Invoke-Checked "vesper.exe info" $vesper @("info", "Grasshopper 1")) -join "`n"
    Test-That ($info -match "grid 0 'Grasshopper': 31 blocks") "vesper.exe info builds the block catalog from the game and reads a blueprint"
    $status = (Invoke-Checked "vesper.exe link status" $vesper @("--json", "link", "status")) -join "`n" | ConvertFrom-Json
    Test-That ($status.installed -and $status.install_dir -eq $root) "vesper.exe link status finds the plugin in its own folder ($($status.install_dir))"

    # her jobs: vesper.exe resolves them from its folder as the companion in the game does from the plugin's
    $setup = (Invoke-Checked "vesper.exe companion setup" $vesper @("--json", "companion", "setup")) -join "`n" | ConvertFrom-Json
    Test-That ($setup.jobs.workspace -eq (Join-Path $root "workspace")) "her jobs run in workspace\ ($($setup.jobs.workspace))"
    Test-That ($setup.jobs.cli -eq $vesper) "her jobs call this vesper.exe ($($setup.jobs.cli))"
    if ($setup.jobs.unavailable) { Write-Host "    (on this PC jobs would say: $($setup.jobs.unavailable))" }
    foreach ($f in "AGENTS.md", "CLAUDE.md", ".claude\skills\se2-vesper\SKILL.md", ".agents\skills\se2-vesper\SKILL.md") {
        Test-That (Test-Path (Join-Path $root "workspace\$f")) "workspace\$f"
    }
    # the skill built into vesper.exe is the one in the workspace
    $skillOut = Join-Path $tmp "skills"
    Invoke-Checked "vesper.exe install-skill" $vesper @("install-skill", "--dir", $skillOut) | Out-Null
    # (SKILL.md gets a line saying how to run this vesper.exe where the workspace copy has its placeholder)
    function Get-SkillFiles([string]$dir) {
        Get-ChildItem $dir -Recurse -File | ForEach-Object {
            $text = [IO.File]::ReadAllText($_.FullName) -replace '(?m)^(<!-- vesper-command -->|On this machine run it as: .*)\r?$', '<note>'
            "$($_.FullName.Substring($dir.Length)) $($text.GetHashCode())"
        } | Sort-Object
    }
    $installed = Join-Path $skillOut "se2-vesper"
    $same = -not (Compare-Object @(Get-SkillFiles $installed) @(Get-SkillFiles (Join-Path $root "workspace\.claude\skills\se2-vesper")))
    $note = (Get-Content (Join-Path $installed "SKILL.md") -Raw).Contains("`"$vesper`" <command>")
    Test-That ($same -and $note) "vesper.exe install-skill writes the workspace's skill, with how to run this vesper.exe"
} finally {
    foreach ($k in $envBefore.Keys) { [Environment]::SetEnvironmentVariable($k, $envBefore[$k]) }
    Remove-Item $tmp -Recurse -Force -ErrorAction SilentlyContinue
}
if ($failures.Count -gt 0) { throw "package test failed: $($failures -join '; ')" }
Write-Host "`nPackage test passed: $zip"
