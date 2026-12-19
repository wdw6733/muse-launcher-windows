# 一条命令发版：推源码 → 等 Actions 打包 → 确认 Release 资产。
#
# 用法（Windows，PowerShell）：
#   powershell -ExecutionPolicy Bypass -File scripts\release-push.ps1
#     → 用本机 git 已有凭据推送（Windows 凭据管理器 / gh auth 都可），Actions 与 Release 匿名轮询
#
#   $env:GITHUB_TOKEN = "ghp_xxx"; powershell -ExecutionPolicy Bypass -File scripts\release-push.ps1
#     → 用 token 推送并带认证轮询
#
# 用 token 时需要哪些权限（二选一）：
#   classic PAT        : repo + workflow
#   fine-grained PAT   : Contents=Read and write, Workflows=Read and write, Actions=Read
# 其中 Workflows 权限是必须的——这次提交改了 .github/workflows/windows.yml。
#
# 脚本不会把 token 写进 git config / remote；push 用一次性 URL，进程结束就没了。

param(
    [string]$Token = $env:GITHUB_TOKEN,
    [string]$Owner = "wdw6733",
    [string]$Repo = "muse-launcher-windows",
    [string]$Branch = "main",
    [int]$TimeoutMinutes = 25,
    [switch]$NoPush
)

$ErrorActionPreference = "Stop"

$root = Split-Path -Parent $PSScriptRoot
Push-Location $root
try {
    $csproj = Get-Content "src/MuseLauncher/MuseLauncher.csproj" -Raw
    if ($csproj -notmatch '<InformationalVersion>([^<]+)</InformationalVersion>') { throw 'csproj 缺少 InformationalVersion' }
    $version = $Matches[1]
    $tag = "v$version"
    Write-Host "目标版本：$tag" -ForegroundColor Cyan

    if (-not $NoPush) {
        $status = git status --porcelain
        if ($status) { throw "工作区还有未提交改动，先 git add/commit：`n$status" }
        $head = (git rev-parse --short HEAD).Trim()
        Write-Host "推送 HEAD $head 到 $Branch …"
        if ($Token) {
            $authUrl = "https://x-access-token:$Token@github.com/$Owner/$Repo.git"
            git push $authUrl "HEAD:refs/heads/$Branch"
        } else {
            git push origin "HEAD:refs/heads/$Branch"
        }
        if ($LASTEXITCODE -ne 0) { throw "push 失败（检查 token 权限是否包含 Workflows: write）" }
        Write-Host "推送完成" -ForegroundColor Green
    }

    $headers = @{ Accept = "application/vnd.github+json"; "User-Agent" = "muse-release-push" }
    if ($Token) { $headers.Authorization = "Bearer $Token" }
    $deadline = (Get-Date).AddMinutes($TimeoutMinutes)
    $runId = $null
    $firstPoll = $true

    while ((Get-Date) -lt $deadline) {
        try {
            $runs = Invoke-RestMethod -Headers $headers -Uri "https://api.github.com/repos/$Owner/$Repo/actions/runs?per_page=5&branch=$Branch"
        } catch {
            Write-Host "查询 Actions 失败：$($_.Exception.Message)" -ForegroundColor Yellow
            Start-Sleep -Seconds 10
            continue
        }
        $run = $runs.workflow_runs | Select-Object -First 1
        if (-not $run) { Start-Sleep -Seconds 8; continue }
        if ($firstPoll -and -not $NoPush -and $run.head_sha -ne (git rev-parse HEAD).Trim()) {
            Start-Sleep -Seconds 8; continue
        }
        $firstPoll = $false
        $runId = $run.id
        Write-Host ("Actions #{0} {1}/{2}" -f $run.run_number, $run.status, $run.conclusion)
        if ($run.status -eq "completed") {
            if ($run.conclusion -ne "success") {
                Write-Host "构建失败，打开日志查看：" -ForegroundColor Red
                Write-Host "  $($run.html_url)"
                exit 1
            }
            break
        }
        Start-Sleep -Seconds 10
    }

    Write-Host "构建成功，等待 Release 资产…" -ForegroundColor Cyan
    for ($i = 0; $i -lt 30; $i++) {
        try {
            $release = Invoke-RestMethod -Headers $headers -Uri "https://api.github.com/repos/$Owner/$Repo/releases/tags/$tag"
            $assets = @($release.assets)
            if ($assets.Count -gt 0) {
                Write-Host ""
                Write-Host "Release $tag 已发布：" -ForegroundColor Green
                foreach ($asset in $assets) {
                    Write-Host ("  {0,-52} {1,8:N1} MB" -f $asset.name, ($asset.size / 1MB))
                }
                Write-Host ""
                Write-Host "客户端现在点「检查更新」即可看到 $version（增量包base对不上时自动下全量）。" -ForegroundColor Green
                Write-Host "发布页：$($release.html_url)"
                exit 0
            }
        } catch {
            # release 还没出现，继续等
        }
        Start-Sleep -Seconds 6
    }
    Write-Host "构建完成但没查到 Release 资产，去 Actions/Releases 页面手动确认。" -ForegroundColor Yellow
    if ($runId) { Write-Host "  https://github.com/$Owner/$Repo/actions/runs/$runId" }
    exit 2
}
finally {
    Pop-Location
}