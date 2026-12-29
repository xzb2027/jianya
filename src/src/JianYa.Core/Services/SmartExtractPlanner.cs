using System;
using System.Collections.Generic;
using System.IO;
using JianYa.Core.Engine;

namespace JianYa.Core.Services;

/// <summary>
/// 智能解压的目标目录决策：
/// 包内只有一个顶层实体（一个文件，或一个文件夹，不管文件夹里有多少文件）时，直接解压到压缩包所在目录；
/// 有两个及以上顶层实体时，才在压缩包旁边新建一个以压缩包命名的文件夹，避免把文件散落一地。
/// 普通「解压到…」「解压到当前目录」不走这里。
/// </summary>
public static class SmartExtractPlanner
{
    /// <summary>统计压缩包顶层实体数量：只看每条路径的第一段，忽略 anti 条目和空路径。</summary>
    public static int CountTopLevelEntities(IEnumerable<ArchiveEntry> entries)
    {
        if (entries == null) return 0;
        var roots = new HashSet<string>(StringComparer.Ordinal);
        foreach (ArchiveEntry entry in entries)
        {
            if (entry.IsAnti) continue;
            string[] segments = SplitPath(entry.Path);
            if (segments.Length == 0) continue;
            roots.Add(segments[0]);
        }
        return roots.Count;
    }

    /// <summary>算出智能解压目标目录（已转为完整路径）。目标同名文件夹已存在且非空时整体让位成 "包名 (2)"。</summary>
    public static string ResolveDestination(string archivePath, IReadOnlyList<ArchiveEntry> entries)
    {
        string full = Path.GetFullPath(archivePath);
        string dir = Path.GetDirectoryName(full) ?? string.Empty;
        if (CountTopLevelEntities(entries) == 1) return dir;
        return UniqueDirectory(Path.Combine(dir, ExtractStem(full)));
    }

    /// <summary>
    /// 目录级避让：同名目录已存在（且里面有东西）时整体改成 "名字 (2)"、"(3)"…，
    /// 而不是让每个文件各自改成 "xxx (2).txt" 散落一地。
    /// </summary>
    public static string UniqueDirectory(string baseDirectory)
    {
        if (!Directory.Exists(baseDirectory)) return baseDirectory;

        bool empty = true;
        try
        {
            using var e = Directory.EnumerateFileSystemEntries(baseDirectory).GetEnumerator();
            empty = !e.MoveNext();
        }
        catch { empty = false; }
        if (empty) return baseDirectory;

        for (int n = 2; n < 1000; n++)
        {
            string candidate = baseDirectory + " (" + n + ")";
            if (!Directory.Exists(candidate)) return candidate;
        }
        return baseDirectory + " (" + Guid.NewGuid().ToString("N").Substring(0, 6) + ")";
    }

    /// <summary>压缩包名去掉扩展名（支持 .tar.gz 与 .001 分卷）后，作为新文件夹名。</summary>
    public static string ExtractStem(string archivePath)
    {
        string name = Path.GetFileName(archivePath);
        if (name.EndsWith(".001", StringComparison.OrdinalIgnoreCase) && name.Length > 4)
            name = name.Substring(0, name.Length - 4);
        string lower = name.ToLowerInvariant();
        string[] doubleSuffixes = { ".tar.gz", ".tar.bz2", ".tar.xz", ".tar.zst", ".tar.lzma" };
        foreach (string suffix in doubleSuffixes)
        {
            if (lower.EndsWith(suffix, StringComparison.Ordinal) && name.Length > suffix.Length)
            {
                string stem = name.Substring(0, name.Length - suffix.Length);
                return string.IsNullOrWhiteSpace(stem) ? "解压结果" : stem;
            }
        }
        string single = Path.GetFileNameWithoutExtension(name);
        return string.IsNullOrWhiteSpace(single) ? "解压结果" : single;
    }

    /// <summary>把压缩包内路径拆成段：统一成 '\' 分隔，去掉首尾分隔符、空段和 "." 段。</summary>
    public static string[] SplitPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return Array.Empty<string>();
        string[] raw = path.Replace('/', '\\').Split('\\');
        var list = new List<string>(raw.Length);
        foreach (string part in raw)
        {
            if (string.IsNullOrEmpty(part) || part == ".") continue;
            list.Add(part);
        }
        return list.ToArray();
    }

    /// <summary>把路径规范成不带首尾 '\' 的 '\' 分隔形式，空路径返回空串。</summary>
    public static string NormalizePath(string? path)
    {
        string[] segments = SplitPath(path);
        return segments.Length == 0 ? string.Empty : string.Join("\\", segments);
    }
}