# EnergyStar Next 运行时检查（供安装程序调用）
# 退出码：0 = 都齐；1 = 缺 .NET 10 桌面运行时；2 = 缺 Windows App Runtime 2.7；3 = 两个都缺
$needDotnet = $true
$shared = Join-Path $env:ProgramFiles 'dotnet\shared\Microsoft.WindowsDesktop.App'
if (Test-Path $shared) {
    if (Get-ChildItem $shared -Directory -ErrorAction SilentlyContinue | Where-Object { $_.Name -match '^10\.' }) {
        $needDotnet = $false
    }
}

$needWinApp = $true
try {
    $pkg = Get-AppxPackage -Name 'Microsoft.WindowsAppRuntime.2' -ErrorAction Stop |
        Where-Object { [Version]$_.Version -ge [Version]'2.7.2.0' }
    if ($pkg) { $needWinApp = $false }
} catch { }

$code = 0
if ($needDotnet) { $code += 1 }
if ($needWinApp) { $code += 2 }
exit $code
