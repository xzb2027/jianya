using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using JianYa.Core.Settings;
using Microsoft.Win32;

namespace JianYa.Core.Services;

/// <summary>
/// 文件关联：写 HKCU\Software\Classes\.ext → JianYa.&lt;ext&gt;，无需管理员权限，可随时撤销。
/// 同时登记 HKCU\Software\简压\Capabilities（FileAssociations）与 HKCU\Software\RegisteredApplications，
/// 让「设置 → 应用 → 默认应用」里能看到并一键把简压设为某类文件的默认程序（Windows 不允许程序直接改默认）。
/// 图标使用程序目录 icons\&lt;格式 Id&gt;.ico（每种格式独立配色，分卷压缩为 001.ico）。
/// Windows 10/11 的「按用户选择默认应用」写在 FileExts\.ext\UserChoice 中会覆盖 Classes 关联，
/// 启用关联时只尝试一次移除该覆盖项，若被系统拒绝则记入 LastUserChoiceBlocked 由界面提示用户去系统设置里改。
/// 本方法只在安装时（--register）或用户在设置里点「应用关联」时调用，不在程序启动时调用。
/// </summary>
public static class FileAssociationService
{
    public const string ProgIdPrefix = "JianYa.";
    /// <summary>「默认应用」里展示的应用名，同时也是 RegisteredApplications 的值名。</summary>
    public const string RegisteredAppName = "简压";
    private const string CapabilitiesRegistryPath = @"Software\简压\Capabilities";

    /// <summary>最近一次 Apply 中因 Windows UserChoice 无法移除而未能生效的扩展名（不含点）。</summary>
    public static IReadOnlyList<string> LastUserChoiceBlocked { get; private set; } = Array.Empty<string>();

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    private static readonly IntPtr HKeyCurrentUser = new(unchecked((int)0x80000001));

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern int RegDeleteKeyW(IntPtr hKey, string lpSubKey);

    public static void Apply(AppSettings settings, string exePath)
    {
        string exe = Path.GetFullPath(exePath);
        string exeDir = Path.GetDirectoryName(exe) ?? AppContext.BaseDirectory;
        var blocked = new List<string>();
        var wanted = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ext in settings.AssociatedExtensions ?? new List<string>())
        {
            string clean = ext.TrimStart('.').ToLowerInvariant();
            if (FormatCatalog.FindByExtension(clean) != null) wanted.Add(clean);
        }

        using var classes = Registry.CurrentUser.CreateSubKey(@"Software\Classes");
        foreach (var format in FormatCatalog.Formats)
        {
            string ext = format.Extension;
            string progId = ProgIdPrefix + ext;
            if (wanted.Contains(ext))
            {
                string? previous = null;
                using (var extKey = classes.OpenSubKey("." + ext))
                {
                    previous = extKey?.GetValue("") as string;
                }
                if (string.Equals(previous, progId, StringComparison.OrdinalIgnoreCase)) previous = null;

                using (var extKey = classes.CreateSubKey("." + ext))
                {
                    extKey.SetValue("", progId);
                    // 让「打开方式」列表里也能看到简压
                    using var openWith = extKey.CreateSubKey("OpenWithProgids");
                    openWith.SetValue(progId, new byte[0], RegistryValueKind.Binary);
                }
                using (var prog = classes.CreateSubKey(progId))
                {
                    prog.SetValue("", "简压 " + ext.ToUpperInvariant() + " 压缩包");
                    prog.SetValue("FriendlyTypeName", "简压 " + ext.ToUpperInvariant() + " 压缩包");
                    // 记住原来的关联，取消勾选时还原，避免「取消后反而没程序打开」
                    if (!string.IsNullOrEmpty(previous)) prog.SetValue("BackupExtensionDefault", previous);
                    else prog.DeleteValue("BackupExtensionDefault", throwOnMissingValue: false);

                    // 每种格式使用自己的彩色图标：icons\<格式 Id>.ico（如 split.ico）；找不到时退回程序主图标
                    string iconPath = Path.Combine(exeDir, "icons", format.Id + ".ico");
                    string iconValue = File.Exists(iconPath)
                        ? "\"" + iconPath + "\""
                        : "\"" + exe + "\",0";
                    using (var icon = prog.CreateSubKey("DefaultIcon"))
                    {
                        icon.SetValue("", iconValue);
                    }
                    using (var cmd = prog.CreateSubKey(@"shell\open\command"))
                    {
                        cmd.SetValue("", "\"" + exe + "\" \"%1\"");
                    }
                }

                // Windows 10/11：若存在 UserChoice 且不是简压的 ProgId，资源管理器会无视上面的 Classes 关联
                if (!ClearUserChoice(ext, progId)) blocked.Add(ext);
            }
            else
            {
                // 只有当前指向我们时才撤销，并尽量还原原来的关联
                try
                {
                    string? backup = null;
                    using (var prog = classes.OpenSubKey(progId))
                    {
                        backup = prog?.GetValue("BackupExtensionDefault") as string;
                    }
                    using (var extKey = classes.OpenSubKey("." + ext, writable: true))
                    {
                        if (extKey != null && string.Equals(extKey.GetValue("") as string, progId, StringComparison.OrdinalIgnoreCase))
                        {
                            if (!string.IsNullOrEmpty(backup)) extKey.SetValue("", backup);
                            else extKey.DeleteValue("", throwOnMissingValue: false);
                        }
                        using var openWith = extKey?.OpenSubKey("OpenWithProgids", writable: true);
                        openWith?.DeleteValue(progId, throwOnMissingValue: false);
                    }
                }
                catch { }
                try { classes.DeleteSubKeyTree(progId, throwOnMissingSubKey: false); } catch { }
            }
        }

