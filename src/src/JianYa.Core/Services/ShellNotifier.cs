using System;
using System.IO;
using System.Runtime.InteropServices;

namespace JianYa.Core.Services;

/// <summary>
/// 通知 Windows 资源管理器刷新受影响的目录和项目。
/// 压缩/解压并删除源文件由外部进程快速完成创建+删除时，资源管理器有时不会自动感知新项目，
/// 这里补发 SHChangeNotify，避免用户必须手动按 F5 才看到新生成的压缩包或删除后的变化。
/// </summary>
public static class ShellNotifier
{
    private const int SHCNE_CREATE = 0x00000002;
    private const int SHCNE_DELETE = 0x00000004;
    private const int SHCNE_UPDATEDIR = 0x00001000;
    private const uint SHCNF_PATHW = 0x0005;

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern void SHChangeNotify(int wEventId, uint uFlags, string? dwItem1, string? dwItem2);

    public static void NotifyCreated(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { SHChangeNotify(SHCNE_CREATE, SHCNF_PATHW, Path.GetFullPath(path), null); } catch { }
    }

    public static void NotifyDeleted(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try { SHChangeNotify(SHCNE_DELETE, SHCNF_PATHW, Path.GetFullPath(path), null); } catch { }
    }

    public static void NotifyDirectoryUpdated(string? directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return;
        try
        {
            string full = Path.GetFullPath(directory);
            if (!Directory.Exists(full)) return;
            string withSlash = full.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? full
                : full + Path.DirectorySeparatorChar;
            SHChangeNotify(SHCNE_UPDATEDIR, SHCNF_PATHW, withSlash, null);
        }
        catch { }
    }

    public static void NotifyDirectoryOf(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            string? dir = Path.GetDirectoryName(Path.GetFullPath(path));
            if (!string.IsNullOrEmpty(dir)) NotifyDirectoryUpdated(dir);
        }
        catch { }
    }
}
