# Builds vesper.exe (src\Vesper.Cli, Release) when it is missing or its sources changed since the last build: what
# the repo's vesper.cmd runs before every command. Quiet when nothing changed; build messages go to stderr, so a
# command's --json output stays clean. Exit code 1 when the build fails.
#   tools\vesper-build.ps1 [-Force]
param([switch]$Force)
$ErrorActionPreference = "Stop"
$repo = Split-Path $PSScriptRoot -Parent
$out = Join-Path $repo "src\Vesper.Cli\bin\Release\net9.0"
$exe = Join-Path $out "vesper.exe"
$stamp = Join-Path $out ".vesper-build-stamp"   # written after each successful build (the exe itself may not change)

function Write-Err([string]$text) { [Console]::Error.WriteLine($text) }

# The newest source vesper.exe is built from: its project and the libraries it references, the embedded skill and
# data, and the shared build settings (bin and obj skipped).
function Get-NewestSource {
    $newest = [DateTime]::MinValue
    $dirs = [Collections.Generic.Stack[string]]::new()
    foreach ($d in "src\Vesper.Cli", "src\Vesper.Core", "src\Vesper.Companion", "src\Vesper.Voice", "skill\se2-vesper") {
        $dirs.Push((Join-Path $repo $d))
    }
    while ($dirs.Count -gt 0) {
        $d = $dirs.Pop()
        if (-not [IO.Directory]::Exists($d)) { continue }
        foreach ($f in [IO.Directory]::EnumerateFiles($d)) {
            $t = [IO.File]::GetLastWriteTimeUtc($f)
            if ($t -gt $newest) { $newest = $t }
        }
        foreach ($sub in [IO.Directory]::EnumerateDirectories($d)) {
            $name = [IO.Path]::GetFileName($sub)
            if ($name -ne "bin" -and $name -ne "obj") { $dirs.Push($sub) }
        }
    }
    foreach ($f in "src\Directory.Build.props", "version.props", "nuget.config") {
        $p = Join-Path $repo $f
        if ([IO.File]::Exists($p)) {
            $t = [IO.File]::GetLastWriteTimeUtc($p)
            if ($t -gt $newest) { $newest = $t }
        }
    }
    return $newest
}

function Test-Stale {
    if ($Force) { return $true }
    if (-not [IO.File]::Exists($exe) -or -not [IO.File]::Exists($stamp)) { return $true }
    return (Get-NewestSource) -gt [IO.File]::GetLastWriteTimeUtc($stamp)
}

if (-not (Test-Stale)) { exit 0 }

# One build at a time per checkout (agents run vesper commands side by side).
$key = [BitConverter]::ToString([Security.Cryptography.SHA256]::Create().ComputeHash([Text.Encoding]::UTF8.GetBytes($repo.ToLowerInvariant()))).Replace("-", "").Substring(0, 16)
$mutex = [Threading.Mutex]::new($false, "Local\se2-vesper-cli-build-$key")
try {
    try { [void]$mutex.WaitOne([TimeSpan]::FromMinutes(5)) } catch [Threading.AbandonedMutexException] { }
    if (-not (Test-Stale)) { exit 0 }   # built by another vesper.cmd meanwhile
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Err "vesper.cmd: the .NET SDK (9 or newer) is needed to build vesper.exe: https://dotnet.microsoft.com/download"
        exit 1
    }
    Write-Err "vesper.cmd: building vesper.exe (its sources changed)..."
    $project = Join-Path $repo "src\Vesper.Cli\Vesper.Cli.csproj"
    $old = $ErrorActionPreference
    $ErrorActionPreference = "Continue"   # dotnet's stderr lines are not script errors
    $log = & dotnet build $project -c Release --nologo -v q 2>&1 | ForEach-Object { "$_" }
    $code = $LASTEXITCODE
    $ErrorActionPreference = $old
    if ($code -ne 0) {
        $log | Where-Object { $_.Trim().Length -gt 0 } | Select-Object -Last 40 | ForEach-Object { Write-Err $_ }
        if (($log -join "`n") -match "being used by another process") {
            Write-Err "vesper.cmd: vesper.exe is running (a watch in another terminal?): stop it, then run this again"
        }
        Write-Err "vesper.cmd: building vesper.exe failed (exit $code)"
        exit 1
    }
    [IO.File]::WriteAllText($stamp, (Get-Date).ToString("o"))
} finally {
    try { $mutex.ReleaseMutex() } catch { }
    $mutex.Dispose()
}
exit 0
