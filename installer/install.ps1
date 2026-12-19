# Backstage Pass installer. Run via Install.bat (double-click).
#  - finds the game through Steam (or asks for the folder)
#  - installs BepInEx 6 IL2CPP if it isn't there (official build, SHA-256 checked)
#  - copies the plugins, replacing older versions
#  - finds your songs folder (or asks) and writes the config
# Nothing outside the game folder's BepInEx files is changed; the game's own files are never touched.
param(
    [string]$GameDir,
    [string]$SongsFolder,
    [switch]$Quiet          # no dialogs: fail instead of asking (for scripted installs)
)

$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$BepUrl  = 'https://builds.bepinex.dev/projects/bepinex_be/794/BepInEx-Unity.IL2CPP-win-x64-6.0.0-be.794%2B54792c7.zip'
$BepSha  = '0DB23E255F957D8C8E1EB5FA4C3A02487B14B9440EB2864ABF30E9EC76CA1F60'
$Here    = Split-Path -Parent $MyInvocation.MyCommand.Path
$Payload = Join-Path $Here 'plugins'
$CfgName = 'local.backstagepass.cfg'
. (Join-Path $Here 'common.ps1')

function Fail($m) { Say "`nERROR: $m" Red; exit 1 }

Add-Type -AssemblyName System.Windows.Forms | Out-Null
function Pick-Folder($title) {
    if ($Quiet) { return $null }
    $d = New-Object System.Windows.Forms.FolderBrowserDialog
    $d.Description = $title; $d.ShowNewFolderButton = $false
    if ($d.ShowDialog() -eq 'OK') { return $d.SelectedPath }
    return $null
}

function Find-Songs {
    $docs = [Environment]::GetFolderPath('MyDocuments')
    $cands = @(
        (Join-Path $docs 'Clone Hero\Songs'),
        (Join-Path $env:USERPROFILE 'Documents\Clone Hero\Songs'),
        $(if ($env:OneDrive) { Join-Path $env:OneDrive 'Documents\Clone Hero\Songs' }),
        (Join-Path $docs 'YARG\Songs')
    ) | Where-Object { $_ } | Select-Object -Unique
    foreach ($c in $cands) {
        if ((Test-Path $c) -and (Get-ChildItem $c -Recurse -Filter song.ini -ErrorAction SilentlyContinue | Select-Object -First 1)) { return $c }
    }
    return $null
}

Say "=== Backstage Pass installer ===`n" Cyan

# ---- game folder ----
if (-not $GameDir) { $GameDir = Find-Game $Here }
if (-not $GameDir) {
    Say 'Could not find the game through Steam. Please choose the game folder (the one with GameAssembly.dll in it).' Yellow
    $GameDir = Pick-Folder 'Choose the game folder (contains GameAssembly.dll)'
}
if (-not (Get-GameExe $GameDir)) { Fail "'$GameDir' doesn't look like the game folder (no Unity player .exe with GameAssembly.dll)." }
Say "Game folder: $GameDir"

# ---- game must be closed ----
while (Get-GameProcess $GameDir) {
    if ($Quiet) { Fail 'The game is running. Close it and run the installer again.' }
    Say 'The game is running. Close it, then press Enter to continue (or Ctrl+C to cancel).' Yellow
    [void](Read-Host)
}

# ---- payload check ----
if (-not (Test-Path (Join-Path $Payload 'BackstagePass\BackstagePass.dll'))) { Fail "Installer files are missing ($Payload). Extract the whole zip before running Install.bat." }

