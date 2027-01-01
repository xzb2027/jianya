using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using JianYa.Core.Settings;
using Microsoft.Win32;

namespace JianYa.Core.Services;

/// <summary>
/// 系统右键菜单注册（Windows 资源管理器，只写 HKCU\Software\Classes，可随时撤销、不需要管理员权限）。
/// 10 个动作动词；「层叠菜单」= 收进一个「简压」父菜单；「隐藏菜单」= 全部不注册。
/// 注册位置：
///   *\shell                          文件右键（10 项）
///   Directory\shell                  文件夹右键（只放压缩相关的 5 项）
///   Directory\Background\shell       文件夹空白处右键（新建压缩包）
/// 「并删除」的语义由程序执行：仅当任务「已完成」且无错误时把源文件移入回收站。
/// </summary>
public static class ContextMenuService
{
    public const string KeyPrefix = "JianYa";

    public static readonly (string Id, string Label)[] Items =
    {
        ("extract_to", "解压至…"),
        ("extract_here", "解压至源目录"),
        ("extract_delete", "解压并删除"),
        ("smart_extract", "智能解压"),
        ("smart_extract_delete", "智能解压并删除"),
        ("compress_zip", "压缩为 zip"),
        ("compress_zip_delete", "压缩为 zip 并删除"),
        ("compress_7z", "压缩为 7z"),
        ("compress_7z_delete", "压缩为 7z 并删除"),
        ("advanced_compress", "高级压缩…"),
    };

    /// <summary>文件夹右键只注册压缩相关动作（解压动作对文件夹没有意义）。</summary>
    private static readonly HashSet<string> FolderItemIds = new(StringComparer.Ordinal)
    {
        "compress_zip", "compress_zip_delete",
        "compress_7z", "compress_7z_delete",
        "advanced_compress",
    };

    /// <summary>
    /// 这些动作要把「整个多选」当成一次任务（合并成一个压缩包），
    /// 其余动作（解压类）仍然一个文件一次任务。
    /// </summary>
    private static bool IsCombineVerb(string id)
        => id.StartsWith("compress_", StringComparison.Ordinal) || id == "advanced_compress";

    private const string BackgroundNewId = "new_here";
    private const string BackgroundNewLabel = "新建压缩包（简压）…";
    private const string FilesShellPath = @"Software\Classes\*\shell";
    private const string FolderShellPath = @"Software\Classes\Directory\shell";
    private const string BackgroundShellPath = @"Software\Classes\Directory\Background\shell";
    private const string SystemFileAssociationsPath = @"Software\Classes\SystemFileAssociations";

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(uint eventId, uint flags, IntPtr item1, IntPtr item2);

