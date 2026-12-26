# EnergyStar Next 卸载脚本：结束实例、删快捷方式与卸载信息、删安装目录（配置与日志保留）。
param([string]$Target = (Join-Path $env:LOCALAPPDATA 'Programs\EnergyStar Next'))
$ErrorActionPreference = 'SilentlyContinue'

Get-Process EnergyStarNext | Where-Object { $_.Path -like "$Target*" } | ForEach-Object { $_.CloseMainWindow() | Out-Null }
Start-Sleep -Milliseconds 600
Get-Process EnergyStarNext | Where-Object { $_.Path -like "$Target*" } | Stop-Process -Force
Start-Sleep -Milliseconds 400

foreach ($dir in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    $lnk = Join-Path $dir 'EnergyStar Next.lnk'
    if (Test-Path $lnk) { Remove-Item $lnk -Force }
}
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\EnergyStarNext' -Recurse -Force
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'EnergyStarNext' -Force

if (Test-Path $Target) { Remove-Item $Target -Recurse -Force }
Write-Host '已卸载 EnergyStar Next（配置与日志保留在 %APPDATA%\EnergyStarNext 与 %LOCALAPPDATA%\EnergyStarNext）'
