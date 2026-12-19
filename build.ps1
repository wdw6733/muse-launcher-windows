# Windows 正式包构建。不自动执行 git 提交、推送或发布。
param([switch]$RunWindowsSmoke)
$ErrorActionPreference = "Stop"
Push-Location $PSScriptRoot
try {
    $version = (Select-String -Path "src/MuseLauncher/MuseLauncher.csproj" -Pattern '<InformationalVersion>([^<]+)</InformationalVersion>').Matches[0].Groups[1].Value
    $outDir = "publish/release-win-x64"
    $zip = "publish/MuseLauncher-win-x64-v$version.zip"
    Write-Host "== Core + loopback 协议回归 ==" -ForegroundColor Cyan
    dotnet test tests/MuseLauncher.Core.Tests -c Release
    if ($LASTEXITCODE -ne 0) { throw "回归测试失败，停止打包" }
    Write-Host "== 编译 Windows WebView2 冒烟入口 ==" -ForegroundColor Cyan
    dotnet build tests/MuseLauncher.WindowsSmoke -c Release
    if ($LASTEXITCODE -ne 0) { throw "Windows 冒烟入口编译失败" }
    if ($RunWindowsSmoke) {
        dotnet run --project tests/MuseLauncher.WindowsSmoke -c Release --no-build
        if ($LASTEXITCODE -ne 0) { throw "Windows 冒烟测试失败，停止打包" }
    } else {
        Write-Warning "未运行 Windows WebView2 冒烟测试"
    }
    Write-Host "== 正式包 ==" -ForegroundColor Cyan
    dotnet publish src/MuseLauncher -c Release -r win-x64 --self-contained true -o $outDir
    if ($LASTEXITCODE -ne 0) { throw "发布构建失败" }
    $product = ([string](Get-Item (Join-Path $outDir "MuseLauncher.exe")).VersionInfo.ProductVersion).Split('+')[0].Trim()
    if ($product -ne $version) {
        throw "版本不同步：包内自报 $product，csproj 是 $version。客户端会永远提示同一个旧版本，先修 csproj 四个字段"
    }
    if (Test-Path $zip) { throw "发布包已存在，请另存或确认后手动移除：$zip" }
    Compress-Archive -Path (Join-Path $outDir "*") -DestinationPath $zip
    if (-not (Test-Path (Join-Path $outDir "MuseLauncher.exe"))) { throw "发布目录缺少 MuseLauncher.exe" }
    Write-Host "完成：$zip" -ForegroundColor Green
    Write-Host ""
    Write-Host "== 发版（二选一） ==" -ForegroundColor Cyan
    Write-Host "  1) 客户端「检查更新」自动拉取：上传到 GitHub Release，tagname 必须 v$version，资产名保持 $(Split-Path $zip -Leaf)"
    Write-Host "     gh release create v$version `"$zip`" --title `"v$version`" --notes-file release-notes.md"
    Write-Host "  2) 只发本地：直接把 zip 给人，客户端「全局设置 -> 本地安装包」选它即可"
} finally {
    Pop-Location
}
