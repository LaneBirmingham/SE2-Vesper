# Makes the shareable zip (PrototypeEngineers layout: package.ps1 next to the project). Vesper's release is the whole
# system - this plugin with Vesper herself inside it, plus vesper.exe and her jobs' workspace - so the work is done by
# the repository's package.ps1:
#   package.ps1 [-Version 0.3.0] [-Source <url>] [-Test]   ->  ..\dist\SE2Vesper_v<version>.zip
param([string]$Version, [string]$Source = "", [switch]$Test)
& (Join-Path (Split-Path $PSScriptRoot -Parent) "package.ps1") @PSBoundParameters
