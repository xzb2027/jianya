using System.Collections.Generic;

namespace JianYa.Core.Settings;

/// <summary>用户设置（绿色版保存在程序目录 config\settings.json；安装到受保护目录时自动保存到 %LOCALAPPDATA%\JianYa\config\settings.json；只有点「保存」才落盘）。</summary>
public sealed class AppSettings
{
    // ---- 常规 ----
    /// <summary>界面主题：system（跟随系统，浅色=纯净素白/深色=深邃暗黑）/ white（纯净素白）/ yellow（护眼米黄）/ green（淡豆沙绿）/ chinared（淡中国红）/ purple（沉敛暗紫）/ black（深邃暗黑）/ inkgreen（墨绿护眼）；兼容旧值 light / dark。</summary>
    public string Theme { get; set; } = "system";
    /// <summary>默认压缩等级 0..9（主流默认 5 = 标准）。</summary>
    public int DefaultCompressionLevel { get; set; } = 5;
    public string DefaultFormat { get; set; } = "7z";
    /// <summary>默认分卷大小（字节），0 = 不分卷。</summary>
    public long DefaultVolumeBytes { get; set; } = 0;
    /// <summary>主界面包内视图默认模式：xlarge / large / medium / small / list / details / tiles / content（对齐资源管理器 8 种视图）。</summary>
    public string ViewMode { get; set; } = "details";

    public static readonly string[] ViewModes =
    {
        "xlarge", "large", "medium", "small", "list", "details", "tiles", "content",
    };

    /// <summary>详细信息视图显示的列（key 见 DetailColumnKeys；名称列始终显示）。</summary>
    public List<string> DetailColumns { get; set; } = new(DefaultDetailColumns);

    public static readonly string[] DetailColumnKeys =
    {
        "name", "size", "packed", "ratio", "type", "method", "modified", "crc", "encrypted",
    };

    public static readonly string[] DefaultDetailColumns =
    {
        "name", "size", "packed", "type", "modified",
    };

    // ---- 解压 ----
    /// <summary>0 覆盖 / 1 跳过 / 2 自动重命名（默认，R1 拍板）/ 3 仅较新时覆盖 / 4 逐项询问。</summary>
    public int OverwritePolicy { get; set; } = 2;
    public bool KeepDirectoryStructure { get; set; } = true;
    public bool OpenFolderAfterExtract { get; set; } = false;
    /// <summary>解压完成后显示完成提示（关 = 完成后自动关闭进度框）。</summary>
    public bool ShowCompletionTip { get; set; } = true;

    // ---- 压缩 ----
    public bool EncryptNames { get; set; } = false;
    /// <summary>高级压缩完成后是否显示最终压缩包（分卷时逐卷）的哈希值。</summary>
    public bool ShowHashAfterCompress { get; set; } = false;
    /// <summary>压缩后哈希算法 key：SHA256 / SHA512 / SHA1 / MD5（默认 SHA256）。</summary>
    public string HashAlgorithm { get; set; } = "SHA256";

    // ---- 右键菜单 ----
    public List<string> EnabledContextItems { get; set; } = new()
    {
        "extract_to", "extract_here", "extract_delete",
        "smart_extract", "smart_extract_delete",
        "compress_zip", "compress_zip_delete",
        "compress_7z", "compress_7z_delete",
        "advanced_compress",
    };
    public bool CascadeContextMenu { get; set; } = false;
    public bool HideContextMenu { get; set; } = false;

    // ---- 文件关联 ----
    public List<string> AssociatedExtensions { get; set; } = new();

    public AppSettings Clone()
    {
        return new AppSettings
        {
            Theme = Theme,
            DefaultCompressionLevel = DefaultCompressionLevel,
            DefaultFormat = DefaultFormat,
            DefaultVolumeBytes = DefaultVolumeBytes,
            ViewMode = ViewMode,
            DetailColumns = new List<string>(DetailColumns),
            OverwritePolicy = OverwritePolicy,
            KeepDirectoryStructure = KeepDirectoryStructure,
            OpenFolderAfterExtract = OpenFolderAfterExtract,
            ShowCompletionTip = ShowCompletionTip,
            EncryptNames = EncryptNames,
            ShowHashAfterCompress = ShowHashAfterCompress,
            HashAlgorithm = HashAlgorithm,
            EnabledContextItems = new List<string>(EnabledContextItems),
            CascadeContextMenu = CascadeContextMenu,
            HideContextMenu = HideContextMenu,
            AssociatedExtensions = new List<string>(AssociatedExtensions),
        };
    }
}