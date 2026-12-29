using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JianYa.Core.Engine;

namespace JianYa.Core.Services;

/// <summary>
/// 解压安全护栏（最小集，应用在写盘之前和写盘过程中）：
/// 1) 路径规范化并拒绝绝对路径、UNC、盘符、冒号（ADS）、".."、保留设备名等越界路径；
/// 2) 拒绝符号链接 / 重解析点条目，也拒绝写入目标目录里已有的符号链接或重解析点；
/// 3) 解压前按声明总量检查目标磁盘可用空间并预留安全余量；
/// 4) 解压过程中由进度回调监控实际字节数，超过安全上限立即熔断（释放临时文件由原生层负责）。
/// 这里不做压缩比一刀切，也不做病毒扫描；只兜住路径越界、链接逃逸和写满磁盘三类风险。
/// </summary>
public static class ExtractSafetyGuard
{
    /// <summary>FILE_ATTRIBUTE_REPARSE_POINT：Windows 重解析点（符号链接、目录联接、挂载点等）。</summary>
    public const uint AttributeReparsePoint = 0x400;
    /// <summary>7-Zip 把 Unix 文件模式放在属性高 16 位时，会同时置这个扩展标记。</summary>
    public const uint AttributeUnixExtension = 0x8000;

    private const uint UnixFileTypeMask = 0xF000;
    private const uint UnixSymbolicLink = 0xA000;

    /// <summary>单次解压允许处理的条目上限，防止超大目录表把界面/磁盘拖垮。</summary>
    public const int MaxEntryCount = 200_000;

    /// <summary>实际写出超过声明总量多少后判定为异常（给“头部未记录大小”等正常情况留余量）。</summary>
    public const ulong OvershootAllowanceBytes = 64UL * 1024 * 1024;

    private const long ReserveCapBytes = 1L << 30;

    /// <summary>一次解压的安全计划：由 <see cref="BuildPlan"/> 生成，供解压过程做熔断上限。</summary>
    public sealed class Plan
    {
        public Plan(
            int selectedFileCount,
            ulong declaredBytes,
            ulong stopAfterBytes,
            long? allowedDiskBytes,
            IReadOnlyList<string> normalizedPaths)
        {
            SelectedFileCount = selectedFileCount;
            DeclaredBytes = declaredBytes;
            StopAfterBytes = stopAfterBytes;
            AllowedDiskBytes = allowedDiskBytes;
            NormalizedPaths = normalizedPaths;
        }

        public int SelectedFileCount { get; }

        /// <summary>选中条目声明的解压后总字节数（累加超过 ulong 上限时饱和为 ulong.MaxValue）。</summary>
        public ulong DeclaredBytes { get; }

        /// <summary>解压过程中实际字节数超过此值立即中止。</summary>
        public ulong StopAfterBytes { get; }

        /// <summary>目标磁盘扣除安全余量后的可用上限；无法读取磁盘信息时为 null。</summary>
        public long? AllowedDiskBytes { get; }

        /// <summary>选中条目的规范化相对路径（'\' 分隔），用于目标目录既有链接检查与测试。</summary>
        public IReadOnlyList<string> NormalizedPaths { get; }
    }

    /// <summary>检查解压前是否安全；不安全时抛 <see cref="JianYaException"/>，消息直接可展示。</summary>
    public static async Task<Plan?> EnsureSafeAsync(IArchiveEngine engine, ExtractRequest request, CancellationToken cancellationToken)
    {
        ArchiveListing listing;
        try
        {
            listing = await engine.ListAsync(request.ArchivePath, request.Password, cancellationToken).ConfigureAwait(false);
        }
        catch (JianYaException ex) when (ex.Code is JianYaErrorCode.PasswordRequired or JianYaErrorCode.WrongPassword)
        {
            // 加密包在拿到正确密码前无法列目录：放行到后面的密码处理/只读校验；
            // 真正能列目录后，解压前仍会生成完整安全计划。
            return null;
        }
        // 其他解析/结构类异常不再静默放行：列不出目录就拒绝进入解压，避免熔断与空间检查被跳过（fail-closed）。
        return BuildPlan(listing, request);
    }

