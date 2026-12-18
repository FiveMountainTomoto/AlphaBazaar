<#
.SYNOPSIS
    Launch AlphaBazaar in Auto Mode (experimental — use at your own risk; Advisor mode is recommended).

.EXAMPLE
    .\scripts\run_auto.ps1
    .\scripts\run_auto.ps1 -LaunchGame
#>
param(
    [string]$GameDir = '',
    [switch]$LaunchGame,
    [string]$Hero = 'Vanessa'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot '_bazaar_dir.ps1')
$GameDir = Resolve-BazaarGameDir -GameDir $GameDir
if (-not $GameDir) {
    throw 'Could not find The Bazaar: pass -GameDir or set $env:BAZAAR_GAME to its install folder (the one with TheBazaar.exe)'
}
$stateFile = Join-Path $GameDir 'BepInEx\bazaar_state\state.json'
if ($LaunchGame -and -not (Get-Process TheBazaar -ErrorAction SilentlyContinue)) {
    $appId = Get-BazaarAppId $GameDir
    Write-Host "==> starting The Bazaar (steam://rungameid/$appId) ..."
    Start-Process "steam://rungameid/$appId"
    for ($i = 0; $i -lt 180 -and -not (Test-Path $stateFile); $i++) { Start-Sleep -Seconds 1 }
}
$env:BAZAAR_GAME = $GameDir
$env:LIVE_RL_CACHE = Join-Path $root 'runtime'
if (-not $env:LIVE_RL_SPARRING) { $env:LIVE_RL_SPARRING = '32' }

& (Join-Path $root '.venv\Scripts\python.exe') -u (Join-Path $root 'python\live_rl\drive.py') `
    --hero $Hero --hud window --no-video --take-over --pace human --runs 10 @args
