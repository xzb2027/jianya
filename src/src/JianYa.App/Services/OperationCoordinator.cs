using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using JianYa.App.Dialogs;
using JianYa.Core.Engine;
using JianYa.Core.Jobs;
using JianYa.Core.Services;
using JianYa.Core.Settings;

namespace JianYa.App.Services;

/// <summary>一次压缩（含分卷/校验/可选后置哈希）的结果，供主界面与右键命令决定是否弹出哈希结果框。</summary>
public sealed record CompressRunResult(
    OperationState State,
    IReadOnlyList<string> OutputFiles,
    IReadOnlyList<FileHashResult> Hashes,
    string? Warning,
    string? ErrorMessage);

/// <summary>把一次解压/压缩包装成任务 + 模态进度框，并在「已完成」后处理删除/打开目录等收尾。</summary>
public sealed class OperationCoordinator
{
    private readonly IArchiveEngine _engine;
    private readonly AppSettings _settings;
    private readonly Window? _owner;
    private readonly bool _autoCloseProgress;

    public OperationCoordinator(IArchiveEngine engine, AppSettings settings, Window? owner, bool autoCloseProgress = false)
    {
        _engine = engine;
        _settings = settings;
        _owner = owner;
        _autoCloseProgress = autoCloseProgress;
    }

    private IntPtr OwnerWindowHandle
        => _owner != null && _owner.IsVisible ? new WindowInteropHelper(_owner).Handle : IntPtr.Zero;

    [DllImport("user32.dll")]
    private static extern bool EnableWindow(IntPtr hWnd, bool bEnable);

    [DllImport("user32.dll")]
    private static extern bool IsWindowEnabled(IntPtr hWnd);

    /// <summary>
    /// 在界面线程安全地完成删源（含系统“删除文件”确认框）：
    /// 真正的回收/确认操作放到独立 STA 线程；WPF UI 线程只用 DispatcherFrame 继续泵消息，
    /// 所以等待用户在系统框里点“是/否”期间主窗口仍正常绘制，不会死白或假死。
    /// 等待期间禁用主窗口，防止重复触发任务；系统框由 RecycleBin 自动临时置顶并拉到前台。
    /// </summary>
    private SourceDeleteOutcome DeleteSourcesWithSystemDialog(IReadOnlyList<string> paths, out string? deleteError)
    {
        deleteError = null;
        IntPtr owner = OwnerWindowHandle;
        var dispatcher = Application.Current?.Dispatcher;
        bool canPumpUi = dispatcher != null && dispatcher.CheckAccess();
        bool disabledOwner = false;
        try
        {
            if (canPumpUi && owner != IntPtr.Zero && IsWindowEnabled(owner))
            {
                EnableWindow(owner, false);
                disabledOwner = true;
            }

            Task<SourceDeleteResult> task = RecycleBin.MoveToRecycleBinOrConfirmPermanentDeleteAsync(paths, owner);
            if (!canPumpUi || task.IsCompleted)
            {
                SourceDeleteResult direct = task.GetAwaiter().GetResult();
                deleteError = direct.Error;
                return direct.Outcome;
            }

            var frame = new DispatcherFrame();
            task.ContinueWith(_ =>
            {
                try { dispatcher!.BeginInvoke(DispatcherPriority.Normal, new Action(() => frame.Continue = false)); }
                catch { frame.Continue = false; }
            }, TaskScheduler.Default);
            Dispatcher.PushFrame(frame);
            SourceDeleteResult result = task.GetAwaiter().GetResult();
            deleteError = result.Error;
            return result.Outcome;
        }
        finally
        {
            if (disabledOwner && IsWindowEnabled(owner) == false)
            {
                try { EnableWindow(owner, true); } catch { }
            }
        }
    }

