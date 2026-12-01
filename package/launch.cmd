@echo off
rem Double-click to start Vesper and Space Engineers 2 (Steam) with the Vesper plugin.
rem The first run sets Vesper up (a few minutes: Python, her packages and voice models download once).
rem A plugin is unsigned code with full access to your PC: only run it if you trust the sender.
rem Finds the game through Steam automatically. If Steam can't be found, run once in PowerShell:
rem   .\find-game.ps1 -SteamDir "<folder containing steam.exe>"
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0launch.ps1" %*
if errorlevel 1 pause
