# Shared helpers for install.ps1 / uninstall.ps1.
$AppId = 4452700   # Steam app id of the supported game

function Say($m, $c = 'Gray') { Write-Host $m -ForegroundColor $c }

# The game's executable: the Unity player .exe that has a matching <name>_Data folder.
function Get-GameExe($dir) {
    if (-not $dir -or -not (Test-Path $dir)) { return $null }
    Get-ChildItem $dir -Filter *.exe -ErrorAction SilentlyContinue |
        Where-Object { (Test-Path (Join-Path $dir ($_.BaseName + '_Data'))) -and (Test-Path (Join-Path $dir 'GameAssembly.dll')) } |
        Select-Object -First 1
}

function Find-Game($startDir) {
    # 1. installer unzipped inside the game folder
    $p = $startDir
    for ($i = 0; $i -lt 4 -and $p; $i++) { if (Get-GameExe $p) { return $p }; $p = Split-Path -Parent $p }
    # 2. Steam libraries -> appmanifest_<AppId>.acf -> installdir
    $roots = @()
    foreach ($k in 'HKCU:\Software\Valve\Steam', 'HKLM:\SOFTWARE\WOW6432Node\Valve\Steam', 'HKLM:\SOFTWARE\Valve\Steam') {
        $v = Get-ItemProperty $k -ErrorAction SilentlyContinue
        if ($v.SteamPath) { $roots += $v.SteamPath }
        if ($v.InstallPath) { $roots += $v.InstallPath }
    }
    $libs = @()
    foreach ($r in $roots) {
        $libs += $r
        $vdf = Join-Path $r 'steamapps\libraryfolders.vdf'
        if (Test-Path $vdf) {
            foreach ($m in [regex]::Matches((Get-Content $vdf -Raw), '"path"\s+"([^"]+)"')) { $libs += ($m.Groups[1].Value -replace '\\\\', '\') }
        }
    }
    foreach ($lib in ($libs | ForEach-Object { $_ -replace '/', '\' } | Select-Object -Unique)) {
        $acf = Join-Path $lib "steamapps\appmanifest_$AppId.acf"
        if (-not (Test-Path $acf)) { continue }
        $m = [regex]::Match((Get-Content $acf -Raw), '"installdir"\s+"([^"]+)"')
        if (-not $m.Success) { continue }
        $p = Join-Path $lib ("steamapps\common\" + $m.Groups[1].Value)
        if (Get-GameExe $p) { return $p }
    }
    return $null
}

# Processes started from the game folder (the game itself).
function Get-GameProcess($dir) {
    $full = (Resolve-Path $dir).Path.TrimEnd('\') + '\'
    Get-Process -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith($full, [StringComparison]::OrdinalIgnoreCase) }
}
