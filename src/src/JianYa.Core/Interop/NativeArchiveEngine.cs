using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using JianYa.Core.Engine;
using JianYa.Core.Services;

namespace JianYa.Core.Interop;

/// <summary>
/// <see cref="IArchiveEngine"/> 的实现：经 JianYa.Native.dll（7z.dll 的 C ABI 桥）完成所有原生操作。
/// 分卷压缩包（.001/.002…）在这里自动合并为同目录临时文件后再交给 7z.dll，读取完即删。
/// </summary>
public sealed class NativeArchiveEngine : IArchiveEngine
{
    private const int ErrorCapacity = 1024;

    private bool _initialized;

    public bool IsInitialized => _initialized;

    public void Initialize(string sevenZipDllPath)
    {
        if (_initialized) return;
        if (string.IsNullOrWhiteSpace(sevenZipDllPath))
            throw new JianYaException(JianYaErrorCode.InvalidArgument, "7z.dll 路径不能为空。");

        try
        {
            int abi = Native.jy_abi_version();
            if (abi != Native.AbiVersion)
            {
                throw new JianYaException(
                    JianYaErrorCode.EngineLoadFailed,
                    $"JianYa.Native.dll 的接口版本是 {abi}，程序需要 {Native.AbiVersion}，请重新构建原生桥。");
            }
        }
        catch (DllNotFoundException)
        {
            throw new JianYaException(JianYaErrorCode.EngineLoadFailed,
                "找不到 JianYa.Native.dll，请确认它与简压程序位于同一目录。");
        }
        catch (BadImageFormatException)
        {
            throw new JianYaException(JianYaErrorCode.EngineLoadFailed,
                "JianYa.Native.dll 位数不匹配：简压只支持 64 位版本。");
        }
        catch (EntryPointNotFoundException)
        {
            throw new JianYaException(JianYaErrorCode.EngineLoadFailed,
                "JianYa.Native.dll 版本过旧（缺少 jy_abi_version），请重新构建原生桥。");
        }

        var error = new char[ErrorCapacity];
        int rc = Native.jy_init(sevenZipDllPath, error, ErrorCapacity);
        if (rc != Native.JY_OK)
        {
            string message = Native.ReadError(error);
            if (string.IsNullOrEmpty(message)) message = "加载 7z.dll 失败。";
            throw new JianYaException(JianYaErrorCode.EngineLoadFailed, message);
        }
        _initialized = true;
    }

    public Task<ArchiveListing> ListAsync(string archivePath, string? password, CancellationToken cancellationToken = default)
    {
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(archivePath))
            throw new ArgumentException("压缩包路径不能为空。", nameof(archivePath));

