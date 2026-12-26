# EnergyStar Next 安装脚本：复制到 %LOCALAPPDATA%\Programs\EnergyStarNext，建开始菜单/桌面快捷方式并写卸载信息。
# 用法：双击 install.cmd，或 powershell -ExecutionPolicy Bypass -File install.ps1 [-NoLaunch]
# Source 缺省：如果本脚本就在含 EnergyStarNext.exe 的目录里（release zip 解压后），直接用它；否则用 ..\EnergyStarNext.WinUI\dist。
param(
    [string]$Source = '',
    [string]$Target = (Join-Path $env:LOCALAPPDATA 'Programs\EnergyStar Next'),
    [switch]$NoLaunch
)
$ErrorActionPreference = 'Stop'
if (-not $Source) {
    if (Test-Path (Join-Path $PSScriptRoot 'EnergyStarNext.exe')) { $Source = $PSScriptRoot }
    else { $Source = Join-Path $PSScriptRoot '..\EnergyStarNext.WinUI\dist' }
}
if (-not (Test-Path (Join-Path $Source 'EnergyStarNext.exe'))) { throw "找不到 $Source\EnergyStarNext.exe，请确认目录完整" }
$Source = (Resolve-Path $Source).Path

Get-Process EnergyStarNext -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Target*" } | ForEach-Object { $_.CloseMainWindow() | Out-Null }
Start-Sleep -Milliseconds 1200

New-Item -ItemType Directory -Force -Path $Target | Out-Null
robocopy $Source $Target /MIR /NFL /NDL /NJH /NJS /NP | Out-Null
if ($LASTEXITCODE -ge 8) { throw "复制文件失败（robocopy 退出码 $LASTEXITCODE）" }

$exe = Join-Path $Target 'EnergyStarNext.exe'
$ver = (Get-Item $exe).VersionInfo.ProductVersion
if (-not $ver) { $ver = (Get-Item $exe).VersionInfo.FileVersion }
if (-not $ver) { $ver = '0.0.0' }

$ws = New-Object -ComObject WScript.Shell
foreach ($dir in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    $lnk = $ws.CreateShortcut((Join-Path $dir 'EnergyStar Next.lnk'))
    $lnk.TargetPath = $exe
    $lnk.WorkingDirectory = $Target
    $lnk.IconLocation = (Join-Path $Target 'Assets\app.ico')
    $lnk.Description = 'EnergyStar Next - 离电续航优化'
    $lnk.Save()
}

$uninst = Join-Path $Target 'uninstall.ps1'
$uninstSrc = Join-Path $PSScriptRoot 'uninstall.ps1'
if (Test-Path $uninstSrc) { Copy-Item $uninstSrc $uninst -Force }
else {
    # 从 dist 目录安装且脚本不在旁边：写一个最小的卸载入口
    @'
param([string]$Target = (Join-Path $env:LOCALAPPDATA 'Programs\EnergyStar Next'))
Get-Process EnergyStarNext -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$Target*" } | Stop-Process -Force
foreach ($dir in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    $lnk = Join-Path $dir 'EnergyStar Next.lnk'
    if (Test-Path $lnk) { Remove-Item $lnk -Force }
}
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\EnergyStarNext' -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name 'EnergyStarNext' -ErrorAction SilentlyContinue
Start-Sleep -Milliseconds 500
if (Test-Path $Target) { Remove-Item $Target -Recurse -Force }
'@ | Set-Content -Path $uninst -Encoding UTF8
}

$key = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\EnergyStarNext'
New-Item -Path $key -Force | Out-Null
Set-ItemProperty $key DisplayName 'EnergyStar Next'
Set-ItemProperty $key DisplayVersion $ver
Set-ItemProperty $key InstallLocation $Target
Set-ItemProperty $key DisplayIcon $exe
Set-ItemProperty $key UninstallString "powershell.exe -NoProfile -ExecutionPolicy Bypass -File `"$uninst`""
Set-ItemProperty $key NoModify 1 -Type DWord
Set-ItemProperty $key NoRepair 1 -Type DWord

Write-Host "已安装 EnergyStar Next v$ver 到 $Target（开始菜单与桌面已建快捷方式，可在“设置 > 应用”里卸载）"
if (-not $NoLaunch) { Start-Process $exe }
