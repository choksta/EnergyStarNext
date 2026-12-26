# EnergyStar Next 运行时自动补装（供安装程序调用）
# 用法：powershell -ExecutionPolicy Bypass -File runtime_bootstrap.ps1 -What all|winapp|dotnet
param([string]$What = 'all')
$ErrorActionPreference = 'Stop'
$ProgressPreference = 'SilentlyContinue'   # 去掉 Invoke-WebRequest 的进度条（会慢很多）

function Install-One([string]$url, [string]$fileName, [string]$arguments) {
    $dst = Join-Path $env:TEMP $fileName
    Write-Host ""
    Write-Host "==> 下载 $fileName ..."
    Invoke-WebRequest -Uri $url -OutFile $dst -UseBasicParsing
    Write-Host "==> 安装 $fileName ..."
    $p = Start-Process -FilePath $dst -ArgumentList $arguments -Wait -PassThru
    return $p.ExitCode
}

$fail = 0
if ($What -eq 'winapp' -or $What -eq 'all') {
    $c = Install-One 'https://aka.ms/windowsappsdk/2.7/latest/windowsappruntimeinstall-x64.exe' 'windowsappruntimeinstall-x64.exe' '--quiet'
    if ($c -ne 0) { $fail = 1; Write-Host "Windows App Runtime 安装失败，退出码 $c" }
}
if ($What -eq 'dotnet' -or $What -eq 'all') {
    $c = Install-One 'https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe' 'windowsdesktop-runtime-10-win-x64.exe' '/install /quiet /norestart'
    if ($c -ne 0) { $fail = 2; Write-Host ".NET 10 桌面运行时安装失败，退出码 $c" }
}
exit $fail
