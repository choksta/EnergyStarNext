# EnergyStar Next 本地预检：编译 Debug → 逻辑自检 → 干跑决策 → 检查更新
# 用法：powershell -ExecutionPolicy Bypass -File scripts\preflight.ps1
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$proj = Join-Path $root 'EnergyStarNext.WinUI\EnergyStarNext.WinUI.csproj'

Write-Host '== build Debug =='
dotnet build $proj -c Debug -p:Platform=x64 --nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw 'build failed' }

$exe = Join-Path $root 'EnergyStarNext.WinUI\bin\x64\Debug\net10.0-windows10.0.19041.0\EnergyStarNext.exe'

Write-Host '== selftest =='
& $exe --selftest
if ($LASTEXITCODE -ne 0) { throw 'selftest failed' }

Write-Host '== dry-run (battery, once) =='
$tmp = [IO.Path]::GetTempFileName()
$p = Start-Process -FilePath $exe -ArgumentList '--dry-run','--once','--battery' -NoNewWindow -Wait -PassThru -RedirectStandardOutput $tmp
$count = @(Select-String -Path $tmp -Pattern '\[dry\] throttle').Count
Remove-Item $tmp -Force -ErrorAction SilentlyContinue
if ($p.ExitCode -ne 0) { throw 'dry-run failed' }
Write-Host "dry-run ok: $count candidate processes"

Write-Host '== check-update =='
& $exe --check-update
if ($LASTEXITCODE -ne 0) { throw 'check-update failed (network/GitHub?)' }

Write-Host 'preflight OK'
