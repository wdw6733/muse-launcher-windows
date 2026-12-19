# 一次性本地升级：把发版 zip 覆盖到当前安装目录并重启。
#
# 给「客户端还没有『本地安装包』按钮」的旧版本用；1.3.0 起直接用界面里的入口即可。
#
# 用法（在 Windows 上，PowerShell 窗口里）：
#   powershell -ExecutionPolicy Bypass -File scripts\apply-local-package.ps1 -Package .\MuseLauncher-win-x64-v1.3.0.zip
#
# 会自动：找到正在运行的 MuseLauncher → 关闭 → 备份旧 exe 为 .bak → 解压覆盖 → 启动新版。
# 账号、设置、Orchestration（令牌/密钥/账本）都在 %APPDATA%，不受影响。

param(
    [Parameter(Mandatory = $true)][string]$Package,
    [string]$InstallDir = "",
    [switch]$NoLaunch
)

$ErrorActionPreference = "Stop"

$pkg = (Resolve-Path -LiteralPath $Package).Path
if (-not $pkg.EndsWith(".zip", [StringComparison]::OrdinalIgnoreCase)) {
    throw "只接受 .zip 发布包：$pkg"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem
$archive = [System.IO.Compression.ZipFile]::OpenRead($pkg)
try {
    $entry = $archive.Entries | Where-Object {
        $_.FullName -eq "MuseLauncher.exe" -or $_.Name -eq "MuseLauncher.exe"
    } | Select-Object -First 1
} finally {
    $archive.Dispose()
}
if (-not $entry) { throw "这个 zip 里没有 MuseLauncher.exe，不是发布包：$pkg" }
if ($entry.FullName -ne "MuseLauncher.exe") {
    Write-Host "提示：包的 exe 在子目录 $($entry.FullName)，将按原目录结构展开" -ForegroundColor Yellow
}

if (-not $InstallDir) {
    $running = Get-Process -Name MuseLauncher -ErrorAction SilentlyContinue |
        Where-Object { $_.Path } | Select-Object -First 1
    if ($running) { $InstallDir = Split-Path -Parent $running.Path }
}
if (-not $InstallDir) { $InstallDir = $PSScriptRoot }
if (-not (Test-Path -LiteralPath (Join-Path $InstallDir "MuseLauncher.exe"))) {
    throw "找不到安装目录（$InstallDir 下没有 MuseLauncher.exe）。用 -InstallDir 指定程序所在文件夹。"
}
$InstallDir = (Resolve-Path -LiteralPath $InstallDir).Path

Write-Host "安装目录：$InstallDir"

# 1) 关闭正在运行的实例（等不及就强杀）
$procs = Get-Process -Name MuseLauncher -ErrorAction SilentlyContinue
foreach ($proc in $procs) {
    Write-Host "关闭进程 $($proc.Id)…"
    try {
        if (-not $proc.CloseMainWindow()) { $proc.Kill() }
        if (-not $proc.WaitForExit(15000)) { $proc.Kill(); $proc.WaitForExit(5000) | Out-Null }
    } catch {
        Write-Host "进程 $($proc.Id) 已退出或无法关闭：$($_.Exception.Message)" -ForegroundColor Yellow
    }
}
Start-Sleep -Milliseconds 500

# 2) 备份旧 exe
$targetExe = Join-Path $InstallDir "MuseLauncher.exe"
$backupExe = $targetExe + ".bak"
Copy-Item -LiteralPath $targetExe -Destination $backupExe -Force
Write-Host "已备份：$backupExe"

# 3) 覆盖
try {
    Expand-Archive -LiteralPath $pkg -DestinationPath $InstallDir -Force
} catch {
    Write-Host "覆盖失败，正在回滚…" -ForegroundColor Red
    Copy-Item -LiteralPath $backupExe -Destination $targetExe -Force
    throw
}

# 4) 校验自报版本
$info = (Get-Item -LiteralPath $targetExe).VersionInfo
Write-Host ("安装完成：ProductVersion={0} FileVersion={1}" -f $info.ProductVersion, $info.FileVersion) -ForegroundColor Green

if (-not $NoLaunch) {
    Start-Process -FilePath $targetExe -WorkingDirectory $InstallDir
    Write-Host "已启动新版。" -ForegroundColor Green
}