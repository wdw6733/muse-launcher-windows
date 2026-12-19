# 生成增量更新包（真差分：逐文件 SHA256 比对，只装变化的文件 + 删除清单）
#
# 用法（CI 里由 windows.yml 调用，也可本地手动跑）：
#   ./scripts/make-patch.ps1 -CurrentDir publish/release-win-x64 -TargetVersion 1.3.1 `
#                            -PreviousDir prev/expanded -PreviousVersion 1.3.0 `
#                            -OutFile publish/MuseLauncher-win-x64-patch-from-1.3.0-to-1.3.1.zip
#
# 产物：zip（变化文件相对路径 + patch-manifest.json）
#   客户端按清单里的 base_version 判断是否可用，覆盖后删除 deleted 里列出的旧文件。

param(
    [Parameter(Mandatory = $true)][string]$CurrentDir,
    [Parameter(Mandatory = $true)][string]$TargetVersion,
    [string]$PreviousDir = "",
    [string]$PreviousVersion = "",
    [string]$OutFile = ""
)

$ErrorActionPreference = "Stop"
$CurrentDir = (Resolve-Path -LiteralPath $CurrentDir).Path.TrimEnd('\', '/')
if (-not (Test-Path -LiteralPath (Join-Path $CurrentDir "MuseLauncher.exe"))) {
    throw "当前目录缺少 MuseLauncher.exe：$CurrentDir"
}

function Get-FileTable([string]$root) {
    $table = @{}
    foreach ($file in Get-ChildItem -LiteralPath $root -Recurse -File) {
        $rel = $file.FullName.Substring($root.Length).TrimStart('\', '/').Replace('\', '/')
        $table[$rel] = [pscustomobject]@{
            path   = $rel
            size   = $file.Length
            sha256 = (Get-FileHash -LiteralPath $file.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
        }
    }
    return $table
}

$current = Get-FileTable $CurrentDir
$previous = @{}
$hasPrevious = $false
if ($PreviousVersion -and $PreviousDir -and (Test-Path -LiteralPath $PreviousDir)) {
    $previous = Get-FileTable ((Resolve-Path -LiteralPath $PreviousDir).Path.TrimEnd('\', '/'))
    $hasPrevious = $true
}
$isFull = -not $hasPrevious

$changed = @()
$unchanged = 0
foreach ($rel in $current.Keys) {
    if ($hasPrevious -and $previous.ContainsKey($rel) -and $previous[$rel].sha256 -eq $current[$rel].sha256) {
        $unchanged++
        continue
    }
    $changed += $current[$rel]
}

$deleted = @()
if ($hasPrevious) {
    foreach ($rel in $previous.Keys) {
        if (-not $current.ContainsKey($rel)) { $deleted += $rel }
    }
}

if (-not $isFull -and $changed.Count -eq 0 -and $deleted.Count -eq 0) {
    throw "与 $PreviousVersion 相比没有任何变化，检查版本号是否忘了 bump"
}

# ---- 组装 manifest（手写 JSON，避开 ConvertTo-Json 单元素数组退化） ----
$fileJson = ($changed | Sort-Object path | ForEach-Object {
        '{"path":"' + $_.path + '","size":' + $_.size + ',"sha256":"' + $_.sha256 + '"}'
    }) -join ','
$deletedJson = ($deleted | Sort-Object | ForEach-Object { '"' + $_ + '"' }) -join ','
$baseJson = if ($isFull) { 'null' } else { '"' + $PreviousVersion + '"' }
$fullJson = if ($isFull) { 'true' } else { 'false' }
$manifest = '{"target_version":"' + $TargetVersion + '","base_version":' + $baseJson +
            ',"full":' + $fullJson + ',"deleted":[' + $deletedJson + '],"files":[' + $fileJson + ']}'

$stage = Join-Path ([System.IO.Path]::GetTempPath()) ("muse-patch-" + [guid]::NewGuid().ToString('N'))
New-Item -ItemType Directory -Path $stage -Force | Out-Null
try {
    foreach ($entry in $changed) {
        $dest = Join-Path $stage $entry.path
        $destDir = Split-Path -Parent $dest
        if (-not (Test-Path -LiteralPath $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }
        Copy-Item -LiteralPath (Join-Path $CurrentDir $entry.path) -Destination $dest -Force
    }
    $manifest | Set-Content -LiteralPath (Join-Path $stage "patch-manifest.json") -Encoding utf8 -NoNewline

    if (-not $OutFile) {
        $OutFile = if ($isFull) {
            "MuseLauncher-win-x64-patch.zip"
        } else {
            "MuseLauncher-win-x64-patch-from-$PreviousVersion-to-$TargetVersion.zip"
        }
    }
    if (Test-Path -LiteralPath $OutFile) { Remove-Item -LiteralPath $OutFile -Force }
    Compress-Archive -Path (Join-Path $stage '*') -DestinationPath $OutFile -CompressionLevel Optimal

    $outInfo = Get-Item -LiteralPath $OutFile
    $total = ($current.Values | Measure-Object -Property size -Sum).Sum
    Write-Host ("增量包：{0}" -f $outInfo.Name)
    Write-Host ("  target={0} base={1} full={2}" -f $TargetVersion, ($(if ($isFull) { "-" } else { $PreviousVersion })), $isFull)
    Write-Host ("  变化 {0} 个文件 / 未变 {1} 个 / 删除 {2} 个" -f $changed.Count, $unchanged, $deleted.Count)
    Write-Host ("  压缩后 {0:N0} KB（全量解压后 {1:N0} KB）" -f ($outInfo.Length / 1KB), ($total / 1KB))
    Write-Output $outInfo.FullName
}
finally {
    if (Test-Path -LiteralPath $stage) { Remove-Item -LiteralPath $stage -Recurse -Force }
}