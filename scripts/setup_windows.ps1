<#
.SYNOPSIS
    Windows counterpart of scripts/setup.sh for AlphaBazaar:
      1. copies the game's runtime assemblies from the local Steam install into bridge/sandbox/lib/
      2. builds the C# bridge (BazaarSandbox + LiveRl) into runtime/bin/
      3. builds & installs the BepInEx plugin (BazaarStateDump.dll = state bridge + commands; draws nothing in-game)
      4. creates .venv and installs PyTorch (CPU) + NumPy

.DESCRIPTION
    Needs .NET 9 SDK, Python 3.10+ and The Bazaar installed through Steam with BepInEx 5 in its folder.
    The model weights are not built here: download alphabazaar-v0.1-weights.tar.gz from the GitHub
    Releases and extract it into runtime/ (model/, placer/, data/).

    -NuGetSource overrides the NuGet feed used for restore: the machine-wide NuGet.Config can list local
    folders that no longer exist (NU1301), and pointing restore at nuget.org bypasses them.

.EXAMPLE
    $env:BAZAAR_GAME = 'D:\SteamLibrary\steamapps\common\The Bazaar'
    .\scripts\setup_windows.ps1
#>
param(
    [string]$GameDir = '',
    [string]$Python = 'python',
    [string]$NuGetSource = 'https://api.nuget.org/v3/index.json',
    [switch]$SkipPython,
    [switch]$NoAutoStart,
    [string]$Hero = 'Vanessa'
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
. (Join-Path $PSScriptRoot '_bazaar_dir.ps1')
$GameDir = Resolve-BazaarGameDir -GameDir $GameDir
if (-not $GameDir) {
    throw 'Could not find The Bazaar: pass -GameDir or set $env:BAZAAR_GAME to its install folder (the one with TheBazaar.exe)'
}

$dotnet = (Get-Command dotnet -ErrorAction SilentlyContinue).Source
if (-not $dotnet) { throw '.NET 9 SDK not found: install it or put dotnet on PATH' }

$managed = Join-Path $GameDir 'TheBazaar_Data\Managed'
$bepinex = Join-Path $GameDir 'BepInEx\core\BepInEx.dll'
if (-not (Test-Path $managed)) { throw "Could not find The Bazaar's Managed assemblies at: $managed (set BAZAAR_GAME / -GameDir)" }
if (-not (Test-Path $bepinex)) { throw "BepInEx 5 is not installed in $GameDir (no BepInEx\core\BepInEx.dll)" }

Write-Host '==> [1/4] Syncing local game assemblies into bridge/sandbox/lib/ (local only, gitignored)'
$lib = Join-Path $root 'bridge\sandbox\lib'
New-Item -ItemType Directory -Force -Path $lib | Out-Null
foreach ($dll in 'BazaarGameShared.dll', 'MessagePack.dll', 'MessagePack.Annotations.dll', 'Newtonsoft.Json.dll', 'Nanoid.dll') {
    Copy-Item -LiteralPath (Join-Path $managed $dll) -Destination (Join-Path $lib $dll) -Force
}

Write-Host '==> [2/4] Building LiveRl C# bridge -> runtime/bin/'
$liveRl = Join-Path $root 'bridge\sandbox\LiveRl'
New-Item -ItemType Directory -Force -Path $liveRl | Out-Null
Copy-Item -Path (Join-Path $root 'bridge\LiveRl\*.cs') -Destination $liveRl -Force
& $dotnet build (Join-Path $root 'bridge\sandbox\BazaarSandbox.csproj') -c Release -o (Join-Path $root 'runtime\bin') `
    -p:StartupObject=BazaarSandbox.LiveRl.Entry -p:RestoreSources=$NuGetSource -nologo -v quiet
if ($LASTEXITCODE -ne 0) { throw 'building the C# bridge failed' }

Write-Host "==> [3/4] Building & installing BepInEx HUD/Glow plugin -> $GameDir\BepInEx\plugins\BazaarStateDump\"
& $dotnet build (Join-Path $root 'plugin\StateDump\StateDump.csproj') -c Release -nologo -v quiet `
    -p:GameDir="$GameDir" -p:ManagedPath="$managed" -p:RestoreSources=$NuGetSource
if ($LASTEXITCODE -ne 0) { throw 'building the plugin failed' }
$dst = Join-Path $GameDir 'BepInEx\plugins\BazaarStateDump'
New-Item -ItemType Directory -Force -Path $dst | Out-Null
Copy-Item -LiteralPath (Join-Path $root 'plugin\StateDump\bin\Release\netstandard2.1\BazaarStateDump.dll') -Destination (Join-Path $dst 'BazaarStateDump.dll.new') -Force
Move-Item -LiteralPath (Join-Path $dst 'BazaarStateDump.dll.new') -Destination (Join-Path $dst 'BazaarStateDump.dll') -Force

if ($NoAutoStart) {
    Write-Host '     not writing autostart.json (-NoAutoStart): starting the game will not start the driver'
} else {
    Write-Host '     writing autostart.json: starting the game starts the advisor driver + HUD window by itself'
    $cfg = [ordered]@{
        python = (Join-Path $root '.venv\Scripts\python.exe')
        script = (Join-Path $root 'python\live_rl\drive.py')
        args   = @('--hero', $Hero, '--advisor', '--hud', 'window', '--no-video', '--take-over', '--wait-run', '--runs', '100')
        cwd    = $root
        log    = (Join-Path $root 'runtime\driver.log')
        env    = [ordered]@{
            LIVE_RL_CACHE   = (Join-Path $root 'runtime')
            LIVE_RL_SPARRING = '32'
            BAZAAR_GAME     = $GameDir
        }
    }
    $cfg | ConvertTo-Json -Depth 4 | Set-Content -LiteralPath (Join-Path $dst 'autostart.json') -Encoding UTF8
}

if ($SkipPython) {
    Write-Host '==> [4/4] Skipped (-SkipPython)'
} else {
    Write-Host '==> [4/4] Setting up Python virtual environment (.venv) with CPU PyTorch + NumPy'
    $venv = Join-Path $root '.venv'
    if (-not (Test-Path $venv)) { & $Python -m venv $venv }
    $venvPy = Join-Path $venv 'Scripts\python.exe'
    & $venvPy -m pip install --disable-pip-version-check -q --upgrade pip
    & $venvPy -m pip install --disable-pip-version-check -q --only-binary :all: --index-url https://download.pytorch.org/whl/cpu torch
    if ($LASTEXITCODE -ne 0) { throw 'installing CPU PyTorch failed' }
    & $venvPy -m pip install --disable-pip-version-check -q -r (Join-Path $root 'python\requirements.txt')
    if ($LASTEXITCODE -ne 0) { throw 'installing python/requirements.txt failed' }
}

Write-Host ''
Write-Host 'Setup complete!'
Write-Host 'Next: download the model weights bundle from GitHub Releases into runtime/model/, runtime/placer/ and runtime/data/,'
Write-Host "restart The Bazaar, then run:  `$env:BAZAAR_GAME='$GameDir'; .\scripts\run_advisor.ps1"
