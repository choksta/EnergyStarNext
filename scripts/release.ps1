# EnergyStar Next 发布脚本：publish -> selftest -> 同步 dist（附带安装脚本）-> 打 zip + SHA256。全部产物在 release\。
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$proj = Join-Path $root 'EnergyStarNext.WinUI\EnergyStarNext.WinUI.csproj'
[xml]$projXml = Get-Content $proj -Raw
$ver = @($projXml.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ }) | Select-Object -First 1
if (-not $ver) { $ver = '0.0.0' }
Write-Host "== publish EnergyStar Next v$ver =="

$dist = Join-Path $root 'EnergyStarNext.WinUI\dist'
Get-Process EnergyStarNext -ErrorAction SilentlyContinue | Where-Object { $_.Path -like "$dist*" -or $_.Path -like '*\Programs\EnergyStar*' } | ForEach-Object { throw "请先退出正在运行的 EnergyStar Next（含已安装副本）再发布" }
if (Test-Path $dist) { Remove-Item $dist -Recurse -Force }
dotnet publish $proj -c Release -p:Platform=x64 --nologo | Out-Host
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
$pub = Join-Path $root 'EnergyStarNext.WinUI\bin\x64\Release\net10.0-windows10.0.19041.0\publish'
Copy-Item $pub $dist -Recurse

# 自检（发布产物里直接跑）
& (Join-Path $dist 'EnergyStarNext.exe') --selftest
if ($LASTEXITCODE -ne 0) { throw "selftest failed" }

# 把安装/卸载脚本一起放进 dist，zip 解压即可双击 install.cmd 安装
foreach ($f in 'install.ps1', 'uninstall.ps1', 'install.cmd') { Copy-Item (Join-Path $PSScriptRoot $f) $dist -Force }

$rel = Join-Path $root 'release'
New-Item -ItemType Directory -Force -Path $rel | Out-Null
$zip = Join-Path $rel "EnergyStarNext-v$ver-win-x64.zip"
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $dist '*') -DestinationPath $zip -CompressionLevel Optimal
$hash = (Get-FileHash $zip -Algorithm SHA256).Hash
Set-Content -Path ($zip + '.sha256') -Value "$hash  $(Split-Path $zip -Leaf)" -Encoding ascii

$size = [math]::Round((Get-Item $zip).Length / 1MB, 1)
Write-Host "OK  $zip  ($size MB)"
Write-Host "SHA256  $hash"

# Inno Setup 安装程序：把 .iss 里的版本号同步成 csproj 的版本再编译（ISCC 不存在则跳过）
$iss = Join-Path $root 'installer\EnergyStarNext.iss'
if (Test-Path $iss) {
    (Get-Content $iss -Raw -Encoding UTF8) -replace '#define MyAppVersion "[^"]*"', "#define MyAppVersion ""$ver""" | Set-Content -Path $iss -Encoding UTF8 -NoNewline
    $iscc = Join-Path $env:LOCALAPPDATA 'Programs\Inno Setup 6\ISCC.exe'
    if (Test-Path $iscc) {
        & $iscc $iss | Out-Null
        if ($LASTEXITCODE -eq 0) {
            $setupPath = Join-Path $rel "EnergyStarNext-Setup-$ver.exe"
            $setupHash = (Get-FileHash $setupPath -Algorithm SHA256).Hash
            Set-Content -Path ($setupPath + '.sha256') -Value "$setupHash  $(Split-Path $setupPath -Leaf)" -Encoding ascii
            Write-Host "OK  $setupPath"
            Write-Host "SHA256  $setupHash"
        } else { Write-Host "WARN: ISCC failed ($LASTEXITCODE)" }
    } else { Write-Host "skip Inno Setup: ISCC.exe not found" }
}