    public OperationState RunExtract(ExtractRequest request, string destination, bool deleteSource, bool openFolderAfter)
    {
        var job = new OperationJob("正在解压", "extract");
        var pre = new PreCheckResult();

        JobRunner.Start(job, async (ct, progress) =>
        {
            // 安全护栏必须在只读校验（会真实解压算 CRC）之前：炸弹包不能先耗掉大量 CPU/时间。
            // 列目录失败（非密码问题）会在护栏里按 fail-closed 直接抛出。
            await ExtractSafetyGuard.EnsureSafeAsync(_engine, request, ct).ConfigureAwait(false);

            // 解压前先做一遍只读校验（让 7-Zip 自己算 CRC）。坏包必须在写盘之前拦住：
            // 否则会解出一堆坏文件、却显示"完成"，比直接失败更糟。
            // 校验阶段不往进度条写假 100%，避免随后正式解压时进度条从 100% 跌回去。
            job.SetStage("正在校验压缩包…");
            pre.Verdict = await PreVerifyAsync(request, pre, ct).ConfigureAwait(false);

            if (pre.Verdict == PreCheckVerdict.Corrupted)
            {
                throw new JianYaException(JianYaErrorCode.OperationFailed,
                    "压缩包已损坏：其中 " + pre.FailedCount + " 个条目的数据校验失败，已停止解压，未写入任何文件。");
            }

            job.SetStage("正在解压…");
            return await _engine.ExtractAsync(request, progress, ct).ConfigureAwait(false);
        });

        var dialog = new ProgressDialog(job, _settings, _autoCloseProgress);
        DialogHost.Prepare(dialog, _owner);
        dialog.ShowDialog();

        OperationState state = job.State;
        OperationSummary? summary = job.Summary;
        AppLog.Info("解压结束：" + request.ArchivePath + " -> " + destination + "，状态=" + state +
                    (summary != null ? "，成功=" + summary.SucceededCount + "，跳过=" + summary.SkippedCount + "，失败=" + summary.FailedCount : string.Empty) +
                    (deleteSource ? "，请求删源=True" : "，请求删源=False"));

        if (state == OperationState.Completed)
        {
            var notes = new List<string>();
            if (pre.Verdict == PreCheckVerdict.Damaged)
            {
                notes.Add("这个包的结构不完整（比如末尾缺了一截），已尽量解出还能恢复的条目。");
            }

            bool skippedAny = (summary?.SkippedCount ?? 0) > 0;
            bool failedAny = (summary?.FailedCount ?? 0) > 0;
            // 删源硬门槛：只有「预检通过 + 无跳过 + 无失败 + 任务 Completed」才允许回收源包；
            // 结构残缺、预检被跳过或有同名文件被跳过时宁可保留源包，避免用户丢掉还没解出的内容。
            bool canRecycleSource = deleteSource && pre.Verdict == PreCheckVerdict.Clean &&
                                    summary != null && summary.SkippedCount == 0 && summary.FailedCount == 0;
            if (deleteSource && !canRecycleSource)
            {
                if (pre.Verdict != PreCheckVerdict.Clean)
                {
                    notes.Add(pre.Verdict == PreCheckVerdict.Damaged
                        ? "源压缩包已保留。"
                        : "解压前校验未能完成（可能需要密码），源压缩包已保留。");
                }
                else if (skippedAny)
                {
                    notes.Add("有 " + summary!.SkippedCount + " 个同名文件按策略被跳过，源压缩包已保留。");
                }
                else if (failedAny)
                {
                    notes.Add("有 " + summary!.FailedCount + " 个条目处理失败，源压缩包已保留。");
                }
            }
            if (notes.Count > 0)
            {
                DialogHost.ShowMessage(_owner, string.Join("\n", notes), MessageBoxButton.OK, MessageBoxImage.Warning);
            }

            if (canRecycleSource)
            {
                // .001 分卷要连同 .002/.003… 一起回收，不能只删掉 .001。
                IReadOnlyList<string> sourceParts = VolumeService.GetVolumeParts(request.ArchivePath);
                if (sourceParts.Count == 0) sourceParts = new[] { request.ArchivePath };
                SourceDeleteOutcome outcome = DeleteSourcesWithSystemDialog(sourceParts, out string? deleteError);
                if (outcome == SourceDeleteOutcome.Cancelled)
                {
                    AppLog.Info("用户取消了永久删除，解压后的源压缩包已保留：" + request.ArchivePath);
                }
                else if (outcome == SourceDeleteOutcome.Failed)
                {
                    AppLog.Warn("解压后删除源包失败：" + request.ArchivePath + "；" + deleteError);
                }
            }
            if (openFolderAfter || _settings.OpenFolderAfterExtract)
            {
                OpenFolder(destination);
            }
            // 解压结果与删除源包都可能改变资源管理器视图，主动通知刷新（含新建顶层目录的父目录）
            ShellNotifier.NotifyDirectoryUpdated(destination);
            ShellNotifier.NotifyDirectoryOf(destination);
        }
        return state;
    }