    /// <summary>根据列目录结果和本次请求生成安全计划并执行全部解压前检查。</summary>
    public static Plan BuildPlan(ArchiveListing listing, ExtractRequest request)
    {
        ArgumentNullException.ThrowIfNull(listing);
        ArgumentNullException.ThrowIfNull(request);

        HashSet<int>? selected = null;
        if (request.Indices != null && request.Indices.Count > 0)
        {
            selected = new HashSet<int>(request.Indices);
        }

        var paths = new List<string>();
        // NTFS 路径大小写不敏感：两条仅大小写不同（或同名）的条目会落到同一个磁盘路径、后写的静默覆盖先写的。
        // 按规范化后的路径做大小写不敏感查重，发现冲突直接拒绝（fail-closed），不让用户拿到不可预期的内容。
        var seenPaths = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int fileCount = 0;
        ulong declaredBytes = 0;

        foreach (ArchiveEntry entry in listing.Entries)
        {
            if (entry.IsAnti) continue;
            if (selected != null && !selected.Contains(entry.Index)) continue;

            if (IsLinkOrReparse(entry.Attributes))
            {
                throw Unsafe("压缩包包含符号链接或重解析点条目（" + DisplayPath(entry.Path) +
                             "），已拒绝解压，未写入任何文件。");
            }

            if (!TryNormalizeEntryPath(entry.Path, request.KeepDirectoryStructure, out string relative, out string reason))
            {
                throw Unsafe("压缩包包含不安全的路径“" + DisplayPath(entry.Path) + "”（" + reason +
                             "），已拒绝解压，未写入任何文件。");
            }

            if (seenPaths.TryGetValue(relative, out string? firstRaw))
            {
                throw Unsafe("压缩包内存在大小写冲突（或同名）的重复路径“" + DisplayPath(firstRaw) + "”与“" +
                             DisplayPath(entry.Path) + "”，在 Windows 上会互相覆盖，已拒绝解压，未写入任何文件。");
            }
            seenPaths[relative] = entry.Path;

            paths.Add(relative);
            if (!entry.IsDirectory)
            {
                fileCount++;
                declaredBytes = SaturatingAdd(declaredBytes, entry.Size);
            }
        }

        if (fileCount > MaxEntryCount)
        {
            throw Unsafe("压缩包内文件条目过多（" + fileCount + " 个，安全上限 " + MaxEntryCount +
                         " 个），已拒绝解压，未写入任何文件。");
        }

        string destinationRoot;
        try
        {
            destinationRoot = Path.GetFullPath(request.DestinationDirectory);
        }
        catch (Exception ex)
        {
            throw new JianYaException(JianYaErrorCode.InvalidArgument, "目标文件夹路径无效：" + ex.Message);
        }

        string containmentRoot = destinationRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) +
                                 Path.DirectorySeparatorChar;
        foreach (string relative in paths)
        {
            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(destinationRoot, relative));
            }
            catch (Exception ex)
            {
                throw Unsafe("压缩包内路径无法规范化（" + DisplayPath(relative) + "）：" + ex.Message);
            }
            if (!full.StartsWith(containmentRoot, StringComparison.OrdinalIgnoreCase))
            {
                throw Unsafe("压缩包内路径越出目标目录（" + DisplayPath(relative) + "），已拒绝解压，未写入任何文件。");
            }
        }

        ValidateNoExistingReparsePoints(destinationRoot, paths);

        long? allowedDiskBytes = null;
        if (TryGetAvailableFreeBytes(destinationRoot, out long freeBytes))
        {
            long reserve = Math.Min(ReserveCapBytes, freeBytes / 4);
            long allowed = Math.Max(0L, freeBytes - reserve);
            allowedDiskBytes = allowed;
            if (declaredBytes > (ulong)allowed)
            {
                throw Unsafe("目标磁盘可用空间不足：解压需要约 " + FormatBytes(declaredBytes) +
                             "，可用 " + FormatBytes((ulong)freeBytes) +
                             "（需预留 " + FormatBytes((ulong)(freeBytes - allowed)) +
                             " 安全余量，实际可用上限 " + FormatBytes((ulong)allowed) +
                             "）。已取消解压，未写入任何文件。");
            }
        }

        ulong stopAfter = SaturatingAdd(declaredBytes, OvershootAllowanceBytes);
        if (allowedDiskBytes.HasValue && stopAfter > (ulong)allowedDiskBytes.Value)
        {
            stopAfter = (ulong)allowedDiskBytes.Value;
        }

        return new Plan(fileCount, declaredBytes, stopAfter, allowedDiskBytes, paths);
    }

    /// <summary>解压前独立的磁盘空间提示（供界面在弹出进度框前先拦一道，规则与 <see cref="BuildPlan"/> 一致）。</summary>
    public static bool CheckDiskSpace(ulong requiredBytes, string destination, out string? error)
    {
        error = null;
        if (!TryGetAvailableFreeBytes(destination, out long freeBytes)) return true;

        long reserve = Math.Min(ReserveCapBytes, freeBytes / 4);
        long allowed = Math.Max(0L, freeBytes - reserve);
        if (requiredBytes <= (ulong)allowed) return true;

        error = "目标磁盘剩余空间不足：\n\n" +
                "需要约 " + FormatBytes(requiredBytes) + "\n" +
                "可用 " + FormatBytes((ulong)freeBytes) + "\n" +
                "需预留安全余量 " + FormatBytes((ulong)(freeBytes - allowed)) + "\n\n" +
                "请清理磁盘或更换解压位置后再试。";
        return false;
    }

    /// <summary>条目属性是否表示符号链接或 Windows 重解析点。</summary>
    public static bool IsLinkOrReparse(uint attributes)
    {
        if ((attributes & AttributeReparsePoint) != 0) return true;
        if ((attributes & AttributeUnixExtension) != 0 &&
            ((attributes >> 16) & UnixFileTypeMask) == UnixSymbolicLink)
        {
            return true;
        }
        return false;
    }

    /// <summary>
    /// 校验并规范化单个包内路径。拒绝：空路径、绝对路径/UNC、盘符或冒号（ADS）、".."、
    /// 只含空格/点的段、Windows 保留设备名（CON/PRN/AUX/NUL/COM1-9/LPT1-9）。
    /// 其余非法字符沿用原生层规则替换为 '_'，尾部空格/点去掉；keepStructure=false 时只保留最后一段。
    /// </summary>
    public static bool TryNormalizeEntryPath(string? raw, bool keepStructure, out string relativePath, out string error)
    {
        relativePath = string.Empty;
        error = string.Empty;

        if (string.IsNullOrEmpty(raw))
        {
            error = "路径为空";
            return false;
        }
        if (raw.IndexOf('\0') >= 0)
        {
            error = "包含空字符";
            return false;
        }
        if (raw.IndexOf('\uF05C') >= 0)
        {
            // 7-Zip 会把 ZIP 里非标准的反斜杠转义成 U+F05C，常见于 Windows 风格的路径穿越样本；
            // 直接拒绝，避免在目标目录里生成带私有区字符的怪异文件名。
            error = "包含异常路径分隔符";
            return false;
        }
        if (raw[0] == '/' || raw[0] == '\\')
        {
            error = "绝对路径或 UNC 路径";
            return false;
        }
        if (raw.IndexOf(':') >= 0)
        {
            error = "包含盘符或冒号（数据流）";
            return false;
        }

        string[] rawSegments = raw.Split('/', '\\');
        var segments = new List<string>(rawSegments.Length);
        foreach (string segment in rawSegments)
        {
            if (segment.Length == 0 || segment == ".") continue;
            if (segment == "..")
            {
                error = "包含上级目录引用（..）";
                return false;
            }

            string trimmed = segment.TrimEnd(' ', '.');
            if (trimmed.Length == 0)
            {
                error = "段名只由空格或点组成";
                return false;
            }
            if (trimmed == ".")
            {
                // 形如 ". " 的段等价于当前目录，忽略。
                continue;
            }
            if (trimmed == "..")
            {
                error = "包含上级目录引用（..）";
                return false;
            }

            var clean = new StringBuilder(trimmed.Length);
            foreach (char c in trimmed)
            {
                if (c < 0x20 || c == '<' || c == '>' || c == ':' || c == '"' ||
                    c == '|' || c == '?' || c == '*')
                {
                    clean.Append('_');
                }
                else
                {
                    clean.Append(c);
                }
            }
            string name = clean.ToString().TrimEnd(' ', '.');
            if (name.Length == 0)
            {
                error = "段名为空";
                return false;
            }
            if (IsReservedDeviceName(name))
            {
                error = "使用 Windows 保留设备名";
                return false;
            }
            segments.Add(name);
        }

        if (segments.Count == 0)
        {
            error = "路径为空";
            return false;
        }

        if (!keepStructure)
        {
            string leaf = segments[segments.Count - 1];
            segments.Clear();
            segments.Add(leaf);
        }

        relativePath = string.Join("\\", segments);
        return true;
    }

    /// <summary>读取目标盘可用空间；网络路径/未就绪磁盘读不到时返回 false。</summary>
    public static bool TryGetAvailableFreeBytes(string destination, out long freeBytes)
    {
        freeBytes = 0;
        try
        {
            string full = Path.GetFullPath(destination);
            string? root = Path.GetPathRoot(full);
            if (string.IsNullOrEmpty(root)) return false;
            var drive = new DriveInfo(root);
            if (!drive.IsReady) return false;
            freeBytes = Math.Max(0L, drive.AvailableFreeSpace);
            return true;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>测试和诊断用：按当前熔断规则判断某次进度是否已经越线。</summary>
    public static bool IsOverFuse(ulong completedBytes, ulong stopAfterBytes) => completedBytes > stopAfterBytes;

    private static void ValidateNoExistingReparsePoints(string destinationRoot, IReadOnlyList<string> relativePaths)
    {
        // 目标目录自身如果是符号链接 / 目录联接（junction），写入会被重定向到链接目标，直接拒绝
        if (Directory.Exists(destinationRoot))
        {
            FileAttributes rootAttributes;
            try
            {
                rootAttributes = File.GetAttributes(destinationRoot);
            }
            catch (Exception ex)
            {
                throw Unsafe("无法检查目标目录“" + DisplayPath(destinationRoot) + "”：" + ex.Message);
            }
            if ((rootAttributes & FileAttributes.ReparsePoint) != 0)
            {
                throw Unsafe("目标目录本身是符号链接或重解析点（目录联接），已拒绝解压，未写入任何文件。");
            }
        }

        if (relativePaths.Count == 0 || !Directory.Exists(destinationRoot)) return;

        var checkedDirectories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var checkedLeaves = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string relative in relativePaths)
        {
            string[] segments = relative.Split('\\');
            string current = destinationRoot;
            for (int i = 0; i < segments.Length; i++)
            {
                current = Path.Combine(current, segments[i]);
                bool isLeaf = i == segments.Length - 1;
                HashSet<string> cache = isLeaf ? checkedLeaves : checkedDirectories;
                if (!cache.Add(current)) continue;

                FileAttributes attrs;
                try
                {
                    attrs = File.GetAttributes(current);
                }
                catch (FileNotFoundException)
                {
                    continue;
                }
                catch (DirectoryNotFoundException)
                {
                    continue;
                }
                catch (Exception ex)
                {
                    throw Unsafe("无法检查目标目录中的已有路径“" + DisplayPath(relative) + "”：" + ex.Message);
                }

                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    throw Unsafe("目标目录中的“" + DisplayPath(relative) + "”是符号链接或重解析点，已拒绝解压，未写入任何文件。");
                }
                if (!isLeaf && (attrs & FileAttributes.Directory) == 0)
                {
                    // 上级位置被普通文件占用，后续写入会失败，但不会越界；交给原生层报创建失败即可。
                    break;
                }
            }
        }
    }

    private static bool IsReservedDeviceName(string segment)
    {
        string stem = segment;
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
        if (stem.Length == 4 &&
            (stem.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
             stem.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
            stem[3] >= '1' && stem[3] <= '9')
        {
            return true;
        }
        return false;
    }

    private static ulong SaturatingAdd(ulong left, ulong right)
    {
        if (ulong.MaxValue - left < right) return ulong.MaxValue;
        return left + right;
    }

    private static string DisplayPath(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        return path.Length <= 120 ? path : path.Substring(0, 117) + "...";
    }

    private static JianYaException Unsafe(string message)
        => new JianYaException(JianYaErrorCode.OperationFailed, message);

    private static string FormatBytes(ulong bytes) => FormatSize(bytes);

    /// <summary>把字节数转成界面可读的短文本。</summary>
    public static string FormatSize(ulong bytes)
    {
        string[] units = { "B", "KB", "MB", "GB", "TB", "PB" };
        double value = bytes;
        int unit = 0;
        while (value >= 1024d && unit < units.Length - 1)
        {
            value /= 1024d;
            unit++;
        }
        if (unit == 0) return bytes.ToString(CultureInfo.InvariantCulture) + " B";
        return value.ToString("0.##", CultureInfo.InvariantCulture) + " " + units[unit];
    }
}