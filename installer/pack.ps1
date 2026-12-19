# Builds the plugins and makes the release zip in dist\.  Usage: powershell -File installer\pack.ps1 [-Version 0.2.0]
param([string]$Version = '0.2.0')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent (Split-Path -Parent $MyInvocation.MyCommand.Path)
$dotnet = if (Get-Command dotnet -ErrorAction SilentlyContinue) { 'dotnet' } else { Join-Path $env:LOCALAPPDATA 'Microsoft\dotnet\dotnet.exe' }

$stage = Join-Path $root "dist\BackstagePass-$Version"
if (Test-Path $stage) { Remove-Item $stage -Recurse -Force }
$files = Join-Path $stage 'files'
New-Item -ItemType Directory -Force -Path (Join-Path $files 'plugins') | Out-Null

function Add-Plugin($proj, $name) {
    $out = Join-Path $env:TEMP "bp-pack-$name"
    & $dotnet build $proj -c Release -o $out --nologo -v q | Out-Host
    if ($LASTEXITCODE) { throw "build failed: $proj" }
    $dst = Join-Path $files "plugins\$name"
    New-Item -ItemType Directory -Force -Path $dst | Out-Null
    Copy-Item (Join-Path $out "$name.dll") $dst
    Remove-Item $out -Recurse -Force
}
Add-Plugin (Join-Path $root 'src\BackstagePass.csproj') 'BackstagePass'
# Companion tools are packed when their repos sit next to this one.
$vb = Join-Path (Split-Path -Parent $root) 'BackstagePassVenueBuilder\src\BackstagePass.VenueBuilder.csproj'
if (Test-Path $vb) { Add-Plugin $vb 'BackstagePass.VenueBuilder' }
$ce = Get-ChildItem (Join-Path (Split-Path -Parent $root) 'BackstagePassChartEditor\src') -Filter *.csproj -ErrorAction SilentlyContinue | Select-Object -First 1
if ($ce) { Add-Plugin $ce.FullName 'BackstagePass.ChartEditor' }

Copy-Item (Join-Path $root 'installer\install.ps1'), (Join-Path $root 'installer\uninstall.ps1'), (Join-Path $root 'installer\common.ps1') $files
Copy-Item (Join-Path $root 'installer\Install.bat'), (Join-Path $root 'installer\Uninstall.bat') $stage
@"
Backstage Pass $Version

1. Close the game.
2. Double-click Install.bat.
3. Start the game from Steam. Your songs appear in the song list.

Uninstall: double-click Uninstall.bat. Your songs are never touched.
Settings: <game folder>\BepInEx\config\local.backstagepass.cfg
"@ | Set-Content (Join-Path $stage 'README.txt') -Encoding UTF8

$zip = Join-Path $root "dist\BackstagePass-$Version.zip"
if (Test-Path $zip) { Remove-Item $zip }
Compress-Archive -Path $stage -DestinationPath $zip
Write-Host "Packed $zip" -ForegroundColor Green
Get-ChildItem $stage -Recurse -File | ForEach-Object { '  ' + $_.FullName.Substring($stage.Length + 1) }