# ---- BepInEx ----
$bepCore = Join-Path $GameDir 'BepInEx\core\BepInEx.Unity.IL2CPP.dll'
if ((Test-Path $bepCore) -and (Test-Path (Join-Path $GameDir 'winhttp.dll'))) {
    Say 'BepInEx: already installed.'
} else {
    $local = Get-ChildItem $Here -Filter 'BepInEx-Unity.IL2CPP-win-x64-*.zip' -ErrorAction SilentlyContinue | Select-Object -First 1
    $zip = if ($local) { $local.FullName } else { Join-Path $env:TEMP 'BackstagePass-BepInEx.zip' }
    if (-not $local) {
        Say 'BepInEx: downloading (about 40 MB) from builds.bepinex.dev ...'
        try { Invoke-WebRequest -Uri $BepUrl -OutFile $zip -UseBasicParsing }
        catch { Fail "Download failed: $($_.Exception.Message)`nCheck your connection, or download the file yourself from`n$BepUrl`nand put it next to Install.bat." }
    }
    $sha = (Get-FileHash $zip -Algorithm SHA256).Hash
    if ($sha -ne $BepSha) { Fail "BepInEx download failed the integrity check (got $sha). Nothing was installed." }
    $tmp = Join-Path $env:TEMP ('BackstagePass-bep-' + [guid]::NewGuid().ToString('N'))
    Expand-Archive -Path $zip -DestinationPath $tmp -Force
    # copy without overwriting anything the user already has in BepInEx\config or plugins
    Get-ChildItem $tmp -Recurse -File | ForEach-Object {
        $rel = $_.FullName.Substring($tmp.Length + 1)
        $dst = Join-Path $GameDir $rel
        if ((Test-Path $dst) -and ($rel -like 'BepInEx\config\*')) { return }
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $dst) | Out-Null
        Copy-Item $_.FullName $dst -Force
    }
    Remove-Item $tmp -Recurse -Force
    if (-not $local) { Remove-Item $zip -Force -ErrorAction SilentlyContinue }
    Say 'BepInEx: installed (6.0.0-be.794).' Green
}

# ---- plugins ----
$plugins = Join-Path $GameDir 'BepInEx\plugins'
New-Item -ItemType Directory -Force -Path $plugins | Out-Null
foreach ($dir in Get-ChildItem $Payload -Directory) {
    $dst = Join-Path $plugins $dir.Name
    if (Test-Path $dst) { Remove-Item $dst -Recurse -Force }
    Copy-Item $dir.FullName $dst -Recurse -Force
    Get-ChildItem $dst -Recurse -File | Unblock-File
    Say "Installed plugin: $($dir.Name)" Green
}

# ---- config / songs folder ----
$cfgDir = Join-Path $GameDir 'BepInEx\config'
New-Item -ItemType Directory -Force -Path $cfgDir | Out-Null
$cfg = Join-Path $cfgDir $CfgName

$current = $null
if (Test-Path $cfg) {
    $line = Get-Content $cfg | Where-Object { $_ -match '^\s*SongsFolder\s*=' } | Select-Object -First 1
    if ($line) { $current = ($line -split '=', 2)[1].Trim() }
}
if ($SongsFolder) { $current = $null }
if ($current -and (Test-Path $current)) {
    $SongsFolder = $current
} else {
    if (-not $SongsFolder) { $SongsFolder = Find-Songs }
    if (-not $SongsFolder) {
        Say 'Could not find a songs folder automatically. Please choose the folder that contains your songs (folders with song.ini).' Yellow
        $SongsFolder = Pick-Folder 'Choose your songs folder (song.ini + notes.chart/notes.mid + audio, any depth)'
    }
    if (-not $SongsFolder) {
        $SongsFolder = Join-Path ([Environment]::GetFolderPath('MyDocuments')) 'Clone Hero\Songs'
        Say "No songs folder chosen; using $SongsFolder (change it later in BepInEx\config\$CfgName)." Yellow
    }
    if (Test-Path $cfg) {
        $text = Get-Content $cfg -Raw
        if ($text -match '(?m)^\s*SongsFolder\s*=') { $text = [regex]::Replace($text, '(?m)^\s*SongsFolder\s*=.*$', "SongsFolder = $SongsFolder") }
        else { $text = $text -replace '\[General\]', "[General]`r`n`r`nSongsFolder = $SongsFolder" }
        Set-Content -Path $cfg -Value $text -Encoding UTF8 -NoNewline
    } else {
        Set-Content -Path $cfg -Encoding UTF8 -Value @"
[General]

## Folder containing your songs (song.ini + notes.mid/notes.chart + audio). Scanned recursively.
# Setting type: String
SongsFolder = $SongsFolder

## Set to false to disable custom songs without uninstalling.
# Setting type: Boolean
# Default value: true
Enabled = true
"@
    }
}
$count = @(Get-ChildItem $SongsFolder -Recurse -Filter song.ini -ErrorAction SilentlyContinue).Count
Say "Songs folder: $SongsFolder ($count songs found)"

Say "`nDone! Start the game from Steam as usual." Green
Say 'The first start after installing BepInEx takes a minute or two longer (it prepares the game once).'
Say "Custom songs appear in the song list. To uninstall, run Uninstall.bat."
exit 0
