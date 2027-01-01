using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;

namespace JianYa.Core.Services;

/// <summary>界面删源操作的结果。</summary>
public enum SourceDeleteOutcome
{
    /// <summary>源文件已移入回收站，或经用户在系统确认窗口确认后永久删除。</summary>
    Completed,
    /// <summary>用户在系统确认窗口中选择“否”或关闭窗口，源文件保持原位。</summary>
    Cancelled,
    /// <summary>删除失败或前置条件不允许，剩余源文件保持原位。</summary>
    Failed,
}

/// <summary>带错误信息的界面删源结果（异步 STA 通道使用）。</summary>
public sealed record SourceDeleteResult(SourceDeleteOutcome Outcome, string? Error);

/// <summary>
/// 源文件回收/删除工具：
/// 1) MoveToRecycleBin：严格“只回收”通道（冒烟测试与后台流程使用），不含任何永久删除降级；
///    操作前硬校验源路径全部在本机固定磁盘、NTFS、未启用 NoRecycleFiles 组策略、卷未设置 NukeOnDelete，
///    并使用 IFileOperation + FOF_ALLOWUNDO | FOFX_RECYCLEONDELETE 在独立 STA 线程只允许回收；
/// 2) MoveToRecycleBinOrConfirmPermanentDelete / ...Async：界面删源通道。整批能放进回收站时仍静默回收；
///    回收站容量放不下时改走独立 STA 线程上的 SHFileOperationW（FOF_ALLOWUNDO | FOF_WANTNUKEWARNING，
///    由 shell 自行决定是否回收），弹出 Windows 原生“删除文件”确认窗口并临时置顶，
///    由用户选择永久删除或取消；取消时保留源文件且不产生额外应用提示；
/// 3) 无论哪条通道，非固定磁盘/非 NTFS/策略禁用回收站/无法确认卷配置时都不删除，源文件保持原位。
/// </summary>
public static class RecycleBin
{
    private const uint FOF_SILENT = 0x0004;
    private const uint FOF_NOCONFIRMATION = 0x0010;
    private const uint FOF_ALLOWUNDO = 0x0040;
    private const uint FOF_NOERRORUI = 0x0400;
    private const uint FOF_WANTNUKEWARNING = 0x4000;
    private const uint FOFX_RECYCLEONDELETE = 0x00080000;
    private const uint COINIT_APARTMENTTHREADED = 0x2;
    private const uint COINIT_DISABLE_OLE1DDE = 0x4;
    private const uint DriveFixed = 3;
    private const uint FO_DELETE = 3;
    private const int ERROR_CANCELLED = 1223;

    private const string FileOperationClsid = "3ad05575-8857-4850-9277-11b85bdb8e09";
    private static readonly Guid ShellItemIid = new("43826d1e-e718-42ee-bc55-a1e261c37bfe");

