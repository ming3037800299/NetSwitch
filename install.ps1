$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$bin = Join-Path $root 'bin'
$core = Join-Path $bin 'NetSwitchCore.exe'
$tray = Join-Path $bin 'NetSwitchTray.exe'

$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principalCheck = New-Object Security.Principal.WindowsPrincipal($identity)
if (-not $principalCheck.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Host 'Administrator rights are required to register the switch tasks.' -ForegroundColor Yellow
    Write-Host 'Right-click PowerShell -> "Run as administrator", then run install.ps1 again.' -ForegroundColor Yellow
    exit 1
}

if (-not (Test-Path $core) -or -not (Test-Path $tray)) {
    & (Join-Path $root 'build.ps1')
}

$cfg = Join-Path $bin 'config.ini'
if (-not (Test-Path $cfg)) {
    Copy-Item (Join-Path $root 'src\config.ini') $cfg
}

$user = "$env:USERDOMAIN\$env:USERNAME"
$taskPrincipal = New-ScheduledTaskPrincipal -UserId $user -LogonType Interactive -RunLevel Highest
$taskSettings = New-ScheduledTaskSettingsSet -AllowStartIfOnBatteries -DontStopIfGoingOnBatteries -MultipleInstances IgnoreNew -ExecutionTimeLimit (New-TimeSpan -Minutes 3)
foreach ($t in @('Toggle', 'WiFi', 'Ethernet')) {
    $action = New-ScheduledTaskAction -Execute $core -Argument ('-Target ' + $t)
    Register-ScheduledTask -TaskName ('NetSwitch_' + $t) -Action $action -Principal $taskPrincipal -Settings $taskSettings -Force | Out-Null
}

Set-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'NetSwitchTray' -Value ('"' + $tray + '"')

Get-Process NetSwitchTray -ErrorAction SilentlyContinue | Stop-Process -Force -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500
# Launch through WMI so the tray app is not tied to this PowerShell window's process tree.
$launch = Invoke-CimMethod -ClassName Win32_Process -MethodName Create -Arguments @{ CommandLine = ('"' + $tray + '"'); CurrentDirectory = $bin }
if ($null -eq $launch -or $launch.ReturnValue -ne 0) { Start-Process $tray }

Write-Host 'NetSwitch installed and started.' -ForegroundColor Green
Write-Host "Edit $cfg if your adapter names or Wi-Fi profile are different, then restart the tray app."
Write-Host 'The tray icon may appear in the "^" overflow area - drag it onto the taskbar to keep it visible.'
