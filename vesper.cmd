@echo off
rem The vesper command in this checkout: builds vesper.exe (src\Vesper.Cli, Release) when its sources changed,
rem then runs it with the arguments given. Needs the .NET SDK 9 or newer.
rem   .\vesper.cmd <command> ...     PowerShell, cmd
rem   ./vesper.cmd <command> ...     Git Bash
rem The build check is tools\vesper-build.ps1 (build messages go to stderr). VESPER_NO_BUILD=1 skips it.
setlocal
if not "%VESPER_NO_BUILD%"=="1" (
  powershell -NoProfile -NonInteractive -ExecutionPolicy Bypass -File "%~dp0tools\vesper-build.ps1"
  if errorlevel 1 exit /b 1
)
"%~dp0src\Vesper.Cli\bin\Release\net9.0\vesper.exe" %*
exit /b %ERRORLEVEL%
