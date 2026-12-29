using System.Collections.Generic;
using System.IO;
using System.Windows.Media;
using JianYa.App.Services;
using JianYa.Core.Engine;
using JianYa.Core.Services;

namespace JianYa.App;

/// <summary>包内视图列表行的展示模型。</summary>
public sealed class EntryRow
{
    private ImageSource? _icon16;
    private ImageSource? _icon32;
    private ImageSource? _icon48;
    private ImageSource? _icon256;

    public EntryRow(ArchiveEntry entry)
    {
        Entry = entry;
        string[] segments = SmartExtractPlanner.SplitPath(entry.Path);
        DisplayName = segments.Length > 0 ? segments[^1] : entry.Path;
        Name = DisplayName;
        SizeText = entry.IsDirectory ? string.Empty : Formatting.Size(entry.Size);
        PackedText = entry.IsDirectory ? string.Empty : Formatting.Size(entry.PackedSize);
        ModifiedText = Formatting.Time(entry.Modified);
        // P1-15：「类型」列给文件类型语义（PNG 文件 / 文件夹），压缩方法单独放「压缩方式」列，不再把 Store/Deflate 当类型显示
        TypeText = entry.IsDirectory ? "文件夹" : DescribeFileType(entry.Path);
        MethodText = entry.IsDirectory || string.IsNullOrEmpty(entry.Method) ? string.Empty : entry.Method;
        RatioText = BuildRatioText(entry);
        CrcText = entry.HasCrc && !entry.IsDirectory ? entry.Crc.ToString("X8", System.Globalization.CultureInfo.InvariantCulture) : string.Empty;
        EncryptedText = entry.IsEncrypted && !entry.IsDirectory ? "是" : string.Empty;
        TileInfoText = entry.IsDirectory ? "文件夹" : (string.IsNullOrEmpty(SizeText) ? TypeText : SizeText);
        ContentInfoText = BuildContentInfoText();
    }

    public ArchiveEntry Entry { get; }
    public string DisplayName { get; }
    public string Name { get; }
    public string FullPath => Entry.Path;
    public string SizeText { get; }
    public string PackedText { get; }
    public string ModifiedText { get; }
    /// <summary>文件类型（按扩展名）：如「ZIP 文件」「PNG 文件」「文件夹」。</summary>
    public string TypeText { get; }
    /// <summary>压缩方法（如 Store / Deflate / LZMA2）；目录或未知时为空串。</summary>
    public string MethodText { get; }
    /// <summary>压缩率 = (1 - 压缩后 / 原始大小) * 100%；无意义时为空串。</summary>
    public string RatioText { get; }
    /// <summary>CRC32（8 位大写十六进制）；没有校验值时为空串。</summary>
    public string CrcText { get; }
    /// <summary>条目是否加密（"是" / 空串）。</summary>
    public string EncryptedText { get; }
    /// <summary>平铺视图第二行：大小或「文件夹」。</summary>
    public string TileInfoText { get; }
    /// <summary>内容视图第二行：大小 · 类型 · 修改时间。</summary>
    public string ContentInfoText { get; }

    // 图标走 Windows Shell（与资源管理器一致）：按需取对应尺寸，并按扩展名缓存。
    // 行对象按文件夹缓存复用，这里再做一层惰性字段缓存，虚拟化滚动时属性读取零开销。
    /// <summary>16px 系统小图标：详细信息 / 列表。</summary>
    public ImageSource? Icon16 => _icon16 ??= ShellIconService.Get(Entry.IsDirectory, Entry.Path, 16);
    /// <summary>32px 图标：小图标视图。</summary>
    public ImageSource? Icon32 => _icon32 ??= ShellIconService.Get(Entry.IsDirectory, Entry.Path, 32);
    /// <summary>48px 图标：中图标 / 平铺 / 内容。</summary>
    public ImageSource? Icon48 => _icon48 ??= ShellIconService.Get(Entry.IsDirectory, Entry.Path, 48);
    /// <summary>256px 大图标：大图标 / 超大图标（由 WPF 高质量缩放显示）。</summary>
    public ImageSource? Icon256 => _icon256 ??= ShellIconService.Get(Entry.IsDirectory, Entry.Path, 256);

    private static string DescribeFileType(string path)
    {
        string ext = string.Empty;
        try { ext = Path.GetExtension(path); } catch { }
        if (string.IsNullOrEmpty(ext) || ext == ".") return "文件";
        return ext.TrimStart('.').ToUpperInvariant() + " 文件";
    }

    private string BuildContentInfoText()
    {
        var parts = new List<string>(3);
        if (Entry.IsDirectory) parts.Add("文件夹");
        else if (!string.IsNullOrEmpty(SizeText)) parts.Add(SizeText);
        if (!Entry.IsDirectory && !string.IsNullOrEmpty(TypeText)) parts.Add(TypeText);
        if (!string.IsNullOrEmpty(ModifiedText)) parts.Add(ModifiedText);
        return string.Join("  ·  ", parts);
    }

    private static string BuildRatioText(ArchiveEntry entry)
    {
        if (entry.IsDirectory || entry.Size == 0 || entry.PackedSize == 0) return string.Empty;
        double ratio = (1.0 - (double)entry.PackedSize / entry.Size) * 100.0;
        if (ratio < 0) ratio = 0;
        return ratio.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture) + "%";
    }
}