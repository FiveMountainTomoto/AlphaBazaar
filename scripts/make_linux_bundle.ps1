<#
.SYNOPSIS
    Builds the Linux training bundle: one tar.gz that runs on a Linux machine without The Bazaar.

.DESCRIPTION
    dist/alphabazaar-train-linux/ (packed to dist/alphabazaar-train-linux.tar.gz):
      aab.sh                     Linux entry point: setup / smoke / train / eval / env
      README_LINUX.md            how to use it
      repo/                      git archive HEAD (the committed repository)
      runtime/bin/               BazaarSandbox.dll + managed game assemblies + runtimes/linux-x64 (SQLite)
      runtime/data/              vocab_19_2.db, client_GameData.db, ghost_pool.jsonl, encounter_tiers_by_day.json
      runtime/model/             opponent_copies.tsv, model.pt, policy_config.json, trial, commit

    The Linux machine needs: .NET 9 runtime, Python 3 with venv, and (for the first setup) network to
    fetch the PyTorch wheel + the .NET runtime unless already present / provided under wheels/.

.EXAMPLE
    .\scripts\make_linux_bundle.ps1
    .\scripts\make_linux_bundle.ps1 -SkipModel -SkipClientDb -NoTar
#>
param(
    [string]$OutDir = 'dist',
    [string]$Name = 'alphabazaar-train-linux',
    [switch]$SkipModel,
    [switch]$SkipClientDb,
    [switch]$NoTar
)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot

function Copy-TextLF([string]$src, [string]$dst) {
    $text = [System.IO.File]::ReadAllText($src) -replace "`r`n", "`n"
    [System.IO.File]::WriteAllText($dst, $text, (New-Object System.Text.UTF8Encoding($false)))
}

$dirty = git -C $root status --porcelain
if ($dirty) { Write-Warning 'working tree has uncommitted changes: repo/ is git archive HEAD (committed files only)' }

$out = Join-Path $root $OutDir
New-Item -ItemType Directory -Force -Path $out | Out-Null
$stage = Join-Path $out $Name
if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
New-Item -ItemType Directory -Force -Path $stage | Out-Null

Write-Host '==> [1/6] code: git archive HEAD -> repo/'
$tmpTar = Join-Path $out '_repo.tar'
git -C $root archive --format=tar --prefix=repo/ HEAD -o $tmpTar
if ($LASTEXITCODE -ne 0) { throw 'git archive failed' }
tar.exe -xf $tmpTar -C $stage
if ($LASTEXITCODE -ne 0) { throw 'extracting the repo archive failed' }
Remove-Item -LiteralPath $tmpTar -Force

Write-Host '==> [2/6] runtime/bin (BazaarSandbox + managed game assemblies + runtimes/linux-x64)'
$binSrc = Join-Path $root 'runtime\bin'
if (-not (Test-Path -LiteralPath (Join-Path $binSrc 'BazaarSandbox.dll'))) { throw "missing $binSrc\BazaarSandbox.dll (build the bridge first)" }
$binDst = Join-Path $stage 'runtime\bin'
Copy-Item -LiteralPath $binSrc -Destination $binDst -Recurse
$runtimes = Join-Path $binDst 'runtimes'
if (Test-Path -LiteralPath $runtimes) {
    Get-ChildItem -LiteralPath $runtimes -Directory | Where-Object { $_.Name -ne 'linux-x64' } | Remove-Item -Recurse -Force
}
foreach ($drop in 'BazaarSandbox.exe', 'BazaarSandbox.pdb') {
    $p = Join-Path $binDst $drop
    if (Test-Path -LiteralPath $p) { Remove-Item -LiteralPath $p -Force }
}

Write-Host '==> [3/6] runtime/data + runtime/model'
$dataDst = Join-Path $stage 'runtime\data'
New-Item -ItemType Directory -Force -Path $dataDst | Out-Null
foreach ($f in 'vocab_19_2.db', 'ghost_pool.jsonl', 'encounter_tiers_by_day.json') {
    $src = Join-Path $root "runtime\data\$f"
    if (-not (Test-Path -LiteralPath $src)) { throw "missing $src (from the GitHub Release weights / the game cache)" }
    Copy-Item -LiteralPath $src -Destination (Join-Path $dataDst $f)
}
if (-not $SkipClientDb) {
    $client = Join-Path $root 'runtime\data\client_dd5272c98cede52ecd32441ab5eb5114.db'
    if (Test-Path -LiteralPath $client) { Copy-Item -LiteralPath $client -Destination (Join-Path $dataDst 'client_GameData.db') }
    else { Write-Warning 'client GameData.db not found: aab.sh will use vocab_19_2.db as --struct-db (537 structure ids)' }
}
$modelDst = Join-Path $stage 'runtime\model'
New-Item -ItemType Directory -Force -Path $modelDst | Out-Null
foreach ($f in 'opponent_copies.tsv', 'policy_config.json', 'trial', 'commit') {
    $src = Join-Path $root "runtime\model\$f"
    if (Test-Path -LiteralPath $src) { Copy-Item -LiteralPath $src -Destination (Join-Path $modelDst $f) }
}
if (-not $SkipModel) {
    $m = Join-Path $root 'runtime\model\model.pt'
    if (Test-Path -LiteralPath $m) { Copy-Item -LiteralPath $m -Destination (Join-Path $modelDst 'model.pt') }
    else { Write-Warning 'runtime\model\model.pt not found: no checkpoint to evaluate or fine-tune' }
}

Write-Host '==> [4/6] bundle scripts (LF line endings)'
Copy-TextLF (Join-Path $root 'scripts\linux_bundle\aab.sh') (Join-Path $stage 'aab.sh')
Copy-TextLF (Join-Path $root 'scripts\linux_bundle\README_LINUX.md') (Join-Path $stage 'README_LINUX.md')

Write-Host '==> [5/6] summary'
$files = Get-ChildItem -LiteralPath $stage -Recurse -File
$total = ($files | Measure-Object Length -Sum).Sum
Write-Host ("    {0} files, {1:N1} MB raw" -f $files.Count, ($total / 1MB))
foreach ($top in Get-ChildItem -LiteralPath $stage) {
    if ($top.PSIsContainer) {
        $s = (Get-ChildItem -LiteralPath $top.FullName -Recurse -File | Measure-Object Length -Sum).Sum
    } else {
        $s = $top.Length
    }
    Write-Host ("      {0,-16} {1,8:N1} MB" -f $top.Name, ($s / 1MB))
}

if ($NoTar) { Write-Host "staged at $stage (-NoTar)"; return }

Write-Host '==> [6/6] tar.gz'
$tgz = Join-Path $out "$Name.tar.gz"
if (Test-Path -LiteralPath $tgz) { Remove-Item -LiteralPath $tgz -Force }
tar.exe -czf $tgz -C $out $Name
if ($LASTEXITCODE -ne 0) { throw 'tar failed' }
Write-Host ("bundle: {0}  ({1:N1} MB)" -f $tgz, ((Get-Item -LiteralPath $tgz).Length / 1MB))
Write-Host ''
Write-Host 'on the Linux machine:'
Write-Host "  tar -xzf $Name.tar.gz"
Write-Host "  cd $Name && chmod +x aab.sh"
Write-Host '  ./aab.sh setup'
Write-Host '  ./aab.sh smoke'
Write-Host '  ./aab.sh train'
