# EnergyStar Next 代码签名脚本（可选）：用 PFX 证书给 release\ 下的 Setup.exe 与 publish 产物签名。
# 用法：
#   powershell -ExecutionPolicy Bypass -File scripts\sign.ps1 -PfxPath C:\certs\esn.pfx -Password '***'
# 没给证书就直接跳过（不改任何文件）。
# 说明：
#   - 自签名证书只能在本机手动信任（certutil -addstore Root cert.cer），对 SmartScreen 信任度没有帮助；
#     要消除“未知发布者”需要买 OV/EV 代码签名证书或走 Microsoft Trusted Signing。
#   - 需要 signtool.exe（Windows SDK 自带；本机没装时脚本会给出提示并退出 1）。
param(
    [string]$PfxPath = '',
    [string]$Password = '',
    [string]$Timestamp = 'http://timestamp.digicert.com'
)
$ErrorActionPreference = 'Stop'
if (-not $PfxPath -or -not (Test-Path $PfxPath)) {
    Write-Host 'sign: 未提供有效 PFX 证书，跳过签名。'
    exit 0
}
$signtool = (Get-Command signtool.exe -ErrorAction SilentlyContinue).Source
if (-not $signtool) {
    $cand = Get-ChildItem 'C:\Program Files (x86)\Windows Kits\10\bin' -Recurse -Filter signtool.exe -ErrorAction SilentlyContinue |
        Where-Object { $_.FullName -match '\\x64\\' } | Select-Object -First 1
    if ($cand) { $signtool = $cand.FullName }
}
if (-not $signtool) {
    Write-Host 'sign: 找不到 signtool.exe（装 Windows SDK 后重试）'
    exit 1
}

$root = Split-Path $PSScriptRoot -Parent
$rel = Join-Path $root 'release'
$targets = @()
$targets += Get-ChildItem $rel -Filter 'EnergyStarNext-Setup-*.exe' -ErrorAction SilentlyContinue | ForEach-Object { $_.FullName }
$pubExe = Join-Path $root 'EnergyStarNext.WinUI\bin\x64\Release\net10.0-windows10.0.19041.0\publish\EnergyStarNext.exe'
if (Test-Path $pubExe) { $targets += $pubExe }
if ($targets.Count -eq 0) { Write-Host 'sign: 没有找到可签名的文件（先跑 scripts\release.ps1）'; exit 1 }

foreach ($t in $targets) {
    & $signtool sign /fd SHA256 /tr $Timestamp /td SHA256 /f $PfxPath /p $Password $t | Out-Host
    if ($LASTEXITCODE -ne 0) { Write-Host "sign: 失败 $t"; exit $LASTEXITCODE }
    Write-Host "sign: OK $t"
}
