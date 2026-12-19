using System.IO;
using System.IO.Compression;
using System.Windows;
using MuseLauncher.Core;

namespace MuseLauncher;

/// <summary>
/// 本地更新包安装：把发版 zip 解压到暂存区，拉起独立更新脚本（等主进程退出后覆盖程序文件并重启）。
/// 账号/设置/浏览器档案都在 AppData 下，不在安装目录，覆盖程序文件不会碰用户数据。
/// </summary>
public partial class MainWindow
{
    internal void InstallLocalUpdate()
    {
        if (closing) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = Strings.UpdateLocalPickTitle,
            Filter = Strings.UpdateLocalFilter,
            CheckFileExists = true,
            Multiselect = false,
        };
        if (dialog.ShowDialog(this) != true) return;

        var path = dialog.FileName;
        try
        {
            if (!LooksLikeReleasePackage(path))
            {
                MessageBox.Show(this, Strings.UpdateLocalInvalid, Strings.AppName,
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
            var fileName = Path.GetFileName(path);
            var confirm = MessageBox.Show(this,
                Strings.F(nameof(Strings.UpdateLocalConfirmFmt), fileName, UpdateService.CurrentVersion),
                Strings.UpdateLocalConfirmTitle, MessageBoxButton.YesNo, MessageBoxImage.Question,
                MessageBoxResult.No);
            if (confirm != MessageBoxResult.Yes) return;

            var prepared = UpdateApplier.Prepare(path, "local-" + DateTime.Now.ToString("yyyyMMdd-HHmmss"));
            UpdateApplier.Launch(prepared);
            Toast(Strings.ToastLocalUpdateInstalling);
            Log.I("Update", "local package prepared: " + fileName);
            Close();
        }
        catch (Exception ex)
        {
            ReportOperationFailure(Strings.UpdateLocalFailed, ex);
        }
    }

    /// <summary>发布包至少要含 MuseLauncher.exe，避免把手滑选中的无关 zip 解压到安装目录。</summary>
    private static bool LooksLikeReleasePackage(string path)
    {
        if (!path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            using var archive = ZipFile.OpenRead(path);
            return archive.Entries.Any(entry =>
                string.Equals(Path.GetFileName(entry.FullName), "MuseLauncher.exe",
                    StringComparison.OrdinalIgnoreCase));
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}