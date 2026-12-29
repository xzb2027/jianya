using System;
using System.Collections.Generic;
using JianYa.Core.Engine;

namespace JianYa.Core.Services;

/// <summary>压缩包目录树里的一个节点：可能是文件、显式目录条目，也可能是根据文件路径补出来的隐式文件夹。</summary>
public sealed class ArchiveTreeNode
{
    private readonly List<ArchiveTreeNode> _children = new();
    private readonly Dictionary<string, ArchiveTreeNode> _directories = new(StringComparer.Ordinal);

    internal ArchiveTreeNode(string name, string path, bool isDirectory, ArchiveEntry entry, ArchiveTreeNode? parent)
    {
        Name = name;
        Path = path;
        IsDirectory = isDirectory;
        Entry = entry;
        Parent = parent;
    }

    public string Name { get; }

    /// <summary>压缩包内的规范路径（'\' 分隔，不带首尾斜杠）；根节点为空串。</summary>
    public string Path { get; }

    public bool IsDirectory { get; }

    public ArchiveEntry Entry { get; internal set; }

    public ArchiveTreeNode? Parent { get; }

    public bool IsRoot => Parent == null;

    public IReadOnlyList<ArchiveTreeNode> Children => _children;

    internal ArchiveTreeNode GetOrAddDirectory(string name, string fullPath)
    {
        if (_directories.TryGetValue(name, out ArchiveTreeNode? existing)) return existing;
        var child = new ArchiveTreeNode(name, fullPath, true, ArchiveFolderTree.CreateSyntheticDirectory(fullPath), this);
        _directories[name] = child;
        _children.Add(child);
        return child;
    }

    internal void AddFile(ArchiveTreeNode file) => _children.Add(file);

    internal void SortRecursive()
    {
        _children.Sort(static (a, b) =>
        {
            int dir = b.IsDirectory.CompareTo(a.IsDirectory);
            if (dir != 0) return dir;
            int byName = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            if (byName != 0) return byName;
            return StringComparer.Ordinal.Compare(a.Name, b.Name);
        });
        foreach (ArchiveTreeNode child in _children)
        {
            if (child.IsDirectory) child.SortRecursive();
        }
    }
}

/// <summary>
/// 把压缩包条目列表按原始路径还原成目录树。兼容没有单独目录条目的压缩包（用文件路径补出文件夹）。
/// 浏览界面只展示当前文件夹的直接子项；目录优先、再按名称排序。
/// </summary>
public sealed class ArchiveFolderTree
{
    private readonly Dictionary<string, ArchiveTreeNode> _directories;

    private ArchiveFolderTree(ArchiveTreeNode root, Dictionary<string, ArchiveTreeNode> directories)
    {
        Root = root;
        _directories = directories;
    }

    public ArchiveTreeNode Root { get; }

    public static ArchiveFolderTree Build(IReadOnlyList<ArchiveEntry>? entries)
    {
        var root = new ArchiveTreeNode(string.Empty, string.Empty, true, CreateSyntheticDirectory(string.Empty), null);
        var directories = new Dictionary<string, ArchiveTreeNode>(StringComparer.Ordinal) { [string.Empty] = root };

        if (entries != null)
        {
            foreach (ArchiveEntry entry in entries)
            {
                if (entry.IsAnti) continue;
                string[] segments = SmartExtractPlanner.SplitPath(entry.Path);
                if (segments.Length == 0) continue;

                ArchiveTreeNode parent = root;
                string currentPath = string.Empty;
                for (int i = 0; i < segments.Length - 1; i++)
                {
                    currentPath = string.IsNullOrEmpty(currentPath) ? segments[i] : currentPath + "\\" + segments[i];
                    ArchiveTreeNode child = parent.GetOrAddDirectory(segments[i], currentPath);
                    directories[currentPath] = child;
                    parent = child;
                }

                string leafPath = string.IsNullOrEmpty(currentPath)
                    ? segments[^1]
                    : currentPath + "\\" + segments[^1];

                if (entry.IsDirectory)
                {
                    ArchiveTreeNode dir = parent.GetOrAddDirectory(segments[^1], leafPath);
                    directories[leafPath] = dir;
                    dir.Entry = NormalizeEntry(entry, leafPath, isDirectory: true);
                }
                else
                {
                    parent.AddFile(new ArchiveTreeNode(
                        segments[^1], leafPath, false, NormalizeEntry(entry, leafPath, isDirectory: false), parent));
                }
            }
        }

        root.SortRecursive();
        return new ArchiveFolderTree(root, directories);
    }

    /// <summary>按包内路径查找文件夹；找不到返回 null。</summary>
    public ArchiveTreeNode? FindFolder(string? path)
    {
        string normalized = SmartExtractPlanner.NormalizePath(path);
        return _directories.TryGetValue(normalized, out ArchiveTreeNode? node) ? node : null;
    }

    internal static ArchiveEntry CreateSyntheticDirectory(string fullPath)
    {
        return new ArchiveEntry(
            index: -1,
            path: fullPath,
            method: string.Empty,
            isDirectory: true,
            isEncrypted: false,
            isAnti: false,
            hasCrc: false,
            crc: 0,
            size: 0,
            packedSize: 0,
            modified: null,
            attributes: 0x10);
    }

    private static ArchiveEntry NormalizeEntry(ArchiveEntry entry, string normalizedPath, bool isDirectory)
    {
        if (string.Equals(entry.Path, normalizedPath, StringComparison.Ordinal) && entry.IsDirectory == isDirectory)
            return entry;
        return new ArchiveEntry(
            entry.Index,
            normalizedPath,
            entry.Method,
            isDirectory,
            entry.IsEncrypted,
            entry.IsAnti,
            entry.HasCrc,
            entry.Crc,
            entry.Size,
            entry.PackedSize,
            entry.Modified,
            entry.Attributes);
    }
}