    /// <summary>测试压缩包（只读校验，不写盘）：返回任务终态与汇总，供界面显示通过/失败。</summary>
    public OperationState RunTest(string archivePath, IReadOnlyList<int>? indices, string? password, int totalItems,
        out OperationSummary? summary, out string? error)
    {
        var job = new OperationJob("正在测试压缩包", "test");
        JobRunner.Start(job, (ct, progress) => _engine.TestAsync(
            new TestRequest(archivePath, indices, password, totalItems), progress, ct));

        var dialog = new ProgressDialog(job, _settings, _autoCloseProgress);
        DialogHost.Prepare(dialog, _owner);
        dialog.ShowDialog();

        summary = job.Summary;
        error = job.ErrorMessage;
        return job.State;
    }

    /// <summary>
    /// 压缩主流程：创建 →（并删除时）整包只读校验 →（分卷时）后台切分 + 分卷哈希复验 →（可选）计算最终文件哈希。
    /// hashAlgorithm 为 null 表示不计算哈希；非 null 时失败只给警告，不影响已成功的压缩。
    /// </summary>
    public CompressRunResult RunCompress(CreateRequest request, long volumeBytes, IReadOnlyList<string> deleteAfterPaths,
        bool openFolderAfter, HashAlgorithmKind? hashAlgorithm = null)
    {
        bool verifyBeforeDelete = deleteAfterPaths.Count > 0;
        bool splitRequested = volumeBytes > 0;
        var resultGate = new object();
        string[] outputFiles = new[] { request.OutputPath };
        IReadOnlyList<FileHashResult> hashes = Array.Empty<FileHashResult>();
        string? hashWarning = null;

        var job = new OperationJob("正在压缩", "compress");
        JobRunner.Start(job, async (ct, progress) =>
        {
            OperationSummary created = await _engine.CreateAsync(request, progress, ct).ConfigureAwait(false);

            if (verifyBeforeDelete)
            {
                // 「并删除」要做到无感：校验放进同一个进度框，包写完后立刻回读逐条校验，
                // 通过才允许删除；不通过就抛错让任务落「失败」，源文件原地保留。
                // 进度条已经到 100%，校验阶段改为阶段提示，不把进度重置到 0。
                job.SetStage("正在校验压缩包…");
                await VerifyArchiveAsync(request, ct).ConfigureAwait(false);
            }

            IReadOnlyList<string> finalFiles = new[] { request.OutputPath };
            if (splitRequested)
            {
                job.SetStage("正在切分分卷…");
                string expectedHash = FileHashService.ComputeSha256Hex(request.OutputPath, ct);
                IReadOnlyList<string> parts = VolumeService.Split(request.OutputPath, volumeBytes, ct);
                finalFiles = parts;
                job.SetStage("正在校验分卷…");
                try
                {
                    VolumeService.VerifyVolumes(parts, expectedHash, ct);
                }
                catch
                {
                    // 分卷复验失败：清掉这次切出的坏分卷，避免被当成可用成品；源文件仍在，可重新压缩。
                    foreach (string part in parts) VolumeService.TryDelete(part);
                    throw;
                }
                lock (resultGate) outputFiles = ToArray(parts);
            }

            if (hashAlgorithm.HasValue)
            {
                job.SetStage("正在计算哈希值…");
                try
                {
                    IReadOnlyList<FileHashResult> computed = FileHashService.ComputeMany(finalFiles, hashAlgorithm.Value, ct);
                    lock (resultGate) hashes = computed;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    // 压缩本身已经成功：哈希只是附加信息，失败只给警告，不把任务改判失败。
                    lock (resultGate) hashWarning = ex.Message;
                    AppLog.Error("压缩后哈希计算失败：" + request.OutputPath, ex);
                }
            }
            return created;
        });

        var dialog = new ProgressDialog(job, _settings, _autoCloseProgress);
        DialogHost.Prepare(dialog, _owner);
        dialog.ShowDialog();

        OperationState state = job.State;
        IReadOnlyList<string> finalOutputs;
        IReadOnlyList<FileHashResult> finalHashes;
        string? warning;
        lock (resultGate)
        {
            finalOutputs = state == OperationState.Completed ? outputFiles : Array.Empty<string>();
            finalHashes = state == OperationState.Completed ? hashes : Array.Empty<FileHashResult>();
            warning = hashWarning;
        }
        AppLog.Info("压缩结束：" + request.OutputPath + "，状态=" + state +
                    (volumeBytes > 0 ? "，分卷字节=" + volumeBytes : string.Empty) +
                    (deleteAfterPaths.Count > 0 ? "，请求删源=" + deleteAfterPaths.Count + " 项" : string.Empty) +
                    (hashAlgorithm.HasValue ? "，哈希=" + hashAlgorithm.Value : string.Empty));

        if (state == OperationState.Completed)
        {
            if (!string.IsNullOrEmpty(warning))
            {
                DialogHost.ShowMessage(_owner, "压缩已完成，但哈希值计算失败：" + warning, MessageBoxButton.OK, MessageBoxImage.Warning);
            }
            if (deleteAfterPaths.Count > 0)
            {
                SourceDeleteOutcome outcome = DeleteSourcesWithSystemDialog(deleteAfterPaths, out string? deleteError);
                if (outcome == SourceDeleteOutcome.Cancelled)
                {
                    AppLog.Info("用户取消了永久删除，压缩后的源文件已保留：" + string.Join(";", deleteAfterPaths));
                }
                else if (outcome == SourceDeleteOutcome.Failed)
                {
                    AppLog.Warn("压缩后删除源文件失败：" + string.Join(";", deleteAfterPaths) + "；" + deleteError);
                }
            }
            if (openFolderAfter || _settings.OpenFolderAfterExtract)
            {
                string openPath = finalOutputs.Count > 0 ? finalOutputs[0] : request.OutputPath;
                OpenFolder(Path.GetDirectoryName(openPath) ?? ".");
            }
            // 新建/分卷压缩包及删源后的目录变化，主动通知资源管理器刷新，不必手动按 F5
            foreach (string output in finalOutputs)
            {
                ShellNotifier.NotifyCreated(output);
                ShellNotifier.NotifyDirectoryOf(output);
            }
            ShellNotifier.NotifyDirectoryOf(request.OutputPath);
        }
        else if (state == OperationState.CompletedWithErrors && deleteAfterPaths.Count > 0)
        {
            DialogHost.ShowMessage(_owner,
                "有 " + (job.Summary?.FailedCount ?? 0) + " 个条目没能写进压缩包，源文件未删除。",
                MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        return new CompressRunResult(state, finalOutputs, finalHashes, warning, job.ErrorMessage);
    }

    private static string[] ToArray(IReadOnlyList<string> list)
    {
        var array = new string[list.Count];
        for (int i = 0; i < list.Count; i++) array[i] = list[i];
        return array;
    }

    /// <summary>
    /// 「并删除」前的校验。两道关都过才放行：
    /// 1) 包内文件条目数必须与写入清单一一对应（防丢条目）；
    /// 2) 逐条解压（7-Zip 自己算 CRC）全部通过（防写坏、防截断）。
    /// 任一条不过就抛异常，任务落「失败」，源文件不会被删。
    /// </summary>
    private async Task VerifyArchiveAsync(CreateRequest request, CancellationToken cancellationToken)
    {
        ArchiveListing listing = await _engine.ListAsync(request.OutputPath, request.Password, cancellationToken).ConfigureAwait(false);

        int expectedFiles = 0;
        foreach (CreateItemSpec item in request.Items)
        {
            if (!item.IsDirectory) expectedFiles++;
        }

        int actualFiles = 0;
        foreach (ArchiveEntry entry in listing.Entries)
        {
            if (!entry.IsDirectory) actualFiles++;
        }

        if (actualFiles != expectedFiles)
        {
            throw new JianYaException(JianYaErrorCode.OperationFailed,
                "压缩包校验未通过：包内 " + actualFiles + " 个文件，应有 " + expectedFiles + " 个，源文件未删除。");
        }

        OperationSummary check = await _engine.TestAsync(
            new TestRequest(request.OutputPath, null, request.Password, request.TotalItems),
            null,
            cancellationToken).ConfigureAwait(false);

        if (check.HasErrors)
        {
            throw new JianYaException(JianYaErrorCode.OperationFailed,
                "压缩包校验未通过：" + check.FailedCount + " 个条目读取校验失败，源文件未删除。");
        }
    }

    /// <summary>解压前置校验的判定结果。</summary>
    private enum PreCheckVerdict
    {
        /// <summary>没法校验（要密码等），交给原有解压流程处理。</summary>
        Skipped,
        /// <summary>校验通过，可以放心解压。</summary>
        Clean,
        /// <summary>有条目数据校验失败：坏包，禁止解压。</summary>
        Corrupted,
        /// <summary>结构不完整但条目本身读得出来：仍解压，事后提示一句。</summary>
        Damaged,
    }

    private sealed class PreCheckResult
    {
        public PreCheckVerdict Verdict = PreCheckVerdict.Skipped;
        public int FailedCount;
    }

    /// <summary>
    /// 解压前跑一遍 TestAsync（7-Zip 逐条算 CRC，不写盘）。
    /// 分类原则：CRC 明显不符就拦住；只是结构残缺就放行、解完再提示；密码类不在这里拦。
    /// 不把校验进度写进界面进度条（避免与正式解压的 0→100 打架）；阶段提示由 job.Stage 负责。
    /// </summary>
    private async Task<PreCheckVerdict> PreVerifyAsync(ExtractRequest request, PreCheckResult pre, CancellationToken cancellationToken)
    {
        try
        {
            OperationSummary check = await _engine.TestAsync(
                new TestRequest(request.ArchivePath, request.Indices, request.Password, request.TotalItems),
                null,
                cancellationToken).ConfigureAwait(false);

            if (check.HasErrors)
            {
                pre.FailedCount = check.FailedCount;
                return PreCheckVerdict.Corrupted;
            }
            return PreCheckVerdict.Clean;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (JianYaException ex) when (ex.Code is JianYaErrorCode.PasswordRequired or JianYaErrorCode.WrongPassword)
        {
            return PreCheckVerdict.Skipped;
        }
        catch (JianYaException)
        {
            return PreCheckVerdict.Damaged;
        }
    }

    public static void OpenFolder(string directory)
    {
        try
        {
            if (!Directory.Exists(directory)) return;
            Process.Start(new ProcessStartInfo("explorer.exe", "\"" + directory + "\"") { UseShellExecute = true });
        }
        catch { }
    }

    /// <summary>若 path 已存在，在扩展名前追加 " (2)"、" (3)"… 直到不冲突；分卷 .001 同理。</summary>
    public static string UniquePath(string path)
    {
        if (!File.Exists(path) && !Directory.Exists(path)) return path;
        string dir = Path.GetDirectoryName(path) ?? string.Empty;
        string name = Path.GetFileName(path);
        string stem = Path.GetFileNameWithoutExtension(name);
        string ext = Path.GetExtension(name);
        if (ext.Equals(".001", StringComparison.OrdinalIgnoreCase))
        {
            // "a.7z.001" → stem 取 ".7z" 之前
            string outerStem = Path.GetFileNameWithoutExtension(stem);
            string outerExt = Path.GetExtension(stem);
            stem = outerStem;
            ext = outerExt + ext;
        }
        if (string.IsNullOrEmpty(stem)) stem = "压缩包";
        for (int n = 2; n < 10000; n++)
        {
            string candidate = Path.Combine(dir, stem + " (" + n + ")" + ext);
            if (!File.Exists(candidate)) return candidate;
        }
        return path;
    }
}