        return Task.Run(
            () =>
            {
                cancellationToken.ThrowIfCancellationRequested();
                using var volume = VolumeService.PrepareForRead(archivePath);
                return ListCore(volume.Path, password);
            },
            cancellationToken);
    }

    public Task<OperationSummary> ExtractAsync(ExtractRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(request.ArchivePath))
            throw new ArgumentException("压缩包路径不能为空。", nameof(request));
        if (string.IsNullOrWhiteSpace(request.DestinationDirectory))
            throw new ArgumentException("目标文件夹不能为空。", nameof(request));

        return Task.Run(
            () =>
            {
                using var volume = VolumeService.PrepareForRead(request.ArchivePath);
                var guarded = request with { ArchivePath = volume.Path };

                // 写盘之前先过安全护栏：路径越界/符号链接/磁盘空间不足在这里直接拦下。
                // 密码缺失/错误时列不出目录，交给后面的校验与原生解压按原流程报错；
                // 其他解析/结构异常直接抛出（fail-closed），不能在关闭熔断的情况下继续写盘。
                ExtractSafetyGuard.Plan? plan = null;
                ArchiveListing? listing = null;
                try
                {
                    listing = ListCore(volume.Path, request.Password);
                }
                catch (JianYaException ex) when (ex.Code is JianYaErrorCode.PasswordRequired or JianYaErrorCode.WrongPassword)
                {
                    listing = null;
                }
                if (listing != null)
                {
                    plan = ExtractSafetyGuard.BuildPlan(listing, guarded);
                }

                return ExtractOrTestCore(guarded, null, progress, cancellationToken, plan);
            },
            cancellationToken);
    }

    /// <summary>
    /// 冒烟测试专用：用外部给定的安全计划（例如调低熔断上限）走同一套解压/熔断/清理代码，
    /// 公开的 ExtractAsync 始终由 BuildPlan 现场生成计划，测试代码无法影响正式调用。
    /// </summary>
    internal Task<OperationSummary> ExtractWithSafetyPlanAsync(
        ExtractRequest request,
        ExtractSafetyGuard.Plan safetyPlan,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(safetyPlan);
        EnsureInitialized();
        return Task.Run(
            () =>
            {
                using var volume = VolumeService.PrepareForRead(request.ArchivePath);
                return ExtractOrTestCore(request with { ArchivePath = volume.Path }, null, progress, cancellationToken, safetyPlan);
            },
            cancellationToken);
    }

    public Task<OperationSummary> TestAsync(TestRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(request.ArchivePath))
            throw new ArgumentException("压缩包路径不能为空。", nameof(request));

        return Task.Run(
            () =>
            {
                using var volume = VolumeService.PrepareForRead(request.ArchivePath);
                return ExtractOrTestCore(null, request with { ArchivePath = volume.Path }, progress, cancellationToken);
            },
            cancellationToken);
    }

    public Task<OperationSummary> CreateAsync(CreateRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        EnsureInitialized();
        if (string.IsNullOrWhiteSpace(request.OutputPath))
            throw new ArgumentException("输出路径不能为空。", nameof(request));
        if (request.Items is null || request.Items.Count == 0)
            throw new ArgumentException("没有要压缩的文件。", nameof(request));

        return Task.Run(() => CreateCore(request, progress, cancellationToken), cancellationToken);
    }

    /// <summary>引擎与进程同生命周期，这里不卸载 7z.dll。</summary>
    public void Dispose()
    {
    }

    // ------------------------------------------------------------------ 列表

    private ArchiveListing ListCore(string archivePath, string? password)
    {
        var entries = new List<ArchiveEntry>();
        Exception? callbackError = null;

        Native.EntryCallback onEntry = (user, entryPtr) =>
        {
            try
            {
                var e = Marshal.PtrToStructure<Native.Entry>(entryPtr);
                string entryPath = Marshal.PtrToStringUni(e.Path) ?? string.Empty;
                string method = Marshal.PtrToStringUni(e.Method) ?? string.Empty;
                entries.Add(new ArchiveEntry(
                    index: (int)e.Index,
                    path: entryPath,
                    method: method,
                    isDirectory: e.IsDirectory != 0,
                    isEncrypted: e.IsEncrypted != 0,
                    isAnti: e.IsAnti != 0,
                    hasCrc: e.HasCrc != 0,
                    crc: e.Crc,
                    size: e.Size,
                    packedSize: e.PackedSize,
                    modified: FromFileTime(e.ModifiedFileTime),
                    attributes: e.Attributes));
            }
            catch (Exception ex)
            {
                callbackError = ex;
            }
        };

        var error = new char[ErrorCapacity];
        int rc = Native.jy_list(archivePath, password, out Native.ArchiveInfo info, onEntry, IntPtr.Zero, error, ErrorCapacity);
        GC.KeepAlive(onEntry);

        if (callbackError != null)
            throw new JianYaException(JianYaErrorCode.Internal, "读取条目列表时发生内部错误：" + callbackError.Message, callbackError);
        if (rc != Native.JY_OK)
            throw CreateException(rc, Native.ReadError(error));

        var archiveInfo = new ArchiveInfo(
            format: info.Format ?? string.Empty,
            physicalSize: info.PhysicalSize,
            headersSize: info.HeadersSize,
            totalSize: info.TotalSize,
            itemCount: (int)info.ItemCount,
            isSolid: info.IsSolid != 0,
            isEncrypted: info.IsEncrypted != 0);

        return new ArchiveListing(archiveInfo, entries);
    }

    // ------------------------------------------------------------ 解压 / 测试

    private OperationSummary ExtractOrTestCore(
        ExtractRequest? extract,
        TestRequest? test,
        IProgress<OperationProgress>? progress,
        CancellationToken cancellationToken,
        ExtractSafetyGuard.Plan? safetyPlan = null)
    {
        cancellationToken.ThrowIfCancellationRequested();

        bool isTest = extract is null;
        bool fuseEnabled = !isTest && safetyPlan != null;
        ulong fuseLimit = safetyPlan?.StopAfterBytes ?? 0;
        int fuseTripped = 0;
        string archivePath = isTest ? test!.ArchivePath : extract!.ArchivePath;
        string? password = isTest ? test!.Password : extract!.Password;
        uint[]? indices = ToSortedIndexArray(isTest ? test!.Indices : extract!.Indices);
        int totalItems = isTest ? test!.TotalItems : extract!.TotalItems;
        int completedItems = 0;

        var issues = new List<ItemIssue>();
        var issuesGate = new object();
        Exception? callbackError = null;

        Native.ProgressCallback onProgress = (user, completed, total, currentPathPtr) =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested) return 0;
                if (fuseEnabled && ExtractSafetyGuard.IsOverFuse(completed, fuseLimit))
                {
                    Interlocked.Exchange(ref fuseTripped, 1);
                    return 0;   // 实际写出超过安全上限，借原生取消路径中止并清理未完成临时文件
                }
                string? current = currentPathPtr == IntPtr.Zero ? null : Marshal.PtrToStringUni(currentPathPtr);
                progress?.Report(new OperationProgress(completed, total, current,
                    Volatile.Read(ref completedItems), totalItems));
                return 1;
            }
            catch
            {
                return fuseEnabled && Volatile.Read(ref fuseTripped) != 0 ? 0 : 1;
            }
        };

        Native.ItemResultCallback onItemResult = (user, index, pathPtr, result) =>
        {
            try
            {
                string path = Marshal.PtrToStringUni(pathPtr) ?? string.Empty;
                var issue = new ItemIssue((int)index, path, result, ItemResultCodes.Describe(result));
                lock (issuesGate) issues.Add(issue);
                Interlocked.Increment(ref completedItems);
            }
            catch (Exception ex)
            {
                callbackError = ex;
            }
        };

        Native.ConflictCallback? onConflict = null;
        if (!isTest && extract!.OnConflict != null)
        {
            Func<ConflictPrompt, ConflictDecision> resolver = extract.OnConflict;
            onConflict = (user, targetPathPtr, existingSize, existingMtime, entrySize, entryMtime) =>
            {
                try
                {
                    string target = Marshal.PtrToStringUni(targetPathPtr) ?? string.Empty;
                    var prompt = new ConflictPrompt(
                        target,
                        unchecked((long)existingSize),
                        FromFileTime(existingMtime),
                        unchecked((long)entrySize),
                        FromFileTime(entryMtime));
                    return (int)resolver(prompt);
                }
                catch
                {
                    return (int)ConflictDecision.Skip;
                }
            };
        }

        var error = new char[ErrorCapacity];
        int rc;
        if (isTest)
        {
            rc = Native.jy_test(archivePath, indices, (uint)(indices?.Length ?? 0), password,
                onProgress, onItemResult, IntPtr.Zero, error, ErrorCapacity);
        }
        else
        {
            rc = Native.jy_extract3(archivePath, indices, (uint)(indices?.Length ?? 0),
                extract!.DestinationDirectory, password, (int)extract.Overwrite,
                extract.KeepDirectoryStructure ? 1 : 0, extract.SafeWrite ? 1 : 0,
                onProgress, onItemResult, onConflict, IntPtr.Zero, error, ErrorCapacity);
        }

        GC.KeepAlive(onProgress);
        GC.KeepAlive(onItemResult);
        GC.KeepAlive(onConflict);

        if (callbackError != null)
            throw new JianYaException(JianYaErrorCode.Internal, "处理条目结果时发生内部错误：" + callbackError.Message, callbackError);

        if (fuseEnabled && Volatile.Read(ref fuseTripped) != 0)
        {
            throw new JianYaException(JianYaErrorCode.OperationFailed,
                "解压已中止：实际写出数据超过安全上限（" + ExtractSafetyGuard.FormatSize(fuseLimit) +
                "），未完成的临时文件已清理，源压缩包未改动。");
        }

        if (rc == Native.JY_CANCELLED)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException("操作已取消。");
        }
        if (rc < 0)
            throw CreateException(rc, Native.ReadError(error));

        return BuildSummary(issues, issuesGate);
    }

    // ------------------------------------------------------------------ 压缩

    private OperationSummary CreateCore(CreateRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var issues = new List<ItemIssue>();
        var issuesGate = new object();
        Exception? callbackError = null;
        int totalItems = request.TotalItems > 0 ? request.TotalItems : request.Items.Count;
        long lastCompletedBytes = 0;
        long lastTotalBytes = 0;

        // 7-Zip 的更新回调不保证「每个条目真正压缩完」时才触发；ZIP 还会多线程并行读取。
        // 因此条目进度改由「已处理字节数」按各文件原始大小划分边界推导：
        // 累计字节跨过一个条目的大小，就算完成一个条目；目录/空文件按 0 字节处理。
        var itemEnds = new long[request.Items.Count];
        var itemPaths = new string[request.Items.Count];
        long cumulativeBytes = 0;
        for (int i = 0; i < request.Items.Count; i++)
        {
            CreateItemSpec item = request.Items[i];
            if (!item.IsDirectory)
            {
                try { cumulativeBytes += new FileInfo(item.DiskPath).Length; }
                catch { /* 读取大小失败按 0 处理，最终以原生总字节数为兜底 */ }
            }
            itemEnds[i] = cumulativeBytes;
            itemPaths[i] = item.ArcPath ?? string.Empty;
        }

        (string? CurrentPath, int CompletedItems) MapItemProgress(long bytes)
        {
            int lo = 0, hi = itemEnds.Length;
            while (lo < hi)
            {
                int mid = lo + ((hi - lo) >> 1);
                if (itemEnds[mid] <= bytes) lo = mid + 1;
                else hi = mid;
            }
            string? current = lo < itemPaths.Length ? itemPaths[lo] : null;
            return (current, Math.Min(lo, totalItems));
        }

        void ReportSnapshot(long completedBytes, long totalBytes, string? fallbackPath)
        {
            // 7-Zip 的 ZIP 编码线程会并行回报各自的 SetCompleted，数值可能来回跳；
            // 这里统一取历史最大值，保证总进度、速度与条目进度只增不退。
            long monoCompleted = MaxAtomic(ref lastCompletedBytes, completedBytes);
            long monoTotal = MaxAtomic(ref lastTotalBytes, totalBytes);
            (string? current, int completedItems) = MapItemProgress(monoCompleted);
            progress?.Report(new OperationProgress(
                unchecked((ulong)monoCompleted),
                unchecked((ulong)monoTotal),
                current ?? fallbackPath,
                completedItems,
                totalItems));
        }

        Native.ProgressCallback onProgress = (user, completed, total, currentPathPtr) =>
        {
            try
            {
                if (cancellationToken.IsCancellationRequested) return 0;
                string? current = currentPathPtr == IntPtr.Zero ? null : Marshal.PtrToStringUni(currentPathPtr);
                ReportSnapshot(unchecked((long)completed), unchecked((long)total), current);
                return 1;
            }
            catch
            {
                return 1;
            }
        };

        Native.ItemResultCallback onItemResult = (user, index, pathPtr, result) =>
        {
            try
            {
                string path = Marshal.PtrToStringUni(pathPtr) ?? string.Empty;
                var issue = new ItemIssue((int)index, path, result, ItemResultCodes.Describe(result));
                lock (issuesGate) issues.Add(issue);
                // 推一次当前快照（条目结果也可能在首个字节进度之前到达）。
                ReportSnapshot(0, 0, null);
            }
            catch (Exception ex)
            {
                callbackError = ex;
            }
        };

        int count = request.Items.Count;
        var structs = new Native.CreateItem[count];
        var allocations = new List<IntPtr>(count * 2);
        var error = new char[ErrorCapacity];
        int rc;
        try
        {
            for (int i = 0; i < count; i++)
            {
                var item = request.Items[i];
                IntPtr disk = Marshal.StringToHGlobalUni(item.DiskPath);
                allocations.Add(disk);
                IntPtr arc = Marshal.StringToHGlobalUni(item.ArcPath);
                allocations.Add(arc);
                structs[i] = new Native.CreateItem { DiskPath = disk, ArcPath = arc, IsDir = item.IsDirectory ? 1 : 0 };
            }

            rc = Native.jy_create(
                request.OutputPath,
                request.Format,
                request.Level,
                string.IsNullOrEmpty(request.Password) ? null : request.Password,
                request.EncryptNames ? 1 : 0,
                structs,
                (uint)count,
                onProgress,
                onItemResult,
                IntPtr.Zero,
                error,
                ErrorCapacity);
        }
        finally
        {
            foreach (IntPtr p in allocations) Marshal.FreeHGlobal(p);
        }

        GC.KeepAlive(onProgress);
        GC.KeepAlive(onItemResult);

        if (callbackError != null)
            throw new JianYaException(JianYaErrorCode.Internal, "处理条目结果时发生内部错误：" + callbackError.Message, callbackError);

        if (rc == Native.JY_CANCELLED)
        {
            cancellationToken.ThrowIfCancellationRequested();
            throw new OperationCanceledException("压缩已取消。");
        }
        if (rc < 0)
            throw CreateException(rc, Native.ReadError(error));

        // 正常结束后强制落一次满进度（某些压缩处理器最后一次 SetCompleted 会略小于总量）。
        long finalCompleted = Math.Max(Interlocked.Read(ref lastCompletedBytes), cumulativeBytes);
        long finalTotal = Math.Max(Interlocked.Read(ref lastTotalBytes), cumulativeBytes);
        progress?.Report(new OperationProgress(
            unchecked((ulong)finalCompleted), unchecked((ulong)finalTotal), null, totalItems, totalItems));

        return BuildSummary(issues, issuesGate);
    }

    /// <summary>原子地把 target 更新为 max(target, value)，返回更新后的最大值。</summary>
    private static long MaxAtomic(ref long target, long value)
    {
        long current = Volatile.Read(ref target);
        while (value > current)
        {
            long seen = Interlocked.CompareExchange(ref target, value, current);
            if (seen == current) return value;
            current = seen;
        }
        return current;
    }

    // ------------------------------------------------------------------ 工具

    private static OperationSummary BuildSummary(List<ItemIssue> issues, object gate)
    {
        List<ItemIssue> snapshot;
        lock (gate) snapshot = new List<ItemIssue>(issues);

        int succeeded = 0, skipped = 0, failed = 0;
        foreach (var issue in snapshot)
        {
            if (issue.ResultCode == ItemResultCodes.Ok) succeeded++;
            else if (issue.ResultCode == ItemResultCodes.Skipped) skipped++;
            else failed++;
        }
        return new OperationSummary(snapshot.Count, succeeded, skipped, failed, snapshot);
    }

    private void EnsureInitialized()
    {
        if (!_initialized)
            throw new JianYaException(JianYaErrorCode.NotInitialized, "内核尚未初始化，请先加载 7z.dll。");
    }

    /// <summary>原生侧要求条目序号升序且不重复；这里顺带做一次过滤与排序。</summary>
    private static uint[]? ToSortedIndexArray(IReadOnlyList<int>? indices)
    {
        if (indices is null || indices.Count == 0) return null;
        int[] sorted = indices.Where(i => i >= 0).Distinct().OrderBy(i => i).ToArray();
        if (sorted.Length == 0) return null;
        var result = new uint[sorted.Length];
        for (int i = 0; i < sorted.Length; i++) result[i] = (uint)sorted[i];
        return result;
    }

    private static JianYaException CreateException(int rc, string message)
    {
        JianYaErrorCode code;
        switch (rc)
        {
            case Native.JY_ERR_INVALID_ARG: code = JianYaErrorCode.InvalidArgument; break;
            case Native.JY_ERR_NOT_INITIALIZED: code = JianYaErrorCode.NotInitialized; break;
            case Native.JY_ERR_LOAD_LIBRARY: code = JianYaErrorCode.EngineLoadFailed; break;
            case Native.JY_ERR_IO: code = JianYaErrorCode.Io; break;
            case Native.JY_ERR_OPEN: code = JianYaErrorCode.CannotOpenArchive; break;
            case Native.JY_ERR_PASSWORD_REQUIRED: code = JianYaErrorCode.PasswordRequired; break;
            case Native.JY_ERR_WRONG_PASSWORD: code = JianYaErrorCode.WrongPassword; break;
            case Native.JY_ERR_OPERATION: code = JianYaErrorCode.OperationFailed; break;
            case Native.JY_ERR_INTERNAL: code = JianYaErrorCode.Internal; break;
            default: code = JianYaErrorCode.Unknown; break;
        }
        if (string.IsNullOrWhiteSpace(message)) message = "操作失败（错误码 " + rc + "）。";
        return new JianYaException(code, message);
    }

    /// <summary>原生 FILETIME（UTC）→ 本地时间；0 或越界返回 null。</summary>
    private static DateTime? FromFileTime(ulong fileTime)
    {
        if (fileTime == 0 || fileTime > 0x7FFF_FFFF_FFFF_FFFFUL) return null;
        try
        {
            return DateTime.FromFileTimeUtc(unchecked((long)fileTime)).ToLocalTime();
        }
        catch (ArgumentOutOfRangeException)
        {
            return null;
        }
    }
}