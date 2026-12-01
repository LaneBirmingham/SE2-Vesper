# Sets Vesper's companion up in this folder (launch.cmd runs it the first time; run it again to repair or after
# unzipping a newer version over this one):
#   1. uv (yours if it is on PATH, else a pinned, checksum-verified copy in .runtime\uv)
#   2. Python 3.13 (uv's own, in .runtime\python) and her packages (companion\.venv, from companion\uv.lock)
#   3. how she talks: Claude Code (your Claude login, no key) or an OpenAI-compatible API (its key goes into the
#      Windows Credential Manager, never into a file)
#   4. her voice and speech-to-text models (downloaded once, about 800 MB)
#   5. a "Vesper Window" Start menu entry (the conversation, a box to type to her, volume and speed)
# Nothing is installed outside this folder but the models (%LOCALAPPDATA%\se2-vesper, the Hugging Face cache), uv's
# package cache, the key and the shortcut. Settings and logs: %USERPROFILE%\.se2-vesper.
#   setup.ps1 [-Mode claude|api [-ApiBase <url>] [-ApiModel <name>]] [-SkipKey] [-SkipModels] [-NoShortcut]
#   (-SkipKey: no questions; with no endpoint key she talks through Claude Code)
param([ValidateSet("", "claude", "api")][string]$Mode = "", [string]$ApiBase = "", [string]$ApiModel = "",
      [switch]$SkipKey, [switch]$SkipModels, [switch]$NoShortcut)
$ErrorActionPreference = "Stop"
$root = $PSScriptRoot
$rt = Join-Path $root ".runtime"
$companion = Join-Path $root "companion"
$UvVersion = "0.12.22"
$UvSha256 = "ea1397797a0ca15f63516dd0f49c2dde9776db9be5861cab152ebe8ad199894d"

# Runs a program and returns its exit code. Windows PowerShell turns a program's stderr (uv's progress lines) into
# errors, and "Stop" would end the script on the first one: judge programs by their exit code instead.
function Invoke-Native([string]$exe, [string[]]$arguments) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { & $exe @arguments 2>&1 | ForEach-Object { "$_" } | Out-Host; return $LASTEXITCODE }
    finally { $ErrorActionPreference = $old }
}

# A program's standard output as text (stderr dropped), for questions like "is there a key".
function Get-NativeOutput([string]$exe, [string[]]$arguments) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = "Continue"
    try { return ((& $exe @arguments 2>$null) -join "`n").Trim() }
    finally { $ErrorActionPreference = $old }
}

