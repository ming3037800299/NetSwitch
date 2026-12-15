$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) {
    throw '.NET Framework 4.x compiler (csc.exe) not found. Windows 10/11 normally ships with it.'
}
$src = Join-Path $root 'src'
$bin = Join-Path $root 'bin'
New-Item -ItemType Directory -Force -Path $bin | Out-Null

$core = Join-Path $bin 'NetSwitchCore.exe'
$tray = Join-Path $bin 'NetSwitchTray.exe'

& $csc -nologo -target:winexe -optimize+ -codepage:65001 "-out:$core" -r:System.dll (Join-Path $src 'NetSwitchCore.cs')
if ($LASTEXITCODE -ne 0) { throw 'Failed to build NetSwitchCore.exe' }

& $csc -nologo -target:winexe -optimize+ -codepage:65001 "-out:$tray" -r:System.dll -r:System.Windows.Forms.dll -r:System.Drawing.dll (Join-Path $src 'NetSwitchTray.cs')
if ($LASTEXITCODE -ne 0) { throw 'Failed to build NetSwitchTray.exe' }

$cfgDst = Join-Path $bin 'config.ini'
if (-not (Test-Path $cfgDst)) {
    Copy-Item (Join-Path $src 'config.ini') $cfgDst
}

Write-Host 'Build OK:' -ForegroundColor Green
Write-Host "  $core"
Write-Host "  $tray"
