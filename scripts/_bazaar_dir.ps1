# Shared helpers for the Windows scripts: find The Bazaar's install folder and its Steam app id.
# Dot-source this file:  . (Join-Path $PSScriptRoot '_bazaar_dir.ps1')

function Resolve-BazaarGameDir {
    param([string]$GameDir)
    foreach ($candidate in @($GameDir, $env:BAZAAR_GAME)) {
        if ($candidate -and (Test-Path (Join-Path $candidate 'TheBazaar_Data'))) { return $candidate }
    }
    $candidates = New-Object System.Collections.Generic.List[string]
    $candidates.Add('C:\Program Files (x86)\Steam\steamapps\common\The Bazaar')
    $candidates.Add('C:\Program Files\Steam\steamapps\common\The Bazaar')
    try {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction Stop).SteamPath
        if ($steam) {
            $steam = $steam -replace '/', '\'
            $vdf = Join-Path $steam 'steamapps\libraryfolders.vdf'
            if (Test-Path $vdf) {
                foreach ($m in [regex]::Matches((Get-Content -LiteralPath $vdf -Raw), '"path"\s+"([^"]+)"')) {
                    $library = $m.Groups[1].Value -replace '\\\\', '\'
                    $candidates.Add((Join-Path $library 'steamapps\common\The Bazaar'))
                }
            }
            $candidates.Add((Join-Path $steam 'steamapps\common\The Bazaar'))
        }
    } catch { }
    foreach ($c in $candidates) {
        if (Test-Path (Join-Path $c 'TheBazaar_Data')) { return $c }
    }
    return $null
}

function Get-BazaarAppId {
    param([string]$GameDir)
    try {
        $steamapps = Split-Path (Split-Path $GameDir -Parent) -Parent  # ...\steamapps\common\The Bazaar -> ...\steamapps
        $acf = Get-ChildItem -LiteralPath $steamapps -Filter 'appmanifest_*.acf' -ErrorAction Stop |
            Where-Object { (Get-Content -LiteralPath $_.FullName -Raw) -match '"name"\s+"The Bazaar"' } |
            Select-Object -First 1
        if ($acf) {
            $m = [regex]::Match((Get-Content -LiteralPath $acf.FullName -Raw), '"appid"\s+"(\d+)"')
            if ($m.Success) { return $m.Groups[1].Value }
        }
    } catch { }
    return '1617400'
}
