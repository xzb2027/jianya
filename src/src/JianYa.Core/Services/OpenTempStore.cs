using System;
using System.Collections.Generic;
using System.IO;
using System.Text;

namespace JianYa.Core.Services;

/// <summary>
/// 「打开包内文件」临时解压目录管理（此前直接解到 %TEMP%\JianYa\Open 且永不清理，会无限累积并落系统盘）：
/// 1) 优先放在程序目录 data\temp\Open（可写时就在程序所在盘/便携目录内，不占系统盘）；
/// 2) 程序目录不可写（例如装在 Program Files）时回退到 %TEMP%\JianYa\Open；
/// 3) 打开前清理旧同名目录；启动时清理根目录下的残留；退出时清理本次会话创建的目录。
/// 所有删除都是 best-effort：文件仍被其它程序占用时跳过，留到下次启动再清。
/// </summary>
public static class OpenTempStore
{
    private const string LeafName = "Open";
    private static readonly object Gate = new();
    private static readonly HashSet<string> SessionDirectories = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>临时解压根目录（进程内只解析一次）。</summary>
    public static string RootDirectory { get; } = ResolveRootDirectory();

    private static string ResolveRootDirectory()
    {
        string portable = Path.Combine(AppContext.BaseDirectory, "data", "temp", LeafName);
        if (TryEnsureWritableDirectory(portable)) return portable;

        string fallback = Path.Combine(Path.GetTempPath(), "JianYa", LeafName);
        TryEnsureWritableDirectory(fallback);
        return fallback;
    }

    private static bool TryEnsureWritableDirectory(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            string probe = Path.Combine(path, ".write_probe_" + Guid.NewGuid().ToString("N"));
            using (var stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                stream.WriteByte(0);
            }
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// 为一次「打开包内文件」准备干净的同名子目录：先删掉旧同名目录（避免读到上次残留的旧文件），再新建。
    /// </summary>
    public static string PrepareDirectory(string? stem)
    {
        string safe = SanitizeFolderName(stem);
        string root = RootDirectory;
        string full = Path.GetFullPath(Path.Combine(root, safe));
        string rootWithSeparator = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!full.StartsWith(rootWithSeparator, StringComparison.OrdinalIgnoreCase))
        {
            full = Path.Combine(root, "archive");
        }

        TryDeleteDirectory(full);
        Directory.CreateDirectory(full);
        lock (Gate)
        {
            SessionDirectories.Add(full);
        }
        return full;
    }

    /// <summary>清理根目录下的全部残留子目录（下次启动时调用）。</summary>
    public static void CleanupAll()
    {
        try
        {
            string root = RootDirectory;
            if (!Directory.Exists(root)) return;
            foreach (string directory in Directory.EnumerateDirectories(root))
            {
                TryDeleteDirectory(directory);
            }
        }
        catch
        {
            // 根目录被删/无权限等情况忽略：临时文件清理不能影响正常启动
        }
    }

    /// <summary>只清理本次会话创建的临时解压目录（退出时调用），不碰其它程序正在使用的目录。</summary>
    public static void CleanupSession()
    {
        List<string> directories;
        lock (Gate)
        {
            directories = new List<string>(SessionDirectories);
            SessionDirectories.Clear();
        }
        foreach (string directory in directories)
        {
            TryDeleteDirectory(directory);
        }
    }

    private static string SanitizeFolderName(string? stem)
    {
        if (string.IsNullOrWhiteSpace(stem)) return "archive";
        char[] invalid = Path.GetInvalidFileNameChars();
        var builder = new StringBuilder(stem.Length);
        foreach (char c in stem.Trim())
        {
            builder.Append(Array.IndexOf(invalid, c) >= 0 ? '_' : c);
        }
        string name = builder.ToString().Trim().TrimEnd('.', ' ');
        if (name.Length == 0 || name == "." || name == "..") return "archive";
        if (name.Length > 60) name = name.Substring(0, 60).TrimEnd('.', ' ');
        if (IsReservedDeviceName(name)) name = "_" + name;
        return name;
    }

    private static bool IsReservedDeviceName(string name)
    {
        string stem = name;
        int dot = stem.IndexOf('.');
        if (dot >= 0) stem = stem.Substring(0, dot);
        stem = stem.TrimEnd(' ');
        if (stem.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            stem.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return stem.Length == 4 &&
               (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
               stem[3] >= '1' && stem[3] <= '9';
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // 文件还被其它程序占用（例如已用 Word 打开的文档）时删不掉，留到下次启动再清
        }
    }
}