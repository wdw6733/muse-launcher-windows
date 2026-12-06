using System.Collections.Concurrent;
using System.IO;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace MuseLauncher;

/// <summary>
/// 账号自定义聊天背景图存储（镜像 AvatarStore 的缓存/原子写套路）：
/// 导入时等比缩放（只缩不放，最长边 1920）并统一转 JPEG 控制体积，不裁剪；
/// 按账号单独存放在应用数据 backgrounds 目录，Account.BackgroundImage 只存文件名。
/// </summary>
public static class BackgroundStore
{
    private const int MaxDim = 1920;
    private const int JpegQuality = 82;
    private static readonly ConcurrentDictionary<string, BitmapSource> Cache = new(StringComparer.OrdinalIgnoreCase);

    public static string BackgroundsRoot => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MuseLauncher", "backgrounds");

    public static string ResolvePath(string fileName) => Path.Combine(BackgroundsRoot, Path.GetFileName(fileName));

    /// <summary>读取用户选择的图片，等比缩放后存为 JPEG，返回文件名。失败抛异常由调用方提示。</summary>
    public static string ImportImage(long accountId, string sourceFilePath)
    {
        if (!File.Exists(sourceFilePath))
            throw new FileNotFoundException("找不到所选图片文件", sourceFilePath);

        var source = new BitmapImage();
        source.BeginInit();
        source.CacheOption = BitmapCacheOption.OnLoad;
        source.UriSource = new Uri(sourceFilePath, UriKind.Absolute);
        source.EndInit();
        source.Freeze();

        var width = source.PixelWidth;
        var height = source.PixelHeight;
        if (width <= 0 || height <= 0)
            throw new InvalidDataException("无法解码该图片文件");

        BitmapSource final = source;
        var longest = Math.Max(width, height);
        if (longest > MaxDim)
        {
            var scale = (double)MaxDim / longest;
            final = new TransformedBitmap(source, new ScaleTransform(scale, scale));
            final.Freeze();
        }

        Directory.CreateDirectory(BackgroundsRoot);
        var fileName = $"bg_{accountId}_{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}.jpg";
        var targetPath = Path.Combine(BackgroundsRoot, fileName);
        var tempPath = targetPath + ".tmp";

        var encoder = new JpegBitmapEncoder { QualityLevel = JpegQuality };
        encoder.Frames.Add(BitmapFrame.Create(final));
        using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            encoder.Save(fs);
        }
        File.Move(tempPath, targetPath, overwrite: true);
        Cache[targetPath] = final;
        return fileName;
    }

    public static BitmapSource? LoadImage(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return null;
        var trimmed = pathOrFileName.Trim();
        var fullPath = Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.Combine(BackgroundsRoot, Path.GetFileName(trimmed));
        if (string.IsNullOrEmpty(fullPath)) return null;
        if (Cache.TryGetValue(fullPath, out var cached)) return cached;
        if (!File.Exists(fullPath)) return null;
        try
        {
            var bytes = File.ReadAllBytes(fullPath);
            using var ms = new MemoryStream(bytes);
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.StreamSource = ms;
            bmp.EndInit();
            bmp.Freeze();
            Cache[fullPath] = bmp;
            return bmp;
        }
        catch (Exception ex)
        {
            Log.I("Background", "load failed: " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>按 LoadImage 相同的路径规则读取背景图原始字节（同步计算 SHA / 上传用）；不存在返回 null。</summary>
    public static byte[]? TryReadBytes(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return null;
        var trimmed = pathOrFileName.Trim();
        var fullPath = Path.IsPathRooted(trimmed)
            ? trimmed
            : Path.Combine(BackgroundsRoot, Path.GetFileName(trimmed));
        if (string.IsNullOrEmpty(fullPath) || !File.Exists(fullPath)) return null;
        try { return File.ReadAllBytes(fullPath); }
        catch (Exception ex)
        {
            Log.I("Background", "read bytes failed: " + ex.GetType().Name);
            return null;
        }
    }

    /// <summary>
    /// 同步下载的背景图字节原样落盘（不重编码，保证与远端 SHA 一致，避免双端反复横跳）。
    /// 固定文件名 bg_&lt;id&gt;_sync.jpg，原子覆盖，返回文件名。
    /// </summary>
    public static string SaveSyncedBytes(long accountId, byte[] bytes)
    {
        Directory.CreateDirectory(BackgroundsRoot);
        var fileName = $"bg_{accountId}_sync.jpg";
        var targetPath = Path.Combine(BackgroundsRoot, fileName);
        var tempPath = targetPath + ".tmp";
        File.WriteAllBytes(tempPath, bytes);
        File.Move(tempPath, targetPath, overwrite: true);
        Cache.TryRemove(targetPath, out _);
        return fileName;
    }

    /// <summary>仅删除由 BackgroundStore 托管在 backgrounds 目录内的文件，绝不删除用户外部路径文件。</summary>
    public static void DeleteImage(string? pathOrFileName)
    {
        if (string.IsNullOrWhiteSpace(pathOrFileName)) return;
        var trimmed = pathOrFileName.Trim();
        if (Path.IsPathRooted(trimmed)) return;
        var safeName = Path.GetFileName(trimmed);
        if (string.IsNullOrEmpty(safeName)) return;
        var fullPath = Path.Combine(BackgroundsRoot, safeName);
        Cache.TryRemove(fullPath, out _);
        Cache.TryRemove(safeName, out _);
        try
        {
            if (File.Exists(fullPath)) File.Delete(fullPath);
        }
        catch (Exception ex)
        {
            Log.I("Background", "delete failed: " + ex.GetType().Name);
        }
    }
}
