using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 一键更新落地：把下载好的 Release 资产（zip 发布包或单 exe）部署到当前安装目录并自动重启。
/// 账号与设置在 %AppData%\MuseLauncher、浏览器档案在 %LocalAppData%\MuseLauncher，
/// 都不在安装目录内，覆盖程序文件不会触碰用户数据。
/// 更新脚本独立于主进程运行：等主进程退出 → 备份旧 exe 为 .bak → 覆盖程序文件（exe 最后写）
/// → 启动新版；覆盖失败则用 .bak 恢复旧 exe 并启动旧版。
/// </summary>
public static class UpdateApplier
{
    /// <summary>更新暂存目录（%TEMP%\MuseLauncherUpdate），下载与解压都在这里进行。</summary>
    public static string StagingDirectory => Path.Combine(Path.GetTempPath(), "MuseLauncherUpdate");

    /// <summary>DeletedFiles 来自增量包清单，覆盖完成后按相对路径清理安装目录里的旧文件。</summary>
    public sealed record PreparedUpdate(
        string ScriptPath,
        string SourceDir,
        string TargetDir,
        string ExeName,
        IReadOnlyList<string> DeletedFiles,
        bool IsPatch,
        string ManifestVersion);

    /// <summary>
    /// 准备更新：解压 zip（或接纳单 exe）到暂存区、定位新版 exe、生成 PowerShell 更新脚本。
    /// 本方法只做文件准备，不结束当前进程；调用方确认后用 Launch 拉起脚本再退出。
    /// </summary>
    public static PreparedUpdate Prepare(string assetPath, string tag)
    {
        var currentExe = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(currentExe) || !File.Exists(currentExe))
            throw new InvalidOperationException("无法定位当前程序文件，不能自动更新");
        var exeName = Path.GetFileName(currentExe);
        var installDir = Path.GetDirectoryName(currentExe)!;

        var workDir = Path.Combine(StagingDirectory, SanitizeSegment(tag));
        if (Directory.Exists(workDir)) Directory.Delete(workDir, recursive: true);
        Directory.CreateDirectory(workDir);

        var deleted = new List<string>();
        var manifestVersion = "";
        var isPatch = false;
        string sourceDir;

        if (assetPath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            sourceDir = Path.Combine(workDir, "payload");
            ZipFile.ExtractToDirectory(assetPath, sourceDir);

            // 清单校验、exe 定位统一交给 Core（与单测同一份逻辑）。
            var layout = ReleasePackageInspector.Inspect(sourceDir, exeName, tag);
            sourceDir = layout.SourceDirectory;
            deleted.AddRange(layout.DeletedFiles);
            manifestVersion = layout.ManifestVersion;
            isPatch = layout.IsPatch;
        }
        else if (assetPath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            // 单 exe 资产：复制成目标 exe 名后走与 zip 相同的覆盖流程。
            sourceDir = Path.Combine(workDir, "payload");
            Directory.CreateDirectory(sourceDir);
            File.Copy(assetPath, Path.Combine(sourceDir, exeName), overwrite: true);
        }
        else
        {
            throw new InvalidOperationException("不支持的更新包格式：" + Path.GetFileName(assetPath));
        }

