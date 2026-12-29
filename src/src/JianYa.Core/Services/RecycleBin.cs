using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using Microsoft.Win32;

namespace JianYa.Core.Services;

/// <summary>
/// 把文件/文件夹移入回收站（可恢复），不含任何永久删除降级：
/// 1) 操作前硬校验：源路径必须全部在本机固定磁盘、NTFS、未启用 NoRecycleFiles 组策略、卷未设置 NukeOnDelete；
///    任一项无法确认或明确禁用，直接拒绝并保留源文件；
/// 2) 使用 IFileOperation + FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE 在独立 STA 线程执行，只允许回收；
/// 3) 系统拒绝/操作被中止/结束后仍有源文件残留时返回 false，源文件保留并给出原因；
/// 4) 回收站容量硬闸：超过该卷回收站容量上限的项，IFileOperation + FOFX_RECYCLEONDELETE 会“成功”执行但直接永久删除
///    （不弹确认、不进回收站，实测 5MB 上限卷上 5MB+64KB 的文件被静默永久删除）。因此执行前按
///    「卷回收站上限 - 当前回收站占用」核对本批总大小，放不下就整批拒绝、源文件保持原位。
/// </summary>
public static class RecycleBin
{
    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_ALLOWUNDO = 0x0040;
    private const uint FOF_NOERRORUI = 0x0400;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint COINIT_DISABLE_OLE1DDE = 0x4;
    private const uint DriveFixed = 3;