    [StructLayout(LayoutKind.Sequential, Pack = 8)]
    private struct SHQUERYRBINFO
    {
        public int cbSize;
        public long i64Size;
        public long i64NumItems;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEOPSTRUCTW
    {
        public IntPtr hwnd;
        public uint wFunc;
        public IntPtr pFrom;
        public IntPtr pTo;
        public ushort fFlags;
        [MarshalAs(UnmanagedType.Bool)] public bool fAnyOperationsAborted;
        public IntPtr hNameMappings;
        public IntPtr lpszProgressTitle;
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
    private static extern int SHFileOperationW(ref SHFILEOPSTRUCTW lpFileOp);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(
        string pszPath, IntPtr pbcReserved, ref Guid riid, out IntPtr ppv);

    [DllImport("ole32.dll")]
    private static extern int CoInitializeEx(IntPtr pvReserved, uint dwCoInit);

    [DllImport("ole32.dll")]
    private static extern void CoUninitialize();

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_SHOW = 5;
    private static readonly IntPtr HwndTopmost = new(-1);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassNameW(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool BringWindowToTop(IntPtr hWnd);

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
        List<string>? list = PreparePaths(paths, out error);
        if (list == null) return false;
        if (list.Count == 0) return true;

        // 容量硬闸：按卷核对「回收站上限 - 当前占用」是否放得下本批全部内容；放不下就拒绝并保留源文件，
        // 不能交给系统（超限项会被静默永久删除）。
        if (CheckRecycleBinCapacity(list, out error) != CapacityCheck.Fits) return false;

        return MoveWithFileOperation(list, out error);
    }

    /// <summary>
    /// 界面删源流程：容量足够时静默移入回收站；容量不足时调用 Windows 原生删除确认窗口
    /// （“该文件太大，无法放入回收站 / 是否要永久删除该文件?”），由用户决定永久删除或取消。
    /// 取消时保留源文件并返回 Cancelled，不生成应用自定义提示。
    /// </summary>
    public static SourceDeleteOutcome MoveToRecycleBinOrConfirmPermanentDelete(
        IEnumerable<string> paths, IntPtr ownerWindow, out string? error)
    {
        error = null;
        List<string>? list = PreparePaths(paths, out error);
        if (list == null) return SourceDeleteOutcome.Failed;
        if (list.Count == 0) return SourceDeleteOutcome.Completed;

        CapacityCheck capacity = CheckRecycleBinCapacity(list, out error);
        if (capacity == CapacityCheck.Unknown) return SourceDeleteOutcome.Failed;
        if (capacity == CapacityCheck.Fits)
        {
            return MoveWithFileOperation(list, out error)
                ? SourceDeleteOutcome.Completed
                : SourceDeleteOutcome.Failed;
        }

        // 容量放不下：交给 Windows shell 自己展示原生“太大无法放入回收站 / 是否永久删除”窗口。
        // 只有用户明确点“是”才会永久删除；“否”或关闭窗口时保持源文件原样。
        error = null;
        return DeleteWithSystemConfirmation(list, ownerWindow, out error);
    }

    /// <summary>
    /// 界面删源流程的异步版本：在独立 STA 线程上完成准备、回收或系统确认；
    /// 不占用调用线程（尤其是 WPF UI 线程），调用方可在等待期间用 DispatcherFrame 保持窗口正常绘制与响应。
    /// 系统“删除文件”确认框会自动临时置顶并抢回前台，避免藏到主窗口下面。
    /// </summary>
    public static Task<SourceDeleteResult> MoveToRecycleBinOrConfirmPermanentDeleteAsync(
        IEnumerable<string> paths, IntPtr ownerWindow)
    {
        var tcs = new TaskCompletionSource<SourceDeleteResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                SourceDeleteOutcome outcome = MoveToRecycleBinOrConfirmPermanentDelete(paths, ownerWindow, out string? error);
                tcs.TrySetResult(new SourceDeleteResult(outcome, error));
            }
            catch (Exception ex)
            {
                tcs.TrySetResult(new SourceDeleteResult(SourceDeleteOutcome.Failed,
                    "调用系统删除确认失败（" + ex.Message + "），已保留源文件。"));
            }
        });
        thread.IsBackground = true;
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return tcs.Task;
    }

    private static List<string>? PreparePaths(IEnumerable<string> paths, out string? error)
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
        if (list.Count == 0) return list;

        foreach (var p in list)
        {
            if (!File.Exists(p) && !Directory.Exists(p))
            {
                error = "找不到要移入回收站的源文件：" + p;
                return null;
            }
        }

        // 硬闸：只要有一项无法确认“只回收不永久删除”，整批都不执行，源文件保持原样。
        foreach (string p in list)
        {
            if (!EnsureRecycleSupported(p, out string? reason))
            {
                error = reason;
                return null;
            }
        }
        return list;
    }

    private enum CapacityCheck
    {
        Fits,
        Exceeds,
        Unknown,
    }

    private static CapacityCheck CheckRecycleBinCapacity(IReadOnlyList<string> list, out string? error)
    {
        error = null;
        var byVolume = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        foreach (string p in list)
        {
            string? root = GetVolumeRoot(p);
            if (root == null)
            {
                error = "无法识别源文件所在磁盘，已保留源文件，请手动处理。";
                return CapacityCheck.Unknown;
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
                return CapacityCheck.Unknown;
            }
            if (!TryGetRecycleBinInfo(pair.Value[0], out long usedBytes, out _))
            {
                error = "无法读取回收站当前占用，已保留源文件，请手动处理。";
                return CapacityCheck.Unknown;
            }
            if (!TryGetTotalSizeBytes(pair.Value, out long totalBytes, out string? sizeError))
            {
                error = sizeError;
                return CapacityCheck.Unknown;
            }
            if (totalBytes > capacity.Value || usedBytes > capacity.Value - totalBytes)
            {
                error = "回收站空间不足（上限 " + FormatBytes(capacity.Value) + "，已用 " + FormatBytes(usedBytes) +
                        "，本次待回收 " + FormatBytes(totalBytes) +
                        "），无法保证只移入回收站，已保留源文件，请手动处理。";
                return CapacityCheck.Exceeds;
            }
        }
        return CapacityCheck.Fits;
    }

    private static SourceDeleteOutcome DeleteWithSystemConfirmation(
        IReadOnlyList<string> list, IntPtr ownerWindow, out string? error)
    {
        error = null;
        char[] multiSz = BuildMultiString(list);
        GCHandle pinned = GCHandle.Alloc(multiSz, GCHandleType.Pinned);
        // 不用 using 立即 Dispose：监控线程可能还没从 Wait 醒来，提前 Dispose 会让后台线程抛异常；
        // 这里只 Set 通知退出，事件对象随监控线程结束后由 GC 回收。
        var stopMonitor = new ManualResetEventSlim(false);
        var monitor = new Thread(() => MonitorSystemDeleteDialog(ownerWindow, stopMonitor))
        {
            IsBackground = true,
            Name = "JianYa.SystemDeleteDialogTopmost",
        };
        monitor.Start();
        try
        {
            var op = new SHFILEOPSTRUCTW
            {
                hwnd = ownerWindow,
                wFunc = FO_DELETE,
                pFrom = pinned.AddrOfPinnedObject(),
                pTo = IntPtr.Zero,
                // 只保留回收与“无法回收将永久删除”提醒；不能加 FOF_NOCONFIRMATION/FOF_SILENT，
                // 否则原生确认窗口不会出现，超限项可能被静默永久删除。
                fFlags = (ushort)(FOF_ALLOWUNDO | FOF_WANTNUKEWARNING),
                lpszProgressTitle = IntPtr.Zero,
            };

            int rc = SHFileOperationW(ref op);
            if (rc == ERROR_CANCELLED || op.fAnyOperationsAborted)
            {
                return SourceDeleteOutcome.Cancelled;
            }
            if (rc != 0)
            {
                error = "系统删除操作失败（错误码 " + rc.ToString(CultureInfo.InvariantCulture) +
                        "），已保留剩余源文件。";
                return SourceDeleteOutcome.Failed;
            }
            foreach (string path in list)
            {
                if (File.Exists(path) || Directory.Exists(path))
                {
                    error = "部分源文件仍未被删除，已保留剩余源文件。";
                    return SourceDeleteOutcome.Failed;
                }
            }
            NotifyItemsRemoved(list);
            return SourceDeleteOutcome.Completed;
        }
        catch (Exception ex)
        {
            error = "调用系统删除确认失败（" + ex.Message + "），已保留源文件。";
            return SourceDeleteOutcome.Failed;
        }
        finally
        {
            stopMonitor.Set();
            pinned.Free();
        }
    }

    /// <summary>
    /// 轮询等待系统“删除文件”确认窗口出现，出现后立即临时置顶并拉到前台。
    /// Windows 11 的该窗口（OperationStatusWindow）即使 SHFILEOPSTRUCTW.hwnd 传了主窗口，也不会真正挂在主窗口下；
    /// 不置顶时很容易被主窗口或其它窗口盖住。
    /// </summary>
    private static void MonitorSystemDeleteDialog(IntPtr ownerWindow, ManualResetEventSlim stopMonitor)
    {
        while (!stopMonitor.Wait(40))
        {
            IntPtr dialog = FindSystemDeleteDialog(ownerWindow);
            if (dialog == IntPtr.Zero) continue;
            try
            {
                ShowWindow(dialog, SW_SHOW);
                SetWindowPos(dialog, HwndTopmost, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_SHOWWINDOW);
                SetForegroundWindow(dialog);
                BringWindowToTop(dialog);
            }
            catch
            {
                // 置顶失败不影响系统确认流程本身
            }
            return;
        }
    }

    private static IntPtr FindSystemDeleteDialog(IntPtr ownerWindow)
    {
        uint selfPid = (uint)Environment.ProcessId;
        IntPtr found = IntPtr.Zero;
        EnumWindows((hWnd, _) =>
        {
            if (hWnd == ownerWindow || !IsWindowVisible(hWnd)) return true;
            var cls = new StringBuilder(64);
            if (GetClassNameW(hWnd, cls, cls.Capacity) <= 0) return true;
            string name = cls.ToString();
            bool isOperationStatus = name.Equals("OperationStatusWindow", StringComparison.OrdinalIgnoreCase);
            bool isClassicDialog = name.Equals("#32770", StringComparison.OrdinalIgnoreCase);
            if (!isOperationStatus && !isClassicDialog) return true;
            if (isClassicDialog)
            {
                // #32770 太通用，只接受本进程的窗口，避免误把其它程序的对话框置顶。
                GetWindowThreadProcessId(hWnd, out uint pid);
                if (pid != selfPid) return true;
            }
            found = hWnd;
            return false;
        }, IntPtr.Zero);
        return found;
    }

    private static char[] BuildMultiString(IReadOnlyList<string> paths)
    {
        var chars = new List<char>();
        foreach (string path in paths)
        {
            chars.AddRange(path);
            chars.Add('\0');
        }
        chars.Add('\0');
        return chars.ToArray();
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
        if (ok) NotifyItemsRemoved(list);
        return ok;
    }

    private static void NotifyItemsRemoved(IReadOnlyList<string> list)
    {
        foreach (string path in list)
        {
            ShellNotifier.NotifyDeleted(path);
            ShellNotifier.NotifyDirectoryOf(path);
        }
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