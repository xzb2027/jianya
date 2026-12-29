using System;
using System.Collections.Generic;
using System.IO;

namespace JianYa.Core.Services;

/// <summary>支持的 22 种压缩包 / 映像格式（与 assets/icons 的图标前缀一一对应）。</summary>
public sealed class FormatInfo
{
    public FormatInfo(string id, string extension, string displayName)
    {
        Id = id;
        Extension = extension;
        DisplayName = displayName;
    }

    /// <summary>图标前缀，如 "zip"、"7z"；分卷压缩的扩展名是 001，图标前缀也是 001（对应 assets/icons/001.ico）。与资源文件名一致。</summary>
    public string Id { get; }
    public string Extension { get; }
    public string DisplayName { get; }
}

public static class FormatCatalog
{
    private static readonly FormatInfo[] AllFormats =
    {
        new("7z", "7z", "7-Zip 压缩包"),
        new("zip", "zip", "ZIP 压缩包"),
        new("rar", "rar", "RAR 压缩包"),
        new("tar", "tar", "TAR 归档"),
        new("gz", "gz", "GZip 压缩文件"),
        new("bz2", "bz2", "BZip2 压缩文件"),
        new("xz", "xz", "XZ 压缩文件"),
        new("zst", "zst", "Zstandard 压缩文件"),
        new("tgz", "tgz", "TGZ 压缩包"),
        new("iso", "iso", "光盘映像"),
        new("pmfx", "pmfx", "PMFX 磁盘映像"),
        new("cab", "cab", "CAB 压缩包"),
        new("wim", "wim", "WIM 映像"),
        new("esd", "esd", "ESD 映像"),
        new("vhd", "vhd", "VHD 虚拟硬盘"),
        new("001", "001", "分卷压缩包"),
        new("apk", "apk", "APK 应用包"),
        new("cbr", "cbr", "CBR 漫画归档"),
        new("cbz", "cbz", "CBZ 漫画归档"),
        new("epub", "epub", "EPUB 电子书"),
        new("jar", "jar", "JAR 归档"),
        new("msi", "msi", "MSI 安装包"),
    };

    public static IReadOnlyList<FormatInfo> Formats => AllFormats;

    public static FormatInfo? FindByExtension(string extension)
    {
        string ext = extension.TrimStart('.').ToLowerInvariant();
        foreach (var f in AllFormats)
        {
            if (f.Extension == ext) return f;
        }
        return null;
    }

    /// <summary>根据文件名找图标前缀；未知返回 "main"。</summary>
    public static string IconIdForFile(string path)
    {
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return "main";
        string id = ext.TrimStart('.').ToLowerInvariant();
        foreach (var f in AllFormats)
        {
            if (f.Extension == id) return f.Id;
        }
        return "main";
    }

    /// <summary>扩展名是否属于支持的压缩包格式。</summary>
    public static bool IsArchiveExtension(string path)
    {
        string ext = Path.GetExtension(path);
        if (string.IsNullOrEmpty(ext)) return false;
        return FindByExtension(ext) != null;
    }

    /// <summary>压缩格式（7z/zip）的显示名。</summary>
    public static string DisplayName(string id)
    {
        var info = FindByExtension(id);
        return info?.DisplayName ?? id;
    }
}