    public static void Apply(AppSettings settings, string exePath)
    {
        string exe = Path.GetFullPath(exePath);
        string exeIcon = "\"" + exe + "\",0";
        var enabled = new HashSet<string>(settings.EnabledContextItems ?? new List<string>());
        bool hidden = settings.HideContextMenu;
        bool cascade = settings.CascadeContextMenu;

        // 0) 清理旧版本遗留在 SystemFileAssociations\.<ext>\shell 下的「简压」菜单项。
        //    这些按扩展名的旧项会覆盖/混入新版 *\shell\JianYa 层叠菜单，导致资源管理器里右键菜单失效或出现残影。
        RemoveLegacyPerExtensionKeys();

        // 1) 文件右键：10 项
        using (var shell = Registry.CurrentUser.CreateSubKey(FilesShellPath))
        {
            RemoveOurKeys(shell);
            if (!hidden)
            {
                WriteMenuSet(shell, Items, enabled, cascade, exe, exeIcon, " \"%1\"");
            }
        }

        // 2) 文件夹右键：压缩相关的 5 项
        using (var shell = Registry.CurrentUser.CreateSubKey(FolderShellPath))
        {
            RemoveOurKeys(shell);
            if (!hidden)
            {
                WriteMenuSet(shell, Items, enabled, cascade, exe, exeIcon, " \"%1\"", FolderItemIds);
            }
        }

        // 3) 文件夹空白处右键：新建压缩包
        using (var bg = Registry.CurrentUser.CreateSubKey(BackgroundShellPath))
        {
            RemoveOurKeys(bg);
            if (!hidden)
            {
                var single = new[] { (BackgroundNewId, BackgroundNewLabel) };
                var onlyNew = new HashSet<string>(StringComparer.Ordinal) { BackgroundNewId };
                // 空白处的新建项不属于文件右键的 10 个可勾选动作，不能被 EnabledContextItems 过滤掉；
                // 这里用仅含 new_here 的启用集合，保证“隐藏菜单/层叠/平铺”之外始终保留新建压缩包入口。
                WriteMenuSet(bg, single, onlyNew, cascade, exe, exeIcon, " \"%V\"", onlyNew);
            }
        }

        // 通知资源管理器刷新右键菜单
        SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>解析 --cmd 参数对应的动作名；背景新建返回 new_here。</summary>
    public static bool IsKnownCommand(string cmd)
    {
        if (cmd == BackgroundNewId) return true;
        foreach (var (id, _) in Items)
        {
            if (id == cmd) return true;
        }
        return false;
    }

    private static void WriteMenuSet(
        RegistryKey shell,
        (string Id, string Label)[] items,
        HashSet<string> enabled,
        bool cascade,
        string exe,
        string iconValue,
        string singleArgSuffix,
        HashSet<string>? allowOnly = null)
    {
        if (cascade)
        {
            // 层叠：父菜单「简压」→ 子项
            using var parent = shell.CreateSubKey(KeyPrefix);
            parent.SetValue("MUIVerb", "简压");
            parent.SetValue("Icon", iconValue);
            // 多选模型必须是 Player：否则资源管理器多选时该谓词不会出现。
            // 静态命令里只能用 %1（每次选中项各启动一次进程），%* 不会被资源管理器展开；
            // 压缩类多选由简压的 CompressBatchCoordinator 把同批进程的路径合并成一个任务。
            parent.SetValue("MultiSelectModel", "Player");
            parent.SetValue("SubCommands", "");
            using var sub = parent.CreateSubKey("shell");
            foreach (var (id, label) in items)
            {
                if (allowOnly != null && !allowOnly.Contains(id)) continue;
                if (!enabled.Contains(id)) continue;
                WriteVerb(sub, KeyPrefix + "." + id, label, exe, id, singleArgSuffix);
            }
        }
        else
        {
            foreach (var (id, label) in items)
            {
                if (allowOnly != null && !allowOnly.Contains(id)) continue;
                if (!enabled.Contains(id)) continue;
                WriteVerb(shell, KeyPrefix + "." + id, label, exe, id, singleArgSuffix);
            }
        }
    }

    private static void WriteVerb(RegistryKey shell, string keyName, string label, string exe, string cmd, string singleArgSuffix)
    {
        using var verb = shell.CreateSubKey(keyName);
        verb.SetValue("", label);
        verb.SetValue("Icon", "\"" + exe + "\",0");

        // 压缩类动作：MultiSelectModel=Player 让多选时菜单仍然出现；
        // 资源管理器会对每个选中项各调一次命令并传 "%1"，同批进程再由简压汇总成一个任务。
        // 解压类动作：保持每项一次（Document）。
        bool combine = IsCombineVerb(cmd);
        if (combine) verb.SetValue("MultiSelectModel", "Player");
        else verb.SetValue("MultiSelectModel", "Document");

        using var command = verb.CreateSubKey("command");
        // %1 / %V 必须带引号（路径含空格）。资源管理器的静态右键命令不展开 %*，所以统一用 "%1"。
        command.SetValue("", "\"" + exe + "\" --cmd " + cmd + singleArgSuffix);
    }

    private static void RemoveLegacyPerExtensionKeys()
    {
        try
        {
            using var root = Registry.CurrentUser.OpenSubKey(SystemFileAssociationsPath, writable: true);
            if (root == null) return;
            foreach (var format in FormatCatalog.Formats)
            {
                using var ext = root.OpenSubKey("." + format.Extension, writable: true);
                using var shell = ext?.OpenSubKey("shell", writable: true);
                if (shell == null) continue;
                RemoveOurKeys(shell);
            }
        }
        catch
        {
            // 清理旧项失败不影响当前用户菜单注册
        }
    }

    private static void RemoveOurKeys(RegistryKey shell)
    {
        try
        {
            foreach (string name in shell.GetSubKeyNames())
            {
                if (name.StartsWith(KeyPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    try { shell.DeleteSubKeyTree(name, throwOnMissingSubKey: false); } catch { }
                }
            }
        }
        catch { }
    }
}