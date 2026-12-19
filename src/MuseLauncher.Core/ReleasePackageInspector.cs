using System.Text;
using System.Text.Json;

namespace MuseLauncher.Core;

/// <summary>解压后的更新包布局。</summary>
public sealed record ReleasePackageLayout(
    string SourceDirectory,
    string ExeName,
    IReadOnlyList<string> DeletedFiles,
    bool IsPatch,
    string ManifestVersion);

/// <summary>
/// 检查解压后的发布包（全量或增量）：
/// - 读 patch-manifest.json，校验 target_version 与发布 tag 一致，读完即删（避免被覆盖进安装目录）
/// - 定位 MuseLauncher.exe（发布包可能带一层子目录）
/// - 增量包允许不含 exe（本次没改主程序）；全量包缺 exe 一律视为坏包
/// 纯文件逻辑，可在任意平台单测；真正的覆盖由更新脚本完成。
/// </summary>
public static class ReleasePackageInspector
{
    public static ReleasePackageLayout Inspect(string payloadDirectory, string exeName,
        string targetTag, bool deleteManifest = true)
    {
        if (string.IsNullOrWhiteSpace(payloadDirectory) || !Directory.Exists(payloadDirectory))
            throw new InvalidOperationException("更新包解压目录不存在");
        if (string.IsNullOrWhiteSpace(exeName))
            throw new ArgumentException("exeName required", nameof(exeName));

        var sourceDir = payloadDirectory;
        var deleted = new List<string>();
        var manifestVersion = "";
        var isPatch = false;

        var manifestPath = Path.Combine(payloadDirectory, UpdatePatchManifest.FileName);
        if (File.Exists(manifestPath))
        {
            var json = File.ReadAllText(manifestPath, Encoding.UTF8);
            if (deleteManifest)
            {
                try { File.Delete(manifestPath); } catch { }
            }
            if (!UpdatePatchManifest.TryParse(json, out var manifest))
                throw new InvalidDataException("增量包清单格式无效");

            var target = AppUpdateHelper.NormalizeVersion(targetTag);
            if (!string.IsNullOrEmpty(target)
                && !AppUpdateHelper.VersionsEqual(manifest.TargetVersion, target))
                throw new InvalidDataException(
                    $"增量包版本不匹配：包内 {manifest.TargetVersion}，发布 {target}");

            deleted.AddRange(manifest.Deleted);
            manifestVersion = manifest.TargetVersion;
            isPatch = !manifest.Full;
        }

        if (!File.Exists(Path.Combine(sourceDir, exeName)))
        {
            var nested = Directory.EnumerateFiles(sourceDir, exeName, SearchOption.AllDirectories).FirstOrDefault();
            if (nested != null)
            {
                sourceDir = Path.GetDirectoryName(nested)!;
            }
            else if (!isPatch)
            {
                throw new InvalidOperationException("更新包中未找到 " + exeName);
            }
        }

        return new ReleasePackageLayout(sourceDir, exeName, deleted, isPatch, manifestVersion);
    }
}