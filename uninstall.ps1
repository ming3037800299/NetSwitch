$ErrorActionPreference = 'SilentlyContinue'
foreach ($t in @('Toggle', 'WiFi', 'Ethernet')) {
    Unregister-ScheduledTask -TaskName ('NetSwitch_' + $t) -Confirm:$false
}
Get-Process NetSwitchTray -ErrorAction SilentlyContinue | Stop-Process -Force
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'NetSwitchTray'
Write-Host 'NetSwitch uninstalled. You can delete this folder now.'
