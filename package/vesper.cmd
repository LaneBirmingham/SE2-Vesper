@echo off
rem The vesper command from this folder: `vesper.cmd -h`, `vesper.cmd link status`, `vesper.cmd perf`,
rem `vesper.cmd companion window`, `vesper.cmd mission survey Scout`... (launch.cmd sets it up the first time).
setlocal
if not exist "%~dp0companion\.venv\Scripts\vesper.exe" (
  echo Vesper is not set up yet: run launch.cmd or setup.ps1 first.
  exit /b 1
)
set "UV_PYTHON_INSTALL_DIR=%~dp0.runtime\python"
"%~dp0companion\.venv\Scripts\vesper.exe" %*
