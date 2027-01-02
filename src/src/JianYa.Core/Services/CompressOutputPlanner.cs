using System;
using System.Collections.Generic;
using System.IO;

namespace JianYa.Core.Services;

/// <summary>
/// 压缩输出位置规划：普通压缩与右键「高级压缩」共用。
/// 单源（文件或文件夹）放到源「旁边」的父目录，不能放进源文件夹内部；
/// 多选时放到所有源的公共父目录。
/// </summary>
public static class CompressOutputPlanner
{
    public static string ResolveOutputDirectory(IReadOnlyList<string> sources)
    {
        if (sources == null || sources.Count == 0) return string.Empty;

        if (sources.Count == 1)
        {
            string single = NormalizeDirectory(sources[0]);
            string? parent = Path.GetDirectoryName(single);
            return string.IsNullOrEmpty(parent) ? single : parent;
        }

        string? common = CommonDirectory(sources);
        return common ?? (Path.GetDirectoryName(TrimPath(sources[0])) ?? string.Empty);
    }

    /// <summary>所有源（文件取父目录、文件夹取自身）的公共目录；没有公共目录时返回 null。</summary>
    public static string? CommonDirectory(IReadOnlyList<string> paths)
    {
        if (paths == null || paths.Count == 0) return null;

        var candidates = new List<string>();
        foreach (string path in paths)
        {
            string full = Path.GetFullPath(TrimPath(path));
            string? parent = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)) candidates.Add(NormalizeDirectory(parent));
        }
        if (candidates.Count == 0) return null;

        string common = candidates[0];
        for (int i = 1; i < candidates.Count; i++)
        {
            string other = candidates[i];
            while (!string.Equals(common, other, StringComparison.OrdinalIgnoreCase))
            {
                if (other.StartsWith(common + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) break;
                string? up = Path.GetDirectoryName(common);
                if (string.IsNullOrEmpty(up)) return null;
                common = NormalizeDirectory(up);
            }
        }
        return Directory.Exists(common) ? common : null;
    }

    public static string TrimPath(string path)
        => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>规范化目录：去掉末尾分隔符，但盘符根目录保留（"D:\" 而不是 "D:"）。</summary>
    public static string NormalizeDirectory(string directory)
    {
        string full = Path.GetFullPath(directory);
        string root = Path.GetPathRoot(full) ?? string.Empty;
        if (full.Length <= root.Length) return full;
        return TrimPath(full);
    }
}