    private const string FileOperationClsid = "3ad05575-8857-4850-9277-11b85bdb8e09";
    private static readonly Guid ShellItemIid = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [ComImport]
    [Guid("947aab5f-0a5c-4c13-b4d6-4bf7836fc9f8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IFileOperation
    {
        [PreserveSig] int Advise(IntPtr pfops, out uint pdwCookie);
        [PreserveSig] int Unadvise(uint dwCookie);
        [PreserveSig] int SetOperationFlags(uint dwOperationFlags);
        [PreserveSig] int SetProgressMessage([MarshalAs(UnmanagedType.LPWStr)] string pszMessage);
        [PreserveSig] int SetProgressDialog(IntPtr popd);
        [PreserveSig] int SetProperties(IntPtr pproparray);
        [PreserveSig] int SetOwnerWindow(IntPtr hwndOwner);
        [PreserveSig] int ApplyPropertiesToItem(IntPtr psiItem);
        [PreserveSig] int ApplyPropertiesToItems(IntPtr punkItems);
        [PreserveSig] int RenameItem(IntPtr psiItem, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int RenameItems(IntPtr pUnkItems, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName);
        [PreserveSig] int MoveItem(IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszNewName, IntPtr pfopsItem);
        [PreserveSig] int MoveItems(IntPtr punkItems, IntPtr psiDestinationFolder);
        [PreserveSig] int CopyItem(IntPtr psiItem, IntPtr psiDestinationFolder, [MarshalAs(UnmanagedType.LPWStr)] string pszCopyName, IntPtr pfopsItem);
        [PreserveSig] int CopyItems(IntPtr punkItems, IntPtr psiDestinationFolder);
        [PreserveSig] int DeleteItem(IntPtr psiItem, IntPtr pfopsItem);
        [PreserveSig] int DeleteItems(IntPtr punkItems);
        [PreserveSig] int NewItem(IntPtr psiDestinationFolder, uint dwFileAttributes, [MarshalAs(UnmanagedType.LPWStr)] string pszName, [MarshalAs(UnmanagedType.LPWStr)] string? pszTemplateName, IntPtr pfopsItem);
        [PreserveSig] int PerformOperations();
        [PreserveSig] int GetAnyOperationsAborted([MarshalAs(UnmanagedType.Bool)] out bool pfAnyOperationsAborted);
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumePathNameW(
        string lpszFileName, StringBuilder lpszVolumePathName, int cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeNameForVolumeMountPointW(
        string lpszVolumeMountPoint, StringBuilder lpszVolumeName, int cchBufferLength);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetDriveTypeW(string lpRootPathName);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetVolumeInformationW(
        string lpRootPathName,
        StringBuilder? lpVolumeNameBuffer, int nVolumeNameSize,
        out uint lpVolumeSerialNumber, out uint lpMaximumComponentLength, out uint lpFileSystemFlags,
        StringBuilder? lpFileSystemNameBuffer, int nFileSystemNameSize);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHQueryRecycleBinW(string lpszRootPath, ref SHQUERYRBINFO pSHQueryRBInfo);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbcReserved, ref Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    /// <summary>批量移入回收站。全部成功返回 true。</summary>
    public static bool MoveToRecycleBin(IEnumerable<string> paths)
        => MoveToRecycleBin(paths, out _);

    /// <summary>
    /// 批量移入回收站；失败、系统拒绝回收、存储类型不支持或存在永久删除风险时不执行删除/保留源文件，
    /// 并通过 error 返回原因。
    /// </summary>
    public static bool MoveToRecycleBin(IEnumerable<string> paths, out string? error)
    {
        error = null;
        var list = new List<string>();
        if (paths != null)
        {
            foreach (var p in paths)
            {
                if (!string.IsNullOrWhiteSpace(p)) list.Add(Path.GetFullPath(p));
            }
        }
        if (list.Count == 0) return true;

        foreach (var p in list)
        {
            if (!File.Exists(p) && !Directory.Exists(p))
            {
                error = "找不到要移入回收站的源文件：" + p;
                return false;
            }
        }

        // 硬闸：只要有一项无法确认“只回收不永久删除”，整批都不执行，源文件保持原样。
        foreach (string p in list)
        {
            if (!EnsureRecycleSupported(p, out string? reason))
            {
                error = reason;
                return false;
            }
        }

        // 容量硬闸：按卷核对「回收站上限 - 当前占用」是否放得下本批全部内容；放不下就拒绝并保留源文件，
        // 不能交给系统（超限项会被静默永久删除）。
        if (!EnsureRecycleBinHasSpace(list, out error)) return false;

        return MoveWithFileOperation(list, out error);
    }

    private static bool EnsureRecycleBinHasSpace(IReadOnlyList<string> list, out string? error)
    {
        error = null;
        var byVolume = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in list)
        {
            string? root = GetVolumeRoot(p);
            if (root == null)
            {
                error = "无法识别源文件所在磁盘，已保留源文件，请手动处理。";
                return false;
            }
            if (!byVolume.TryGetValue(root, out List<string>? bucket))
            {
                bucket = new List<string>();
                byVolume[root] = bucket;
            }
            bucket.Add(p);
        }

        foreach (KeyValuePair<string, List<string>> pair in byVolume)
        {
            long? capacity = GetVolumeRecycleLimitBytes(pair.Key, out string? reason);
            if (!capacity.HasValue)
            {
                error = reason ?? "无法确认该磁盘的回收站容量，已保留源文件，请手动处理。";
                return false;
            }
            if (!TryGetRecycleBinInfo(pair.Value[0], out long usedBytes, out _))
            {
                error = "无法读取回收站当前占用，已保留源文件，请手动处理。";
                return false;
            }
            if (!TryGetTotalSizeBytes(pair.Value, out long totalBytes, out string? sizeError))
            {
                error = sizeError;
                return false;
            }
            if (totalBytes > capacity.Value || usedBytes > capacity.Value - totalBytes)
            {
                error = "回收站空间不足（上限 " + FormatBytes(capacity.Value) + "，已用 " + FormatBytes(usedBytes) +
                        "，本次待回收 " + FormatBytes(totalBytes) +
                        "），无法保证只移入回收站，已保留源文件，请手动处理。";
                return false;
            }
        }
        return true;
    }

    private static bool TryGetTotalSizeBytes(IReadOnlyList<string> paths, out long totalBytes, out string? error)
    {
        totalBytes = 0;
        error = null;
        try
        {
            foreach (string path in paths)
            {
                if (File.Exists(path))
                {
                    totalBytes = checked(totalBytes + new FileInfo(path).Length);
                }
                else if (Directory.Exists(path))
                {
                    var options = new EnumerationOptions
                    {
                        RecurseSubdirectories = true,
                        AttributesToSkip = FileAttributes.ReparsePoint,
                        IgnoreInaccessible = false,
                        ReturnSpecialDirectories = false,
                    };
                    foreach (string file in Directory.EnumerateFiles(path, "*", options))
                    {
                        totalBytes = checked(totalBytes + new FileInfo(file).Length);
                    }
                }
            }
            return true;
        }
        catch (Exception ex)
        {
            error = "统计待回收文件大小失败（" + ex.Message + "），已保留源文件，请手动处理。";
            return false;
        }
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes >= 1024L * 1024 * 1024) return (bytes / (1024.0 * 1024 * 1024)).ToString("0.##", CultureInfo.InvariantCulture) + " GB";
        if (bytes >= 1024L * 1024) return (bytes / (1024.0 * 1024)).ToString("0.##", CultureInfo.InvariantCulture) + " MB";
        if (bytes >= 1024L) return (bytes / 1024.0).ToString("0.##", CultureInfo.InvariantCulture) + " KB";
        return bytes.ToString(CultureInfo.InvariantCulture) + " B";
    }

    /// <summary>
    /// 指定路径所在磁盘的回收站单项容量上限（字节）；回收站被关闭或无法识别时返回 null。
    /// 除界面/测试查看容量外，MoveToRecycleBin 也用它做容量硬闸（超限项会被系统静默永久删除）。
    /// </summary>
    public static long? GetRecycleBinMaxBytes(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string? root = GetVolumeRoot(full);
            if (root == null) return null;
            if (!IsVolumeRecycleSupported(root, out _)) return null;
            return GetVolumeRecycleLimitBytes(root, out _);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>查询指定路径所在卷的回收站当前项目数与占用字节数；失败返回 false（测试用）。</summary>
    public static bool TryGetRecycleBinInfo(string path, out long sizeBytes, out long itemCount)
    {
        sizeBytes = 0;
        itemCount = 0;
        try
        {
            string full = Path.GetFullPath(path);
            string? root = GetVolumeRoot(full);
            if (root == null) return false;
            var info = new SHQUERYRBINFO { cbSize = Marshal.SizeOf<SHQUERYRBINFO>() };
            int hr = SHQueryRecycleBinW(root, ref info);
            if (hr != 0) return false;
            sizeBytes = info.i64Size;
            itemCount = info.i64NumItems;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool EnsureRecycleSupported(string fullPath, out string? error)
    {
        error = null;
        string? root = GetVolumeRoot(fullPath);
        if (root == null)
        {
            error = "无法识别源文件所在磁盘，已保留源文件，请手动处理。";
            return false;
        }
        if (!IsVolumeRecycleSupported(root, out error))
        {
            if (!string.IsNullOrEmpty(error)) error = error + " 已保留源文件，请手动处理。";
            return false;
        }
        return true;
    }

    private static bool IsVolumeRecycleSupported(string volumeRoot, out string? reason)
    {
        reason = null;
        try
        {
            // 1) 只允许本机固定磁盘（可移动盘/网络盘/光盘等不保证回收站语义）。
            uint driveType = GetDriveTypeW(volumeRoot);
            if (driveType != DriveFixed)
            {
                reason = "源文件所在磁盘不是本机固定磁盘，无法保证只移入回收站。";
                return false;
            }

            // 2) 只允许 NTFS（回收站与卷影记录依赖 NTFS 语义）。
            var fsName = new StringBuilder(64);
            if (!GetVolumeInformationW(volumeRoot, null, 0, out _, out _, out _, fsName, fsName.Capacity) ||
                !fsName.ToString().Equals("NTFS", StringComparison.OrdinalIgnoreCase))
            {
                reason = "源文件所在磁盘不是 NTFS 文件系统，无法保证只移入回收站。";
                return false;
            }

            // 3) 组策略禁用回收站时直接拒绝，避免 shell 退化为永久删除。
            if (IsNoRecycleFilesPolicyEnabled())
            {
                reason = "系统组策略已禁用回收站（NoRecycleFiles），无法保证只移入回收站。";
                return false;
            }

            // 4) 该卷在注册表中显式关闭回收站（NukeOnDelete=1）时直接拒绝。
            string? volName = GetVolumeGuidName(volumeRoot);
            if (string.IsNullOrEmpty(volName))
            {
                reason = "无法识别源文件所在磁盘的卷标，无法确认回收站配置。";
                return false;
            }
            using var key = Registry.CurrentUser.OpenSubKey(
                "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\BitBucket\\Volume\\" + volName, writable: false);
            if (key != null && ToInt(key.GetValue("NukeOnDelete")) != 0)
            {
                reason = "系统已关闭该磁盘的回收站（删除即永久删除），已拒绝操作。";
                return false;
            }
            return true;
        }
        catch (Exception ex)
        {
            reason = "读取回收站配置失败（" + ex.Message + "），无法确认只回收。";
            return false;
        }
    }

    private static bool IsNoRecycleFilesPolicyEnabled()
    {
        const string policyPath = "Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer";
        using var hkcu = Registry.CurrentUser.OpenSubKey(policyPath, writable: false);
        if (hkcu != null && ToInt(hkcu.GetValue("NoRecycleFiles")) != 0) return true;
        using var hklm = Registry.LocalMachine.OpenSubKey(policyPath, writable: false);
        if (hklm != null && ToInt(hklm.GetValue("NoRecycleFiles")) != 0) return true;
        return false;
    }

    private static bool MoveWithFileOperation(List<string> list, out string? error)
    {
        bool ok = false;
        string? threadError = null;
        var thread = new Thread(() =>
        {
            try { ok = MoveOnSta(list, out threadError); }
            catch (Exception ex)
            {
                threadError = "回收站操作失败（" + ex.Message + "），已保留源文件，请手动处理。";
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();  // 必须等操作真正结束再返回，避免后台继续删除但界面已报“已保留”
        error = threadError;
        return ok;
    }

    private static bool MoveOnSta(List<string> list, out string? error)
    {
        error = null;
        int initHr = CoInitializeEx(IntPtr.Zero, COINIT_APARTMENTTHREADED | COINIT_DISABLE_OLE1DDE);
        if (initHr < 0)
        {
            error = "无法初始化系统文件操作（0x" + initHr.ToString("X8", CultureInfo.InvariantCulture) +
                    "），已保留源文件，请手动处理。";
            return false;
        }
        try
        {
            Type? type = Type.GetTypeFromCLSID(new Guid(FileOperationClsid));
            if (type == null || Activator.CreateInstance(type) is not IFileOperation op)
            {
                error = "无法启动系统回收站操作，已保留源文件，请手动处理。";
                return false;
            }
            try
            {
                // 只回收组合：FOFX_RECYCLEONDELETE 强制进回收站（放不进就失败，不降级）；
                // FOF_NOERRORUI 避免后台 STA 线程弹出不可见的系统错误框卡住 Join；
                // 失败统一由返回值、GetAnyOperationsAborted 和源文件存在性检查兜底并报错。
                uint flags = FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE | FOF_NOCONFIRMATION | FOF_SILENT | FOF_NOERRORUI;
                int hr = op.SetOperationFlags(flags);
                if (hr < 0)
                {
                    error = "系统拒绝设置只回收操作（0x" + hr.ToString("X8", CultureInfo.InvariantCulture) +
                            "），已保留源文件，请手动处理。";
                    return false;
                }

                var itemPtrs = new List<IntPtr>(list.Count);
                try
                {
                    Guid iid = ShellItemIid;
                    foreach (string path in list)
                    {
                        int shrc = SHCreateItemFromParsingName(path, IntPtr.Zero, ref iid, out IntPtr item);
                        if (shrc < 0 || item == IntPtr.Zero)
                        {
                            error = "无法识别要移入回收站的源文件（0x" + shrc.ToString("X8", CultureInfo.InvariantCulture) +
                                    "），已保留源文件，请手动处理。";
                            return false;
                        }
                        itemPtrs.Add(item);
                        hr = op.DeleteItem(item, IntPtr.Zero);
                        if (hr < 0)
                        {
                            error = "系统拒绝把源文件加入回收队列（0x" + hr.ToString("X8", CultureInfo.InvariantCulture) +
                                    "），已保留源文件，请手动处理。";
                            return false;
                        }
                    }

                    hr = op.PerformOperations();
                    int abortedHr = op.GetAnyOperationsAborted(out bool aborted);
                    if (hr < 0 || abortedHr < 0 || aborted)
                    {
                        error = "系统拒绝把源文件移入回收站（回收站可能已关闭、空间不足或该磁盘不支持回收站），已保留剩余源文件，请手动处理。";
                        return false;
                    }
                    foreach (string path in list)
                    {
                        if (File.Exists(path) || Directory.Exists(path))
                        {
                            error = "部分源文件仍未被移入回收站，已保留剩余源文件，请手动处理。";
                            return false;
                        }
                    }
                    return true;
                }
                finally
                {
                    foreach (IntPtr item in itemPtrs)
                    {
                        if (item != IntPtr.Zero) Marshal.Release(item);
                    }
                }
            }
            finally
            {
                if (Marshal.IsComObject(op)) Marshal.FinalReleaseComObject(op);
            }
        }
        finally
        {
            CoUninitialize();
        }
    }

    private static string? GetVolumeRoot(string fullPath)
    {
        var sb = new StringBuilder(1024);
        if (!GetVolumePathNameW(fullPath, sb, sb.Capacity)) return null;
        string root = sb.ToString();
        if (string.IsNullOrEmpty(root)) return null;
        if (!root.EndsWith("\\", StringComparison.Ordinal)) root += "\\";
        return root;
    }

    private static long? GetVolumeRecycleLimitBytes(string volumeRoot, out string? reason)
    {
        reason = null;
        try
        {
            string? volName = GetVolumeGuidName(volumeRoot);
            if (string.IsNullOrEmpty(volName))
            {
                reason = "无法识别源文件所在磁盘的卷标，已保留源文件，请手动处理。";
                return null;
            }
            string keyName = "Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\BitBucket\\Volume\\" + volName;
            using var key = Registry.CurrentUser.OpenSubKey(keyName, writable: false);
            int nuke = 0, maxMb = 0;
            if (key != null)
            {
                nuke = ToInt(key.GetValue("NukeOnDelete"));
                maxMb = ToInt(key.GetValue("MaxCapacity"));
            }
            if (nuke != 0)
            {
                reason = "系统已关闭该磁盘的回收站（删除即永久删除），已保留源文件，请手动处理。";
                return null;
            }
            if (maxMb > 0) return (long)maxMb * 1024L * 1024L;

            // 没有显式容量设置时按 Windows 默认：卷容量的 5%，上限 25 GB
            try
            {
                var drive = new DriveInfo(volumeRoot);
                if (drive.IsReady && drive.TotalSize > 0)
                {
                    long fivePercent = drive.TotalSize / 20;
                    long capped = Math.Min(fivePercent, 25L * 1024 * 1024 * 1024);
                    if (capped > 0) return capped;
                }
            }
            catch
            {
            }
            reason = "无法确认该磁盘的回收站容量，已保留源文件，请手动处理。";
            return null;
        }
        catch (Exception ex)
        {
            reason = "读取回收站配置失败（" + ex.Message + "），已保留源文件，请手动处理。";
            return null;
        }
    }

    private static string? GetVolumeGuidName(string volumeRoot)
    {
        var sb = new StringBuilder(1024);
        string root = volumeRoot.EndsWith("\\", StringComparison.Ordinal) ? volumeRoot : volumeRoot + "\\";
        if (!GetVolumeNameForVolumeMountPointW(root, sb, sb.Capacity)) return null;
        string name = sb.ToString(); // \\?\Volume{guid}\
        const string prefix = "\\\\?\\Volume";
        if (name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            string rest = name.Substring(prefix.Length).Trim('\\');
            if (rest.StartsWith("{", StringComparison.Ordinal) && rest.EndsWith("}", StringComparison.Ordinal))
                return rest;
        }
        return null;
    }

    private static int ToInt(object? value)
    {
        if (value == null) return 0;
        try { return Convert.ToInt32(value, CultureInfo.InvariantCulture); }
        catch { return 0; }
    }
}