using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;

namespace JianYa.Core.Settings;

/// <summary>
/// 设置读写。
/// 绿色版/便携目录可写时：保存在程序目录 config\settings.json（不写 C 盘）。
/// 安装到 Program Files 下：无论当前进程是否提权，都固定使用当前用户配置目录
/// %LOCALAPPDATA%\JianYa\config\settings.json（首次没有用户配置时才回退读取程序目录自带的默认配置）。
/// 其他不可写目录同样回退用户配置目录，不会出现「保存设置失败」。
/// </summary>
public static class SettingsStore
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
    };

    private static readonly Lazy<string> ResolvedConfigDirectory = new(() => ResolveConfigDirectory(AppContext.BaseDirectory));

    /// <summary>绿色版便携配置目录：程序目录\config。</summary>
    public static string PortableConfigDirectory => Path.Combine(AppContext.BaseDirectory, "config");

    /// <summary>当前用户配置目录：%LOCALAPPDATA%\JianYa\config（安装版固定使用；便携目录不可写时也用它）。</summary>
    public static string UserConfigDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "JianYa", "config");

    /// <summary>实际使用的配置目录。</summary>
    public static string ConfigDirectory => ResolvedConfigDirectory.Value;

    /// <summary>实际使用的设置文件完整路径。</summary>
    public static string SettingsPath => Path.Combine(ConfigDirectory, "settings.json");

    /// <summary>当前是否使用用户配置目录（安装版或程序目录不可写）。</summary>
    public static bool IsUsingUserConfig => string.Equals(ConfigDirectory, UserConfigDirectory, StringComparison.OrdinalIgnoreCase);

    /// <summary>程序目录是否位于 Program Files / Program Files (x86) 安装目录下。</summary>
    internal static bool IsInstalledDirectory(string baseDirectory)
    {
        try
        {
            string dir = NormalizeDirectory(Path.GetFullPath(baseDirectory));
            foreach (string root in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                     })
            {
                if (string.IsNullOrWhiteSpace(root)) continue;
                string normalizedRoot = NormalizeDirectory(Path.GetFullPath(root));
                if (dir.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        catch
        {
            // 路径无效时按便携目录处理，由可写探测决定
        }
        return false;
    }

    private static string NormalizeDirectory(string path)
    {
        string full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        return full + Path.DirectorySeparatorChar;
    }

    /// <summary>解析某个程序目录对应的配置目录（测试与内部使用）。</summary>
    internal static string ResolveConfigDirectory(string baseDirectory)
    {
        // 关键：安装到 Program Files 时不能靠「当前进程能否写程序目录」来判断。
        // 安装器以管理员权限调用 --register 时能写 Program Files，会误把安装包默认配置（全选菜单项）
        // 当成便携配置读取并覆盖用户在设置里保存的勾选；普通权限运行时又读用户配置，表现为右键菜单忽多忽少。
        if (IsInstalledDirectory(baseDirectory)) return UserConfigDirectory;
        string portable = Path.Combine(baseDirectory, "config");
        if (CanWriteDirectory(portable)) return portable;
        return UserConfigDirectory;
    }

    private static bool CanWriteDirectory(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) Directory.CreateDirectory(directory);
            string probe = Path.Combine(directory, ".jianya-write-test-" + Environment.ProcessId + "-" + Guid.NewGuid().ToString("N"));
            using (File.Create(probe, 1, FileOptions.DeleteOnClose))
            {
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static AppSettings Load()
    {
        // 已安装版首次启动：用户配置尚不存在时，先读程序目录自带的默认配置作为初始值。
        string primary = SettingsPath;
        string fallback = Path.Combine(PortableConfigDirectory, "settings.json");
        foreach (string path in new[] { primary, fallback })
        {
            try
            {
                if (File.Exists(path))
                {
                    string json = File.ReadAllText(path, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<AppSettings>(json, JsonOptions);
                    if (loaded != null) return Normalize(loaded);
                }
            }
            catch
            {
                // 配置损坏时继续尝试下一候选；最终回退默认值，不让程序打不开
            }
        }
        return new AppSettings();
    }

    public static void Save(AppSettings settings)
    {
        Directory.CreateDirectory(ConfigDirectory);
        string json = JsonSerializer.Serialize(settings, JsonOptions);
        File.WriteAllText(SettingsPath, json, new UTF8Encoding(false));
    }

    private static AppSettings Normalize(AppSettings s)
    {
        string theme = (s.Theme ?? string.Empty).Trim().ToLowerInvariant();
        s.Theme = theme == "system" || theme == "light" || theme == "dark" ||
                  theme == "white" || theme == "black" || theme == "yellow" || theme == "green" ||
                  theme == "chinared" || theme == "purple" || theme == "inkgreen"
            ? theme
            : "system";
        if (s.DefaultCompressionLevel < 0 || s.DefaultCompressionLevel > 9) s.DefaultCompressionLevel = 5;
        if (s.DefaultFormat != "7z" && s.DefaultFormat != "zip") s.DefaultFormat = "7z";
        s.HashAlgorithm = JianYa.Core.Services.FileHashService.NormalizeKey(s.HashAlgorithm) ?? JianYa.Core.Services.FileHashService.DefaultKey;
        if (s.OverwritePolicy < 0 || s.OverwritePolicy > 4) s.OverwritePolicy = 2;
        if (Array.IndexOf(AppSettings.ViewModes, s.ViewMode) < 0) s.ViewMode = "details";
        var knownColumns = new HashSet<string>(AppSettings.DetailColumnKeys, StringComparer.OrdinalIgnoreCase);
        var cleanColumns = new List<string>();
        if (s.DetailColumns != null)
        {
            foreach (string raw in s.DetailColumns)
            {
                string key = (raw ?? string.Empty).Trim().ToLowerInvariant();
                if (key.Length == 0 || !knownColumns.Contains(key) || cleanColumns.Contains(key)) continue;
                cleanColumns.Add(key);
            }
        }
        if (cleanColumns.Count == 0) cleanColumns.AddRange(AppSettings.DefaultDetailColumns);
        cleanColumns.Remove("name");
        cleanColumns.Insert(0, "name");
        s.DetailColumns = cleanColumns;
        s.EnabledContextItems ??= new();
        s.AssociatedExtensions ??= new();
        for (int i = 0; i < s.AssociatedExtensions.Count; i++)
        {
            s.AssociatedExtensions[i] = s.AssociatedExtensions[i].TrimStart('.').ToLowerInvariant();
        }
        return s;
    }
}