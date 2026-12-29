using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using JianYa.Core.Engine;

namespace JianYa.Core.Services;

/// <summary>智能压缩的判定结果：等级 + 给用户看的一句话理由。</summary>
public sealed record SmartCompressPlan(int Level, string Reason);

/// <summary>
/// 「智能压缩」判定：按源清单的实际内容决定压缩等级，替代原来固定取设置里的 5。
/// 规则刻意做得少而可解释（自用工具，不搞黑箱）：
///   1) 已压缩内容（图片 / 视频 / 音频 / 压缩包 / Office 文档等）占比 ≥ 70% 且总量 ≥ 2 MB
///      → 等级 0（只打包不压缩），因为再压也压不动，白等时间；
///   2) 7z 且文件数 ≥ 2000、单文件 ≤ 8 MB（典型源码 / 日志 / 网页素材目录）
///      → 等级 7，靠大字典与 solid 换压缩比；
///   3) 存在单个 ≥ 256 MB 的大文件 → 等级不超过 3，避免单线程大字典把整任务拖很久；
///   4) 其余沿用设置里的默认等级。
/// </summary>
public static class SmartCompressPlanner
{
    /// <summary>已经被压缩过的扩展名：再压收益极低。</summary>
    private static readonly HashSet<string> AlreadyCompressed = new(StringComparer.OrdinalIgnoreCase)
    {
        ".jpg", ".jpeg", ".jpe", ".jfif", ".png", ".gif", ".webp", ".heic", ".avif", ".bmp",
        ".mp4", ".m4v", ".mkv", ".avi", ".mov", ".wmv", ".flv", ".mpg", ".mpeg", ".webm", ".rmvb", ".ts",
        ".mp3", ".aac", ".m4a", ".ogg", ".opus", ".flac", ".ape", ".wma",
        ".zip", ".7z", ".rar", ".gz", ".tgz", ".bz2", ".xz", ".zst", ".lz4", ".br", ".lzma", ".cab",
        ".docx", ".xlsx", ".pptx", ".one", ".vsdx",
        ".apk", ".jar", ".epub", ".msi", ".iso", ".wim", ".esd", ".pdf",
    };

    private const long IncompressibleBiasBytes = 2L * 1024 * 1024;
    private const double IncompressibleRatio = 0.7;
    private const int ManySmallFiles = 2000;
    private const long ManySmallFileMaxBytes = 8L * 1024 * 1024;
    private const long HugeFileBytes = 256L * 1024 * 1024;

    public static SmartCompressPlan Plan(IEnumerable<CreateItemSpec> items, string format, int defaultLevel)
    {
        long total = 0;
        long incompressible = 0;
        long maxFile = 0;
        int files = 0;

        if (items != null)
        {
            foreach (CreateItemSpec item in items)
            {
                if (item.IsDirectory) continue;
                long length;
                try
                {
                    var info = new FileInfo(item.DiskPath);
                    if (!info.Exists) continue;
                    length = info.Length;
                }
                catch
                {
                    continue;   // 统计不到的条目直接不计入，不影响压缩本身
                }

                files++;
                total += length;
                if (length > maxFile) maxFile = length;
                if (AlreadyCompressed.Contains(Path.GetExtension(item.DiskPath))) incompressible += length;
            }
        }

        if (files == 0) return new SmartCompressPlan(defaultLevel, "没有可压缩的文件，按默认等级。");

        double ratio = total <= 0 ? 0d : (double)incompressible / total;
        if (total >= IncompressibleBiasBytes && ratio >= IncompressibleRatio)
        {
            return new SmartCompressPlan(0,
                "其中 " + Percent(ratio) + " 是已压缩内容（图片/视频/压缩包等），再压没有收益，改为只打包。");
        }

        if (string.Equals(format, "7z", StringComparison.OrdinalIgnoreCase) &&
            files >= ManySmallFiles && maxFile <= ManySmallFileMaxBytes)
        {
            return new SmartCompressPlan(7,
                "小文件多（" + files + " 个，最大 " + Size(maxFile) + "），用 7z 高等级换压缩比。");
        }

        if (maxFile >= HugeFileBytes)
        {
            return new SmartCompressPlan(Math.Min(defaultLevel, 3),
                "有超大文件（" + Size(maxFile) + "），降低等级缩短耗时。");
        }

        return new SmartCompressPlan(defaultLevel, "内容比较杂，按默认等级。");
    }

    private static string Percent(double value)
        => (value * 100).ToString("0", CultureInfo.InvariantCulture) + "%";

    private static string Size(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= 1024L * 1024) return (bytes / (1024.0 * 1024)).ToString("0.##", CultureInfo.InvariantCulture) + " MB";
        if (bytes >= 1024) return (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB";
        return bytes.ToString(CultureInfo.InvariantCulture) + " B";
    }
}
