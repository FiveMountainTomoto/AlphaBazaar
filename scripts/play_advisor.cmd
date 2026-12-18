@echo off
rem Double-click: start The Bazaar (if it is not running) and AlphaBazaar in Advisor mode with its own HUD window.
rem The game folder is found automatically via Steam's libraries (or set BAZAAR_GAME first).
powershell -NoProfile -ExecutionPolicy Bypass -File "%~dp0run_advisor.ps1" -LaunchGame %*
if errorlevel 1 pause