function Get-Uv {
    $own = Join-Path $rt "uv\uv.exe"
    if (Test-Path $own) { return $own }
    $onPath = Get-Command uv -ErrorAction SilentlyContinue
    if ($onPath) { return $onPath.Source }
    Write-Host "Downloading uv $UvVersion (Python package manager, from github.com/astral-sh/uv)..."
    $zip = Join-Path $rt "uv.zip"
    New-Item -ItemType Directory -Force $rt | Out-Null
    $url = "https://github.com/astral-sh/uv/releases/download/$UvVersion/uv-x86_64-pc-windows-msvc.zip"
    [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
    Invoke-WebRequest $url -OutFile $zip -UseBasicParsing
    $hash = (Get-FileHash $zip -Algorithm SHA256).Hash.ToLowerInvariant()
    if ($hash -ne $UvSha256) {
        Remove-Item $zip -Force
        throw "uv download does not match its published checksum (got $hash): not using it."
    }
    Expand-Archive $zip (Join-Path $rt "uv") -Force
    Remove-Item $zip -Force
    if (-not (Test-Path $own)) { throw "uv.exe not found in the download" }
    return $own
}

$uv = Get-Uv
Write-Host "uv:      $uv"

# Python and packages, all inside this folder. uv-managed Python only: the Microsoft Store Python would hide the
# files Vesper writes for the game (AppData virtualization).
$env:UV_PYTHON_INSTALL_DIR = Join-Path $rt "python"
Write-Host "Installing Python 3.13 and Vesper's packages (once; about 300 MB)..."
$code = Invoke-Native $uv @("sync", "--project", $companion, "--frozen", "--no-dev", "--extra", "companion", "--managed-python", "--python", "3.13")
if ($code -ne 0) { throw "Installing Vesper's packages failed (see above). Check the internet connection and run setup.ps1 again." }
$vesper = Join-Path $companion ".venv\Scripts\vesper.exe"
$python = Join-Path $companion ".venv\Scripts\python.exe"
if (-not (Test-Path $vesper)) { throw "Setup finished but $vesper is missing." }

# How she talks: through Claude Code (the player's Claude login, no extra key) or through any OpenAI-compatible chat
# endpoint (DeepSeek, OpenAI, OpenRouter, a local server). Asked once; `vesper.cmd companion setup --mode ...` changes it.
function Get-ChatState {
    $json = Get-NativeOutput $vesper @("companion", "setup", "--json")
    try { return $json | ConvertFrom-Json } catch { return $null }
}

function Test-ClaudeLogin([string]$exe) {
    if (-not $exe) { return $false }
    try { return [bool]((Get-NativeOutput $exe @("auth", "status")) | ConvertFrom-Json).loggedIn } catch { return $false }
}

function Read-Secret([string]$prompt) {
    $secure = Read-Host $prompt -AsSecureString
    $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
    try { return [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr).Trim() }
    finally { [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr) }
}

function Set-ApiChat([string]$base, [string]$model, [string]$key) {
    $arguments = @("companion", "setup", "--mode", "api", "--api-base", $base, "--api-model", $model)
    $tmp = $null
    if ($key) {
        $tmp = [IO.Path]::GetTempFileName()
        [IO.File]::WriteAllText($tmp, $key)
        $arguments += @("--key-file", $tmp)
    }
    try {
        if ((Invoke-Native $vesper $arguments) -ne 0) { Write-Warning "Saving the endpoint failed (see above)." }
    } finally {
        if ($tmp) { Remove-Item $tmp -Force -ErrorAction SilentlyContinue }
    }
}

$state = Get-ChatState
$claudeReady = Test-ClaudeLogin $state.claude
$choice = $Mode
if (-not $choice -and $state -and $state.mode -eq "auto" -and -not $state.api_key -and -not $SkipKey) {
    Write-Host ""
    Write-Host "How should Vesper talk?"
    $note = if ($claudeReady) { "found, signed in" } elseif ($state.claude) { "found, not signed in: run 'claude' once" } else { "not installed: https://claude.com/claude-code" }
    Write-Host "  1  Claude Code: your Claude login, no extra key ($note)"
    Write-Host "  2  An OpenAI-compatible API: DeepSeek, OpenAI, OpenRouter or a local server (Ollama, LM Studio...)"
    $answer = Read-Host "1 or 2 (Enter: 1)"
    $choice = if ($answer.Trim() -eq "2") { "api" } else { "claude" }
}
if ($choice -eq "api") {
    # -SkipKey asks nothing: the endpoint and model come from -ApiBase/-ApiModel (or DeepSeek's), the key stays as is.
    $base = $ApiBase
    if (-not $base -and -not $SkipKey) { $base = (Read-Host "API base URL (Enter: https://api.deepseek.com)").Trim() }
    if (-not $base) { $base = "https://api.deepseek.com" }
    $default = if ($base -match "deepseek") { "deepseek-flash" } else { "" }
    $model = $ApiModel
    if (-not $model -and $SkipKey) { $model = $default }
    while (-not $model) {
        if ($SkipKey) { throw "-ApiModel is needed for $base" }
        $model = (Read-Host ("Model name" + $(if ($default) { " (Enter: $default)" } else { "" }))).Trim()
        if (-not $model) { $model = $default }
    }
    $key = ""
    if (-not $SkipKey) {
        Write-Host "Paste the API key (it goes into the Windows Credential Manager; Enter: keep the one stored, or none"
        Write-Host "for a local server)."
        $key = Read-Secret "API key"
    }
    Set-ApiChat $base $model $key
} elseif ($choice -eq "claude") {
    [void](Invoke-Native $vesper @("companion", "setup", "--mode", "claude"))
    if (-not $claudeReady) {
        Write-Host "Claude Code is not ready: install it from https://claude.com/claude-code and run 'claude' once to sign in." -ForegroundColor Yellow
    }
}
$state = Get-ChatState
if ($state) {
    Write-Host "Vesper talks through: $($state.talks_through)"
    foreach ($p in $state.problems) { Write-Host "  ! $p" -ForegroundColor Yellow }
}

if (-not $SkipModels) {
    Write-Host "Downloading her voice and speech-to-text models (once)..."
    [void](Invoke-Native $vesper @("companion", "setup", "--models"))
}

if (-not $NoShortcut) {
    [void](Invoke-Native $vesper @("companion", "window", "--shortcut"))
}
Write-Host ""
Write-Host "Vesper is set up. launch.cmd starts her and the game." -ForegroundColor Green
