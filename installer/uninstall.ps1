# Backstage Pass uninstaller. Run via Uninstall.bat.
# Removes the Backstage Pass plugins. Optionally removes BepInEx entirely (only if no other mods are installed).
# Your songs and the game's own files are never touched.
param([string]$GameDir, [switch]$RemoveBepInEx, [switch]$Quiet)

$ErrorActionPreference = 'Stop'
$Here = Split-Path -Parent $MyInvocation.MyCommand.Path
. (Join-Path $Here 'common.ps1')

if (-not $GameDir) { $GameDir = Find-Game $Here }
if (-not (Get-GameExe $GameDir)) { Say 'Game folder not found. Run: Uninstall.bat -GameDir "<game folder>"' Red; exit 1 }
if (Get-GameProcess $GameDir) { Say 'Close the game first, then run Uninstall.bat again.' Red; exit 1 }

$plugins = Join-Path $GameDir 'BepInEx\plugins'
$ours = 'BackstagePass', 'BackstagePass.VenueBuilder', 'BackstagePass.ChartEditor'
foreach ($n in $ours) { $p = Join-Path $plugins $n; if (Test-Path $p) { Remove-Item $p -Recurse -Force; Say "Removed plugins\$n" Green } }

$others = @(Get-ChildItem $plugins -Recurse -Filter *.dll -ErrorAction SilentlyContinue)
if (-not $RemoveBepInEx -and -not $Quiet -and $others.Count -eq 0) {
    $a = Read-Host 'Also remove BepInEx (the mod loader) completely? No other mods are installed. [y/N]'
    $RemoveBepInEx = $a -match '^[yY]'
}
if ($RemoveBepInEx) {
    if ($others.Count -gt 0) { Say "Other mods are installed in BepInEx\plugins, so BepInEx was left in place." Yellow }
    else {
        foreach ($n in 'BepInEx', 'dotnet', 'winhttp.dll', 'doorstop_config.ini', '.doorstop_version', 'changelog.txt') {
            $p = Join-Path $GameDir $n; if (Test-Path $p) { Remove-Item $p -Recurse -Force }
        }
        Say 'Removed BepInEx. The game is back to stock.' Green
    }
}
Say "`nUninstalled. Your songs were not touched." Green
exit 0