        var scriptPath = Path.Combine(workDir, "apply-update.ps1");
        File.WriteAllText(scriptPath, BuildScript(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        return new PreparedUpdate(scriptPath, sourceDir, installDir, exeName, deleted, isPatch, manifestVersion);
    }

    /// <summary>拉起更新脚本（隐藏窗口）；调用方应随即退出主进程，脚本会等进程结束后开始覆盖。</summary>
    public static void Launch(PreparedUpdate prepared)
    {
        var psi = new ProcessStartInfo("powershell.exe")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        psi.ArgumentList.Add("-NoProfile");
        psi.ArgumentList.Add("-ExecutionPolicy");
        psi.ArgumentList.Add("Bypass");
        psi.ArgumentList.Add("-File");
        psi.ArgumentList.Add(prepared.ScriptPath);
        psi.ArgumentList.Add("-WaitingPid");
        psi.ArgumentList.Add(Environment.ProcessId.ToString());
        psi.ArgumentList.Add("-SourceDir");
        psi.ArgumentList.Add(prepared.SourceDir);
        psi.ArgumentList.Add("-TargetDir");
        psi.ArgumentList.Add(prepared.TargetDir);
        psi.ArgumentList.Add("-ExeName");
        psi.ArgumentList.Add(prepared.ExeName);
        psi.ArgumentList.Add("-DeletedList");
        psi.ArgumentList.Add(prepared.DeletedFiles.Count == 0 ? "" : string.Join(";", prepared.DeletedFiles));
        Process.Start(psi);
    }

    /// <summary>
    /// 更新脚本正文（纯 ASCII，避免编码问题；路径全部经参数传入）：
    /// 等待旧进程退出 → 旧 exe 备份为 .bak → 逐个覆盖程序文件（exe 最后，单文件失败重试 3 次）
    /// → 启动新版；任何一步失败：恢复 .bak 并启动旧版。
    /// </summary>
    internal static string BuildScript() => """
        param(
            [int]$WaitingPid,
            [string]$SourceDir,
            [string]$TargetDir,
            [string]$ExeName,
            [string]$DeletedList
        )
        $ErrorActionPreference = 'Stop'
        for ($i = 0; $i -lt 60; $i++) {
            if (-not (Get-Process -Id $WaitingPid -ErrorAction SilentlyContinue)) { break }
            Start-Sleep -Milliseconds 500
        }
        Start-Sleep -Milliseconds 400
        $targetExe = Join-Path $TargetDir $ExeName
        $backupExe = $targetExe + '.bak'
        function Copy-One($src, $dest) {
            $destDir = Split-Path $dest -Parent
            if (-not (Test-Path $destDir)) { New-Item -ItemType Directory -Path $destDir -Force | Out-Null }
            for ($try = 0; $try -lt 3; $try++) {
                try { Copy-Item $src $dest -Force; return } catch { Start-Sleep -Milliseconds 500 }
            }
            Copy-Item $src $dest -Force
        }
        try {
            if (Test-Path $targetExe) { Copy-Item $targetExe $backupExe -Force }
            $files = Get-ChildItem -Path $SourceDir -Recurse -File
            $ordered = @($files | Where-Object { $_.Name -ne $ExeName }) + @($files | Where-Object { $_.Name -eq $ExeName })
            foreach ($file in $ordered) {
                $rel = $file.FullName.Substring($SourceDir.Length).TrimStart('\').TrimStart('/')
                Copy-One $file.FullName (Join-Path $TargetDir $rel)
            }
        } catch {
            if (Test-Path $backupExe) { try { Copy-Item $backupExe $targetExe -Force } catch { } }
            Start-Process $targetExe -WorkingDirectory $TargetDir
            exit 1
        }
        if ($DeletedList) {
            foreach ($rel in $DeletedList.Split(';')) {
                if ([string]::IsNullOrWhiteSpace($rel)) { continue }
                if ($rel.Contains('..')) { continue }
                if ($rel.Contains(':')) { continue }
                $stale = Join-Path $TargetDir $rel
                if (Test-Path -LiteralPath $stale -PathType Leaf) {
                    try { Remove-Item -LiteralPath $stale -Force } catch { }
                }
            }
        }
        Start-Process $targetExe -WorkingDirectory $TargetDir
        """;

    private static string SanitizeSegment(string value)
    {
        var chars = value.Trim().Select(c => char.IsLetterOrDigit(c) || c is '.' or '-' or '_' ? c : '_').ToArray();
        var result = new string(chars).Trim('.', '_');
        return result.Length == 0 ? "update" : result;
    }
}
