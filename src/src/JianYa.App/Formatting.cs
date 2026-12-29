using System;
using System.IO;

namespace JianYa.App;

/// <summary>界面展示用的格式化小工具（纯函数，无状态）。</summary>
internal static class Formatting
{
    private static readonly string[] SizeUnits = { "KB", "MB", "GB", "TB", "PB" };

    /// <summary>把字节数转成 "1.23 MB" 这类短文本。0 显示为 "0 B"。</summary>
    public static string Size(ulong bytes)
    {
        if (bytes < 1024) return bytes.ToString(System.Globalization.CultureInfo.InvariantCulture) + " B";
        double value = bytes;
        int unit = -1;
        do
        {
            value /= 1024.0;
            unit++;
        }
        while (value >= 1024.0 && unit < SizeUnits.Length - 1);

        string format = value >= 100 ? "0" : (value >= 10 ? "0.0" : "0.00");
        return value.ToString(format, System.Globalization.CultureInfo.InvariantCulture) + " " + SizeUnits[unit];
    }

    /// <summary>进度速度文本："12.3 MB/s"；无有效速度显示 "0 B/s"。</summary>
    public static string Speed(double bytesPerSecond)
    {
        if (double.IsNaN(bytesPerSecond) || double.IsInfinity(bytesPerSecond) || bytesPerSecond <= 0.5)
            return "0 B/s";
        return Size((ulong)Math.Round(bytesPerSecond)) + "/s";
    }

    /// <summary>用时 / 剩余时间：不足 1 小时显示 mm:ss，达到 1 小时显示 h:mm:ss。</summary>
    public static string Duration(TimeSpan time)
    {
        if (time < TimeSpan.Zero) time = TimeSpan.Zero;
        long totalSeconds = (long)time.TotalSeconds;
        long hours = totalSeconds / 3600;
        long minutes = totalSeconds % 3600 / 60;
        long seconds = totalSeconds % 60;
        return hours > 0
            ? hours.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + minutes.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ":" + seconds.ToString("00", System.Globalization.CultureInfo.InvariantCulture)
            : minutes.ToString("00", System.Globalization.CultureInfo.InvariantCulture) + ":" + seconds.ToString("00", System.Globalization.CultureInfo.InvariantCulture);
    }

    /// <summary>修改时间显示格式；null 显示为空串。</summary>
    public static string Time(DateTime? time)
    {
        return time.HasValue
            ? time.Value.ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture)
            : string.Empty;
    }

    /// <summary>保留路径末尾的关键部分，前面用省略号截断（用于状态栏进度文字）。</summary>
    public static string Ellipsize(string text, int maxLength)
    {
        if (maxLength <= 1) return text.Length <= maxLength ? text : string.Empty;
        if (text.Length <= maxLength) return text;
        return "…" + text.Substring(text.Length - (maxLength - 1));
    }

    /// <summary>
    /// 为「解压到同名文件夹」生成建议文件夹名：
    /// app.tar.gz → app；archive.zip → archive；没有主文件名时回退到「解压结果」。
    /// </summary>
    public static string StemForNewFolder(string archivePath)
    {
        string name = Path.GetFileName(archivePath);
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

    /// <summary>压缩等级 0..9 的中文名称（与设置页下拉一致）。</summary>
    public static string LevelName(int level)
    {
        switch (level)
        {
            case 0: return "仅存储";
            case 1: return "最快";
            case 3: return "较快";
            case 5: return "标准";
            case 7: return "较好";
            case 9: return "极限";
            default: return "自定义（" + level + "）";
        }
    }

    /// <summary>分卷大小显示：0 = 不分卷。</summary>
    public static string VolumeName(long bytes)
    {
        if (bytes <= 0) return "不分卷";
        return Size((ulong)bytes);
    }
}