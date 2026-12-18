<#
.SYNOPSIS
    Launch AlphaBazaar in Advisor (军师) mode — the default, recommended mode — on Windows.

.DESCRIPTION
    Starts python/live_rl/drive.py with --advisor --hud window: the separate always-on-top HUD window
    shows the top-3 recommendations and the Off / Advisor / Auto buttons. Nothing is drawn inside the game
    (the plugin only reads state and takes commands), so game capture stays clean.

    Advisor mode is the default: the driver writes ai_mode.json = "advisor" (and removes autoplay.flag)
    when it starts, even if the last session was left in auto.

    -LaunchGame starts The Bazaar through Steam (when it is not running yet) and waits until the plugin
    has written its first snapshot; the game folder is found automatically via Steam's libraries.

.EXAMPLE
    .\scripts\run_advisor.ps1
    .\scripts\run_advisor.ps1 -LaunchGame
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
$lockFile = Join-Path $GameDir 'BepInEx\bazaar_state\driver.lock'
if (Test-Path $lockFile) {
    $age = ((Get-Date) - (Get-Item $lockFile).LastWriteTime).TotalSeconds
    if ($age -lt 20) {
        Write-Host 'AlphaBazaar driver is already running (driver.lock is fresh) - see its HUD window.'
        return
    }
}
if ($LaunchGame -and -not (Get-Process TheBazaar -ErrorAction SilentlyContinue)) {
    $appId = Get-BazaarAppId $GameDir
    Write-Host "==> starting The Bazaar (steam://rungameid/$appId) ..."
    Start-Process "steam://rungameid/$appId"
    for ($i = 0; $i -lt 180 -and -not (Test-Path $stateFile); $i++) { Start-Sleep -Seconds 1 }
    if (Test-Path $stateFile) { Write-Host '==> plugin loaded (state.json written)' }
    else { Write-Warning 'the plugin has not written state.json after 180 s; continuing anyway (check BepInEx\LogOutput.log)' }
}
$env:BAZAAR_GAME = $GameDir
$env:LIVE_RL_CACHE = Join-Path $root 'runtime'
if (-not $env:LIVE_RL_SPARRING) { $env:LIVE_RL_SPARRING = '32' }
if (-not (Test-Path $stateFile)) {
    Write-Warning "no state.json in $GameDir\BepInEx\bazaar_state yet: start The Bazaar with the plugin first (or add -LaunchGame)"
}

& (Join-Path $root '.venv\Scripts\python.exe') -u (Join-Path $root 'python\live_rl\drive.py') `
    --hero $Hero --advisor --hud window --no-video --take-over --wait-run --runs 100 @args