        // 清理历史版本登记过、但当前格式目录已不再支持的 ProgId / 关联（例如 v8 移除的 15 个冷门格式）
        var validExts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var format in FormatCatalog.Formats) validExts.Add(format.Extension);
        CleanupRemovedFormatProgIds(classes, validExts);

        LastUserChoiceBlocked = blocked;
        try
        {
            WriteCapabilities(wanted, exe);
        }
        catch { /* 写 Capabilities 失败不影响 Classes 关联 */ }
        // 通知资源管理器刷新图标与关联
        SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>
    /// 清理当前格式目录里已不存在的 JianYa.&lt;ext&gt; ProgId：尽量还原扩展名原来的默认值，
    /// 从 OpenWithProgids 摘除并删除 ProgId 键。旧版本安装遗留的关联由此在下次应用时自动消失。
    /// </summary>
    private static void CleanupRemovedFormatProgIds(RegistryKey classes, HashSet<string> validExts)
    {
        foreach (string sub in classes.GetSubKeyNames())
        {
            if (!sub.StartsWith(ProgIdPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            string ext = sub.Substring(ProgIdPrefix.Length);
            if (validExts.Contains(ext)) continue;
            try
            {
                string? backup = null;
                using (var prog = classes.OpenSubKey(sub))
                {
                    backup = prog?.GetValue("BackupExtensionDefault") as string;
                }
                using (var extKey = classes.OpenSubKey("." + ext, writable: true))
                {
                    if (extKey != null && string.Equals(extKey.GetValue("") as string, sub, StringComparison.OrdinalIgnoreCase))
                    {
                        if (!string.IsNullOrEmpty(backup)) extKey.SetValue("", backup);
                        else extKey.DeleteValue("", throwOnMissingValue: false);
                    }
                    using var openWith = extKey?.OpenSubKey("OpenWithProgids", writable: true);
                    openWith?.DeleteValue(sub, throwOnMissingValue: false);
                }
            }
            catch { }
            try { classes.DeleteSubKeyTree(sub, throwOnMissingSubKey: false); } catch { }
        }
    }

    /// <summary>
    /// 登记「默认应用」可见性：HKCU\Software\简压\Capabilities + HKCU\Software\RegisteredApplications。
    /// Windows 设置页只认这份登记，不会直接改 UserChoice。
    /// </summary>
    private static void WriteCapabilities(HashSet<string> wanted, string exe)
    {
        using (var caps = Registry.CurrentUser.CreateSubKey(CapabilitiesRegistryPath))
        {
            caps.SetValue("ApplicationName", RegisteredAppName);
            caps.SetValue("ApplicationDescription", "简压：基于 7z.dll 的自用解压缩软件");
            caps.SetValue("ApplicationIcon", "\"" + exe + "\",0");
            using (var assoc = caps.CreateSubKey("FileAssociations"))
            {
                foreach (string name in assoc.GetValueNames())
                {
                    string ext = name.TrimStart('.').ToLowerInvariant();
                    if (!wanted.Contains(ext)) assoc.DeleteValue(name, throwOnMissingValue: false);
                }
                foreach (string ext in wanted)
                {
                    assoc.SetValue("." + ext, ProgIdPrefix + ext);
                }
            }
        }
        using (var reg = Registry.CurrentUser.CreateSubKey(@"Software\RegisteredApplications"))
        {
            reg.SetValue(RegisteredAppName, CapabilitiesRegistryPath);
        }
    }

    /// <summary>打开 Windows「默认应用」设置页（Windows 11 会带上按应用设置的入口）。</summary>
    public static void OpenDefaultAppsSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:defaultapps") { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>
    /// 移除 Windows 的 FileExts\.ext\UserChoice 覆盖项（若它指的不是我们的 ProgId）。
    /// 成功或无需移除返回 true；被系统 ACL 拒绝返回 false。
    /// </summary>
    private static bool ClearUserChoice(string ext, string progId)
    {
        string subKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\." + ext + @"\UserChoice";
        try
        {
            string? current = null;
            using (var key = Registry.CurrentUser.OpenSubKey(subKey))
            {
                current = key?.GetValue("ProgId") as string;
            }
            if (string.IsNullOrEmpty(current)) return true;
            if (string.Equals(current, progId, StringComparison.OrdinalIgnoreCase)) return true;

            // 该键带「Deny SetValue」保护，托管 API 打开时会被拒；原生 RegDeleteKeyW 只需要 DELETE 权限，可直接删除。
            // 只尝试这一次：被系统拒绝就如实记入 LastUserChoiceBlocked，让用户去「默认应用」里改。
            RegDeleteKeyW(HKeyCurrentUser, subKey);
            using (var verify = Registry.CurrentUser.OpenSubKey(subKey))
            {
                return verify == null;
            }
        }
        catch
        {
            return false;
        }
    }
}