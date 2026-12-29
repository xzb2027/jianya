using System;
using System.Collections.Generic;

namespace JianYa.Core.Engine;

/// <summary>压缩包级信息。</summary>
public sealed class ArchiveInfo
{
    public ArchiveInfo(
        string format,
        ulong physicalSize,
        ulong headersSize,
        ulong totalSize,
        int itemCount,
        bool isSolid,
        bool isEncrypted)
    {
        Format = format;
        PhysicalSize = physicalSize;
        HeadersSize = headersSize;
        TotalSize = totalSize;
        ItemCount = itemCount;
        IsSolid = isSolid;
        IsEncrypted = isEncrypted;
    }

    /// <summary>命中的 7-Zip 格式处理器名，如 "7z"、"Zip"。</summary>
    public string Format { get; }

    /// <summary>压缩包文件自身大小（字节）。</summary>
    public ulong PhysicalSize { get; }

    /// <summary>头部 / 索引大小，未知为 0。</summary>
    public ulong HeadersSize { get; }

    /// <summary>所有非目录条目解压后大小之和（字节）。</summary>
    public ulong TotalSize { get; }

    public int ItemCount { get; }

    public bool IsSolid { get; }

    /// <summary>含加密头部或任一加密条目。</summary>
    public bool IsEncrypted { get; }
}

/// <summary>压缩包内的一个条目（只读快照）。</summary>
public sealed class ArchiveEntry
{
    public ArchiveEntry(
        int index,
        string path,
        string method,
        bool isDirectory,
        bool isEncrypted,
        bool isAnti,
        bool hasCrc,
        uint crc,
        ulong size,
        ulong packedSize,
        DateTime? modified,
        uint attributes)
    {
        Index = index;
        Path = path;
        Method = method;
        IsDirectory = isDirectory;
        IsEncrypted = isEncrypted;
        IsAnti = isAnti;
        HasCrc = hasCrc;
        Crc = crc;
        Size = size;
        PackedSize = packedSize;
        Modified = modified;
        Attributes = attributes;
    }

    /// <summary>条目在压缩包内的序号（0 起，与 7-Zip 的 index 一致）。</summary>
    public int Index { get; }

    /// <summary>压缩包内记录的相对路径，'\' 分隔。</summary>
    public string Path { get; }

    /// <summary>压缩方法名，未知为空串。</summary>
    public string Method { get; }

    public bool IsDirectory { get; }

    public bool IsEncrypted { get; }

    /// <summary>7-Zip 的 "anti-item"（删除标记），极少见。</summary>
    public bool IsAnti { get; }

    public bool HasCrc { get; }

    public uint Crc { get; }

    /// <summary>解压后大小（字节）；目录为 0。</summary>
    public ulong Size { get; }

    /// <summary>压缩后大小（字节），未知为 0。</summary>
    public ulong PackedSize { get; }

    /// <summary>修改时间（本地时间），未知为 null。</summary>
    public DateTime? Modified { get; }

    /// <summary>Windows 文件属性位，未知为 0。</summary>
    public uint Attributes { get; }
}

/// <summary>一次列目录的结果。</summary>
public sealed class ArchiveListing
{
    public ArchiveListing(ArchiveInfo info, IReadOnlyList<ArchiveEntry> entries)
    {
        Info = info;
        Entries = entries;
    }

    public ArchiveInfo Info { get; }

    /// <summary>按压缩包内原始顺序排列的条目。</summary>
    public IReadOnlyList<ArchiveEntry> Entries { get; }
}