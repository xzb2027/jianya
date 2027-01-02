using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JianYa.Core.Engine;
using JianYa.Core.Interop;
using JianYa.Core.Jobs;
using JianYa.Core.Services;
using JianYa.Core.Settings;

namespace JianYa.Smoke;

internal static class Program
{
    private static readonly string ProjectRoot = Environment.GetEnvironmentVariable("JIANYA_ROOT") is { Length: > 0 } envRoot ? envRoot : @"D:\简压";
    private static readonly string Root = Path.Combine(ProjectRoot, "testdata");
    private static readonly string SevenZipDll = Path.Combine(ProjectRoot, @"vendor\7z\x64\7z.dll");
    private static readonly string SevenZipExe = Environment.GetEnvironmentVariable("JIANYA_7Z_EXE") is { Length: > 0 } env7z ? env7z : Path.Combine(ProjectRoot, @"_work\dl\7z2606\7z.exe");

    private static int _passed;
    private static int _failed;

    private static void Check(string name, bool ok, string? detail = null)
    {
        if (ok)
        {
            _passed++;
            Console.WriteLine("[PASS] " + name + (detail != null ? "  (" + detail + ")" : ""));
        }
        else
        {
            _failed++;
            Console.WriteLine("[FAIL] " + name + (detail != null ? "  (" + detail + ")" : ""));
        }
    }

    private static int Main()
    {
        Console.OutputEncoding = Encoding.UTF8;
        try
        {
            return RunAsync().GetAwaiter().GetResult();
        }
        catch (Exception ex)
        {
            Console.WriteLine("UNHANDLED: " + ex);
            return 99;
        }
    }

    private static async Task<int> RunAsync()
    {
        Console.OutputEncoding = Encoding.UTF8;
        if (Directory.Exists(Root)) Directory.Delete(Root, true);
        Directory.CreateDirectory(Root);

        string src = Path.Combine(Root, "src");
        Directory.CreateDirectory(Path.Combine(src, "sub"));
        Directory.CreateDirectory(Path.Combine(src, "empty"));
        File.WriteAllText(Path.Combine(src, "hello.txt"), "你好，简压！\nHello JianYa.\n", new UTF8Encoding(false));
        var rnd = new Random(20261221);
        byte[] blob = new byte[300 * 1024];
        rnd.NextBytes(blob);
        File.WriteAllBytes(Path.Combine(src, "sub", "b.bin"), blob);
        string expectedHelloHash = Sha(Path.Combine(src, "hello.txt"));

        // 右键「高级压缩」默认输出目录：单文件夹必须落在父目录，不能落进待压缩文件夹内部
        string advParent = Path.Combine(Root, "adv_parent");
        string advFolder = Path.Combine(advParent, "待压缩文件夹");
        string advSibling = Path.Combine(advParent, "另一个文件夹");
        Directory.CreateDirectory(advFolder);
        Directory.CreateDirectory(advSibling);
        string advSingleDir = CompressOutputPlanner.ResolveOutputDirectory(new[] { advFolder });
        Check("advanced compress single folder outputs to parent (not inside source)",
            string.Equals(Path.GetFullPath(advSingleDir), Path.GetFullPath(advParent), StringComparison.OrdinalIgnoreCase)
            && !string.Equals(Path.GetFullPath(advSingleDir), Path.GetFullPath(advFolder), StringComparison.OrdinalIgnoreCase),
            advSingleDir);
        string advMultiDir = CompressOutputPlanner.ResolveOutputDirectory(new[] { advFolder, advSibling });
        Check("advanced compress multi folders output to common parent",
            string.Equals(Path.GetFullPath(advMultiDir), Path.GetFullPath(advParent), StringComparison.OrdinalIgnoreCase),
            advMultiDir);
        string expectedBinHash = Sha(Path.Combine(src, "sub", "b.bin"));

        var engine = new NativeArchiveEngine();
        engine.Initialize(SevenZipDll);
        Check("engine.Initialize + ABI=2", engine.IsInitialized);

        var items = new List<CreateItemSpec>
        {
            new(src, "src", true),
            new(Path.Combine(src, "hello.txt"), @"src\hello.txt", false),
            new(Path.Combine(src, "sub"), @"src\sub", true),
            new(Path.Combine(src, "sub", "b.bin"), @"src\sub\b.bin", false),
            new(Path.Combine(src, "empty"), @"src\empty", true),
        };

        // ---------- 1. 7z 无密码 ----------
        string out7z = Path.Combine(Root, "out_plain.7z");
        var createProgress = new List<OperationProgress>();
        var progress = new SyncProgress(p => { lock (createProgress) createProgress.Add(p); });
        var csum = await engine.CreateAsync(new CreateRequest(out7z, "7z", 5, null, false, items, items.Count), progress);
        Check("create 7z plain", File.Exists(out7z) && csum.FailedCount == 0 && csum.SucceededCount == items.Count,
            $"items={csum.ReportedCount}, progressReports={createProgress.Count}");
        Check("7z.exe test out_plain.7z", Run7z("t", out7z, null) == 0);

        static bool HasItemProgress(List<OperationProgress> log, int expected)
        {
            lock (log)
            {
                return log.Any(p => p.TotalItems == expected && p.CompletedItems > 0 && p.CompletedItems < expected)
                    && log.Any(p => p.TotalItems == expected && p.CompletedItems == expected);
            }
        }
        string ProgressTrace(List<OperationProgress> log)
        {
            lock (log) return string.Join(",", log.Select(p => p.CompletedItems + "/" + p.TotalItems).Distinct());
        }

        var listing = await engine.ListAsync(out7z, null);
        Check("list 7z entries", listing.Entries.Count >= 4 && listing.Info.Format.ToLowerInvariant() == "7z",
            $"count={listing.Entries.Count}, fmt={listing.Info.Format}");

        string ext7z = Path.Combine(Root, "extract_7z");
        var esum = await engine.ExtractAsync(new ExtractRequest(out7z, null, ext7z, null, OverwritePolicy.Rename, true, true, listing.Entries.Count), null);
        Check("extract 7z ok", esum.SucceededCount > 0 && esum.FailedCount == 0, $"ok={esum.SucceededCount}, fail={esum.FailedCount}");
        Check("extract 7z content equal", Sha(Path.Combine(ext7z, "src", "hello.txt")) == expectedHelloHash && Sha(Path.Combine(ext7z, "src", "sub", "b.bin")) == expectedBinHash);
        Check("extract 7z empty dir exists", Directory.Exists(Path.Combine(ext7z, "src", "empty")));
        Check("no .jytmp leftovers", Directory.GetFiles(Root, "*.jytmp", SearchOption.AllDirectories).Length == 0);

        // ---------- 2. zip 加密（AES256） ----------
        string outZip = Path.Combine(Root, "out_enc.zip");
        string pwd = "Jy#2026";
        var zipProgress = new List<OperationProgress>();
        var zipProgressSink = new SyncProgress(p => { lock (zipProgress) zipProgress.Add(p); });
        var csumZip = await engine.CreateAsync(new CreateRequest(outZip, "zip", 5, pwd, false, items, items.Count), zipProgressSink);
        Check("create zip encrypted", File.Exists(outZip) && csumZip.FailedCount == 0);
        Check("create item progress advances during compression (7z + zip)",
            HasItemProgress(createProgress, items.Count) && HasItemProgress(zipProgress, items.Count),
            $"7z=[{ProgressTrace(createProgress)}], zip=[{ProgressTrace(zipProgress)}]");
        Check("7z.exe test out_enc.zip", Run7z("t", outZip, pwd) == 0);
        Check("7z.exe test out_enc.zip wrong pwd fails", Run7z("t", outZip, "wrong") != 0);

        var zipList = await engine.ListAsync(outZip, null);
        Check("list zip without password (entries encrypted flag)", zipList.Entries.Any(e => e.IsEncrypted), "encrypted=" + zipList.Info.IsEncrypted);

        string extZipWrong = Path.Combine(Root, "extract_zip_wrong");
        try
        {
            var wrongSummary = await engine.ExtractAsync(new ExtractRequest(outZip, null, extZipWrong, "definitely-wrong", OverwritePolicy.Rename, true, true, zipList.Entries.Count), null);
            Check("extract zip wrong password reports failures", wrongSummary.FailedCount > 0, $"fail={wrongSummary.FailedCount}");
        }
        catch (JianYaException ex)
        {
            Check("extract zip wrong password reports failure (exception)",
                ex.Code == JianYaErrorCode.WrongPassword || ex.Code == JianYaErrorCode.OperationFailed || ex.Code == JianYaErrorCode.CannotOpenArchive,
                ex.Code + ": " + ex.Message);
        }
        Check("wrong password leaves no final files / temp", !Directory.Exists(extZipWrong) || Directory.GetFiles(extZipWrong, "*", SearchOption.AllDirectories).Length == 0);

        string extZip = Path.Combine(Root, "extract_zip");
        var zipSummary = await engine.ExtractAsync(new ExtractRequest(outZip, null, extZip, pwd, OverwritePolicy.Rename, true, true, zipList.Entries.Count), null);
        Check("extract zip correct password", zipSummary.FailedCount == 0 && zipSummary.SucceededCount > 0, $"ok={zipSummary.SucceededCount}");
        Check("extract zip content equal", Sha(Path.Combine(extZip, "src", "hello.txt")) == expectedHelloHash && Sha(Path.Combine(extZip, "src", "sub", "b.bin")) == expectedBinHash);

        // ---------- 3. 7z 加密 + 加密文件名 ----------
        string out7zEnc = Path.Combine(Root, "out_enc.7z");
        var csum7e = await engine.CreateAsync(new CreateRequest(out7zEnc, "7z", 7, pwd, true, items, items.Count), null);
        Check("create 7z encrypted headers", File.Exists(out7zEnc) && csum7e.FailedCount == 0);
        Check("7z.exe test out_enc.7z", Run7z("t", out7zEnc, pwd) == 0);

        bool pwdRequired = false;
        try { await engine.ListAsync(out7zEnc, null); }
        catch (JianYaException ex) { pwdRequired = ex.Code == JianYaErrorCode.PasswordRequired || ex.Code == JianYaErrorCode.WrongPassword; }
        Check("list encrypted-header 7z without password -> password error", pwdRequired);

        bool wrongPwd = false;
        try { await engine.ListAsync(out7zEnc, "bad-password"); }
        catch (JianYaException ex) { wrongPwd = ex.Code == JianYaErrorCode.WrongPassword || ex.Code == JianYaErrorCode.PasswordRequired || ex.Code == JianYaErrorCode.CannotOpenArchive; }
        Check("list encrypted-header 7z with wrong password -> error", wrongPwd);

        var list7e = await engine.ListAsync(out7zEnc, pwd);
        Check("list encrypted-header 7z with password", list7e.Entries.Count >= 4);
        string ext7e = Path.Combine(Root, "extract_7z_enc");
        var sum7e = await engine.ExtractAsync(new ExtractRequest(out7zEnc, null, ext7e, pwd, OverwritePolicy.Rename, true, true, list7e.Entries.Count), null);
        Check("extract 7z encrypted ok", sum7e.FailedCount == 0 && Sha(Path.Combine(ext7e, "src", "sub", "b.bin")) == expectedBinHash);

        // ---------- 4. 分卷 ----------
        string out7zVol = Path.Combine(Root, "vol.7z");
        File.Copy(out7z, out7zVol);
        var parts = VolumeService.Split(out7zVol, 64 * 1024);
        Check("split into volumes", parts.Count >= 2 && !File.Exists(out7zVol) && File.Exists(out7zVol + ".001"), $"parts={parts.Count}");
        var volList = await engine.ListAsync(out7zVol + ".001", null);
        Check("list multi-volume .001", volList.Entries.Count == listing.Entries.Count, $"entries={volList.Entries.Count}");
        string extVol = Path.Combine(Root, "extract_vol");
        var volSum = await engine.ExtractAsync(new ExtractRequest(out7zVol + ".001", null, extVol, null, OverwritePolicy.Rename, true, true, volList.Entries.Count), null);
        Check("extract multi-volume .001", volSum.FailedCount == 0 && Sha(Path.Combine(extVol, "src", "sub", "b.bin")) == expectedBinHash);
        Check("volume temp cleaned", Directory.GetFiles(Root, "*.tmp", SearchOption.AllDirectories).Length == 0);

        // ---------- 5. 覆盖策略（自动重命名 / 跳过） ----------
        string extRename = Path.Combine(Root, "extract_rename");
        await engine.ExtractAsync(new ExtractRequest(out7z, null, extRename, null, OverwritePolicy.Rename, true, true, listing.Entries.Count), null);
        var renameSum = await engine.ExtractAsync(new ExtractRequest(out7z, null, extRename, null, OverwritePolicy.Rename, true, true, listing.Entries.Count), null);
        Check("overwrite=Rename creates renamed copy", renameSum.FailedCount == 0 && File.Exists(Path.Combine(extRename, "src", "hello (1).txt")),
            "files=" + string.Join(",", Directory.GetFiles(Path.Combine(extRename, "src")).Select(Path.GetFileName)));
        var skipSum = await engine.ExtractAsync(new ExtractRequest(out7z, null, extRename, null, OverwritePolicy.Skip, true, true, listing.Entries.Count), null);
        Check("overwrite=Skip skips existing files", skipSum.SkippedCount > 0 && skipSum.FailedCount == 0, $"skipped={skipSum.SkippedCount}");

        // ---------- 5b. 安全写入：临时文件不撞名 / 压缩不覆盖源 / 失败保留旧压缩包 ----------
        string tempSrcDir = Path.Combine(Root, "safety_src");
        Directory.CreateDirectory(tempSrcDir);
        string pairBase = Path.Combine(tempSrcDir, "pair.txt");
        File.WriteAllText(pairBase, "PAIR-MAIN");
        File.WriteAllText(pairBase + ".jytmp", "PAIR-USER-JYTMP");
        string pairZip = Path.Combine(Root, "pair.zip");
        var pairItems = new List<CreateItemSpec>
        {
            new(pairBase + ".jytmp", "pair.txt.jytmp", false),
            new(pairBase, "pair.txt", false),
        };
        await engine.CreateAsync(new CreateRequest(pairZip, "zip", 5, null, false, pairItems, pairItems.Count), null);
        string pairOut = Path.Combine(Root, "pair_out");
        Directory.CreateDirectory(pairOut);
        File.WriteAllText(Path.Combine(pairOut, "pair.txt"), "OLD-MAIN");
        File.WriteAllText(Path.Combine(pairOut, "pair.txt.jytmp"), "OLD-USER-JYTMP");
        var pairSum = await engine.ExtractAsync(new ExtractRequest(pairZip, null, pairOut, null, OverwritePolicy.Overwrite, true, true, 2), null);
        bool pairOk = pairSum.FailedCount == 0
            && File.ReadAllText(Path.Combine(pairOut, "pair.txt")) == "PAIR-MAIN"
            && File.ReadAllText(Path.Combine(pairOut, "pair.txt.jytmp")) == "PAIR-USER-JYTMP";
        Check("safe-write extract never clobbers existing .jytmp / paired entries", pairOk,
            $"fail={pairSum.FailedCount}");

        string selfZip = Path.Combine(Root, "self_source.zip");
        File.Copy(outZip, selfZip);
        string selfHash = Sha(selfZip);
        bool selfRejected = false;
        try
        {
            var selfItems = new List<CreateItemSpec> { new(selfZip, "self_source.zip", false) };
            await engine.CreateAsync(new CreateRequest(selfZip, "zip", 5, null, false, selfItems, 1), null);
        }
        catch (JianYaException ex)
        {
            selfRejected = ex.Code == JianYaErrorCode.InvalidArgument;
        }
        Check("create rejects output == source (source untouched)",
            selfRejected && File.Exists(selfZip) && Sha(selfZip) == selfHash, $"rejected={selfRejected}");

        string keepTarget = Path.Combine(Root, "keep_existing.zip");
        byte[] marker = Encoding.UTF8.GetBytes("ORIGINAL-ARCHIVE-CONTENT");
        File.WriteAllBytes(keepTarget, marker);
        string lockedSource = Path.Combine(Root, "locked_source.bin");
        File.WriteAllBytes(lockedSource, new byte[128 * 1024]);
        bool createFailed = false;
        using (var hold = new FileStream(lockedSource, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            try
            {
                var lockItems = new List<CreateItemSpec> { new(lockedSource, "locked_source.bin", false) };
                var lockSum = await engine.CreateAsync(new CreateRequest(keepTarget, "zip", 5, null, false, lockItems, 1), null);
                createFailed = lockSum.HasErrors;
            }
            catch (Exception)
            {
                createFailed = true;
            }
        }
        byte[] keepAfter = File.Exists(keepTarget) ? File.ReadAllBytes(keepTarget) : Array.Empty<byte>();
        bool keepPreserved = keepAfter.Length == marker.Length && keepAfter.AsSpan().SequenceEqual(marker);
        int strayTemp = Directory.GetFiles(Root, "*.jytmp", SearchOption.TopDirectoryOnly).Length;
        Check("failed create keeps pre-existing archive intact and leaves no temp",
            createFailed && keepPreserved && strayTemp == 0,
            $"failed={createFailed}, preserved={keepPreserved}, tmp={strayTemp}");

        // ---------- 6. 状态机 / 任务 ----------
        Check("terminal Completed immutable", !OperationStateMachine.CanTransition(OperationState.Completed, OperationState.Running) && OperationStateMachine.IsTerminal(OperationState.Failed));
        var job = new OperationJob("测试", "extract");
        Check("job Begin -> Preparing", job.Begin() && job.State == OperationState.Preparing);
        Check("job Preparing -> Running", job.TryTransition(OperationState.Running));
        job.ReportProgress(new OperationProgress(50, 100, "a.txt", 1, 2));
        var snap1 = job.Snapshot(out ulong c1, out ulong t1, out _, out int ci1, out _);
        Check("job progress in Running", snap1 == OperationState.Running && c1 == 50 && t1 == 100 && ci1 == 1);
        Check("job pause only in Running", job.RequestPause() && job.State == OperationState.Paused);
        job.ReportProgress(new OperationProgress(99, 100, "b.txt", 2, 2));
        job.Snapshot(out ulong c2, out _, out _, out _, out _);
        Check("progress ignored while Paused", c2 == 50);
        Check("job resume", job.RequestResume() && job.State == OperationState.Running);
        job.ReportProgress(new OperationProgress(80, 100, "b.txt", 2, 2));
        job.Snapshot(out ulong c3, out _, out _, out _, out _);
        Check("progress advances after resume", c3 == 80);
        Check("job cancel -> Cancelling", job.RequestCancel() && job.State == OperationState.Cancelling);
        job.Finish(OperationState.Cancelled);
        Check("job finish -> Cancelled terminal", job.State == OperationState.Cancelled && !job.RequestCancel());
        job.Dispose();

        // 真实取消：大文件压缩中途取消
        string bigFile = Path.Combine(Root, "big.bin");
        byte[] big = new byte[24 * 1024 * 1024];
        new Random(7).NextBytes(big);
        File.WriteAllBytes(bigFile, big);
        string outCancel = Path.Combine(Root, "cancelled.7z");
        var cancelJob = new OperationJob("取消测试", "compress");
        var bigItems = new List<CreateItemSpec> { new(bigFile, "big.bin", false) };
        JobRunner.Start(cancelJob, (ct, p) => engine.CreateAsync(new CreateRequest(outCancel, "7z", 9, null, false, bigItems, 1), p, ct));
        for (int i = 0; i < 60 && cancelJob.State != OperationState.Running; i++) await Task.Delay(10);
        cancelJob.RequestCancel();
        for (int i = 0; i < 500 && !OperationStateMachine.IsTerminal(cancelJob.State); i++) await Task.Delay(10);
        Check("real cancel ends Cancelled and removes partial archive", cancelJob.State == OperationState.Cancelled && !File.Exists(outCancel),
            $"state={cancelJob.State}, exists={File.Exists(outCancel)}");
        cancelJob.Dispose();

        // 取消竞态：任务在真正进入 Running 之前就被取消，也必须落到 Cancelled 终态且不执行任务体。
        var preCancelJob = new OperationJob("取消竞态测试", "compress");
        bool preCancelWorkRan = false;
        preCancelJob.RequestCancel();
        JobRunner.Start(preCancelJob, (ct, p) =>
        {
            preCancelWorkRan = true;
            return Task.FromResult<OperationSummary>(null!);
        });
        for (int i = 0; i < 200 && !OperationStateMachine.IsTerminal(preCancelJob.State); i++) await Task.Delay(10);
        Check("pre-start cancel lands terminal Cancelled and never runs work",
            preCancelJob.State == OperationState.Cancelled && !preCancelWorkRan, $"state={preCancelJob.State}");
        preCancelJob.Dispose();
        string outPause = Path.Combine(Root, "paused.7z");
        var pauseJob = new OperationJob("暂停测试", "compress");
        JobRunner.Start(pauseJob, (ct, p) => engine.CreateAsync(new CreateRequest(outPause, "7z", 9, null, false, bigItems, 1), p, ct));
        for (int i = 0; i < 80 && pauseJob.State != OperationState.Running; i++) await Task.Delay(10);
        bool paused = pauseJob.RequestPause();
        Check("pause running job", paused && pauseJob.State == OperationState.Paused);
        await Task.Delay(200);
        Check("state stays Paused while blocked", pauseJob.State == OperationState.Paused);
        bool resumed = pauseJob.RequestResume();
        for (int i = 0; i < 2000 && !OperationStateMachine.IsTerminal(pauseJob.State); i++) await Task.Delay(10);
        Check("resume -> Completed and output exists", resumed && pauseJob.State == OperationState.Completed && File.Exists(outPause),
            $"state={pauseJob.State}");
        pauseJob.Dispose();

        // ---------- 7. 回收站（只允许真正进入回收站：用 SHQueryRecycleBinW 项目数核验，不把「永久删除」当成功） ----------
        string probe = Path.Combine(Root, "recycle_probe.txt");
        File.WriteAllText(probe, "probe");
        long? recycleLimit = RecycleBin.GetRecycleBinMaxBytes(Root);
        bool hasBefore = RecycleBin.TryGetRecycleBinInfo(Root, out _, out long beforeItems);
        bool recycled = RecycleBin.MoveToRecycleBin(new[] { probe }, out string? probeError);
        bool hasAfter = RecycleBin.TryGetRecycleBinInfo(Root, out _, out long afterItems);
        bool smallRecycleOk = recycled && !File.Exists(probe) && hasBefore && hasAfter && afterItems == beforeItems + 1;
        Check("RecycleBin small item truly enters recycle bin (item count +1)", smallRecycleOk,
            $"moved={recycled}, exists={File.Exists(probe)}, items={beforeItems}->{afterItems}, limit={recycleLimit}, error={probeError}");

        // 超过该卷回收站容量上限的探针：只允许两种结果——真的进回收站（项目数 +1），
        // 或者系统拒绝回收且源文件仍在原地；源文件消失但回收站项目数没变 = 静默永久删除，判失败。
        if (recycleLimit is > 0 && recycleLimit.Value <= 64L * 1024 * 1024)
        {
            string bigProbe = Path.Combine(Root, "recycle_oversize_probe.bin");
            using (var fs = new FileStream(bigProbe, FileMode.Create, FileAccess.Write))
            {
                fs.SetLength(recycleLimit.Value + 64 * 1024);
            }
            bool bigBefore = RecycleBin.TryGetRecycleBinInfo(Root, out _, out long bigCountBefore);
            bool oversizeMoved = RecycleBin.MoveToRecycleBin(new[] { bigProbe }, out string? oversizeError);
            bool bigAfter = RecycleBin.TryGetRecycleBinInfo(Root, out _, out long bigCountAfter);
            bool stillThere = File.Exists(bigProbe);
            bool wentToBin = oversizeMoved && !stillThere && bigBefore && bigAfter && bigCountAfter == bigCountBefore + 1;
            bool refusedAndKept = !oversizeMoved && stillThere && bigBefore && bigAfter && bigCountAfter == bigCountBefore;
            Check("RecycleBin oversize item either truly enters bin or is kept (never silently deleted)",
                wentToBin || refusedAndKept,
                $"limit={recycleLimit}, moved={oversizeMoved}, exists={stillThere}, items={bigCountBefore}->{bigCountAfter}, error={oversizeError}");
            if (stillThere) File.Delete(bigProbe);
        }
        else
        {
            Check("RecycleBin capacity query available", recycleLimit is > 0, $"limit={recycleLimit}");
        }
        RecycleBin.TryGetRecycleBinInfo(Root, out long _, out long afterRecycleItems);
        Console.WriteLine("   recycle bin item count now=" + afterRecycleItems);

        // ---------- 8. 设置读写 ----------
        var s = new AppSettings { Theme = "dark", DefaultCompressionLevel = 7, DefaultFormat = "zip", CascadeContextMenu = true, ShowCompletionTip = false };
        s.AssociatedExtensions.Add(".7z");
        SettingsStore.Save(s);
        var s2 = SettingsStore.Load();
        Check("Settings save/load roundtrip", s2.Theme == "dark" && s2.DefaultCompressionLevel == 7 && s2.DefaultFormat == "zip" && s2.CascadeContextMenu && !s2.ShowCompletionTip && s2.AssociatedExtensions.Contains("7z") && File.Exists(SettingsStore.SettingsPath));

        bool allViewsOk = true;
        foreach (string mode in AppSettings.ViewModes)
        {
            var vs = new AppSettings { ViewMode = mode };
            SettingsStore.Save(vs);
            var vl = SettingsStore.Load();
            if (vl.ViewMode != mode) { allViewsOk = false; break; }
        }
        SettingsStore.Save(new AppSettings { ViewMode = "not-a-view" });
        var invalidView = SettingsStore.Load();
        string programFilesDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "简压");
        string resolvedConfig = SettingsStore.ResolveConfigDirectory(programFilesDir);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        bool configFallbackOk = string.Equals(resolvedConfig, SettingsStore.UserConfigDirectory, StringComparison.OrdinalIgnoreCase)
            && resolvedConfig.StartsWith(localAppData, StringComparison.OrdinalIgnoreCase);
        Check("Settings ViewMode 8 modes + ProgramFiles fallback",
            allViewsOk && invalidView.ViewMode == "details" && configFallbackOk,
            $"views={allViewsOk}, invalid='{invalidView.ViewMode}', fallback='{resolvedConfig}'");

        // ---------- 8a. 压缩后置哈希：设置持久化、算法标准向量、多文件哈希、日志 ----------
        var defaultHashSettings = new AppSettings();
        SettingsStore.Save(new AppSettings { ShowHashAfterCompress = true, HashAlgorithm = "sha-512" });
        var savedHash = SettingsStore.Load();
        bool hashSettingsPersist = defaultHashSettings.HashAlgorithm == "SHA256" && !defaultHashSettings.ShowHashAfterCompress
            && savedHash.ShowHashAfterCompress && savedHash.HashAlgorithm == "SHA512";
        SettingsStore.Save(new AppSettings { HashAlgorithm = "not-a-hash" });
        var invalidHash = SettingsStore.Load();
        Check("Settings hash options persist + normalize invalid algorithm", hashSettingsPersist && invalidHash.HashAlgorithm == "SHA256" && !invalidHash.ShowHashAfterCompress,
            $"persist={hashSettingsPersist}, invalid='{invalidHash.HashAlgorithm}'");

        string hashSample = Path.Combine(Root, "hash_abc.bin");
        File.WriteAllBytes(hashSample, Encoding.ASCII.GetBytes("abc"));
        string Vector(HashAlgorithmKind kind) => FileHashService.Compute(hashSample, kind).HashHex;
        bool vectorsOk = Vector(HashAlgorithmKind.Sha256) == "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
            && Vector(HashAlgorithmKind.Sha512) == "ddaf35a193617abacc417349ae20413112e6fa4e89a97ea20a9eeee64b55d39a2192992a274fc1a836ba3c23a3feebbd454d4423643ce80e2a9ac94fa54ca49f"
            && Vector(HashAlgorithmKind.Sha1) == "a9993e364706816aba3e25717850c26c9cd0d89d"
            && Vector(HashAlgorithmKind.Md5) == "900150983cd24fb0d6963f7d28e17f72";
        string emptyFile = Path.Combine(Root, "hash_empty.bin");
        File.WriteAllBytes(emptyFile, Array.Empty<byte>());
        bool emptyOk = FileHashService.Compute(emptyFile, HashAlgorithmKind.Sha256).HashHex == "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";
        Check("FileHashService standard vectors (SHA-256/512/1, MD5, empty)", vectorsOk && emptyOk,
            $"sha256={Vector(HashAlgorithmKind.Sha256)}");

        string hashA = Path.Combine(Root, "hash_a.bin");
        string hashB = Path.Combine(Root, "hash_b.bin");
        string hashConcat = Path.Combine(Root, "hash_ab.bin");
        byte[] bytesA = new byte[128 * 1024 + 7];
        byte[] bytesB = new byte[64 * 1024 + 3];
        rnd.NextBytes(bytesA);
        rnd.NextBytes(bytesB);
        File.WriteAllBytes(hashA, bytesA);
        File.WriteAllBytes(hashB, bytesB);
        byte[] joined = new byte[bytesA.Length + bytesB.Length];
        Buffer.BlockCopy(bytesA, 0, joined, 0, bytesA.Length);
        Buffer.BlockCopy(bytesB, 0, joined, bytesA.Length, bytesB.Length);
        File.WriteAllBytes(hashConcat, joined);
        string concatExpected = FileHashService.Compute(hashConcat, HashAlgorithmKind.Sha256).HashHex;
        string concatActual = FileHashService.ComputeHashHex(new[] { hashA, hashB }, HashAlgorithmKind.Sha256);
        var manyHashes = FileHashService.ComputeMany(new[] { hashA, hashB }, HashAlgorithmKind.Sha1);
        Check("FileHashService concatenated stream hash == whole file; ComputeMany per-file",
            concatActual == concatExpected && manyHashes.Count == 2
            && manyHashes[0].HashHex == FileHashService.Compute(hashA, HashAlgorithmKind.Sha1).HashHex
            && manyHashes[1].HashHex == FileHashService.Compute(hashB, HashAlgorithmKind.Sha1).HashHex,
            $"concat={concatActual}");

        AppLog.Info("smoke: AppLog write check " + Guid.NewGuid().ToString("N"));
        Check("AppLog writes diagnostic log under config directory",
            File.Exists(AppLog.LogPath) && new FileInfo(AppLog.LogPath).Length > 0, AppLog.LogPath);

        // ---------- 8b. 格式目录与图标资源完整性（用户图标包：22 格式 + 主图标） ----------
        bool formatsOk = FormatCatalog.Formats.Count == 22
            && FormatCatalog.IconIdForFile("sample.pmfx") == "pmfx"
            && FormatCatalog.FindByExtension("001")?.Id == "001"
            && FormatCatalog.IsArchiveExtension("sample.pmfx")
            && FormatCatalog.FindByExtension("ace") == null
            && FormatCatalog.FindByExtension("lz4") == null
            && FormatCatalog.FindByExtension("dmg") == null;
        string iconAssetDir = Path.Combine(ProjectRoot, "assets", "icons");
        var missingIcons = new List<string>();
        if (!File.Exists(Path.Combine(iconAssetDir, "main.ico"))) missingIcons.Add("main.ico");
        foreach (int sz in new[] { 16, 24, 32, 48, 64, 128, 256 })
        {
            if (!File.Exists(Path.Combine(iconAssetDir, "main-" + sz + ".png"))) missingIcons.Add("main-" + sz + ".png");
        }
        bool allMapped = true;
        foreach (var format in FormatCatalog.Formats)
        {
            if (FormatCatalog.IconIdForFile("sample." + format.Extension) != format.Id) allMapped = false;
            if (!File.Exists(Path.Combine(iconAssetDir, format.Id + ".ico"))) missingIcons.Add(format.Id + ".ico");
            foreach (int sz in new[] { 16, 24, 32, 48, 64, 128, 256 })
            {
                if (!File.Exists(Path.Combine(iconAssetDir, format.Id + "-" + sz + ".png"))) missingIcons.Add(format.Id + "-" + sz + ".png");
            }
        }
        Check("FormatCatalog 22 formats + icon assets complete", formatsOk && allMapped && missingIcons.Count == 0,
            $"count={FormatCatalog.Formats.Count}, mapped={allMapped}, missing={missingIcons.Count}, pmfx={FormatCatalog.IconIdForFile("sample.pmfx")}, ext001={FormatCatalog.FindByExtension("001")?.Id}");

        // ---------- 9. 系统右键菜单注册表（文件 / 文件夹 / 空白处，平铺 / 层叠 / 隐藏，最后清理） ----------
        string fakeExe = Path.Combine(Root, "fake", "JianYa.exe");
        try
        {
            // 模拟旧版本遗留的按扩展名右键菜单项，验证 Apply 会把它清理掉
            using (var legacy = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\SystemFileAssociations\.zip\shell\JianYa"))
            {
                legacy.SetValue("MUIVerb", "简压");
                legacy.SetValue("SubCommands", "JianYa.Extract05_smart_delete");
            }
            var cs = new AppSettings { HideContextMenu = false, CascadeContextMenu = false };
            ContextMenuService.Apply(cs, fakeExe);
            bool flatOk = RegExists(@"Software\Classes\*\shell\JianYa.extract_to\command")
                && RegExists(@"Software\Classes\Directory\shell\JianYa.compress_7z\command")
                && !RegExists(@"Software\Classes\Directory\shell\JianYa.extract_to")
                && RegExists(@"Software\Classes\Directory\Background\shell\JianYa.new_here\command")
                && !RegExists(@"Software\Classes\SystemFileAssociations\.zip\shell\JianYa");
            string fileCmd = RegValue(@"Software\Classes\*\shell\JianYa.extract_to\command") ?? "";
            string bgCmd = RegValue(@"Software\Classes\Directory\Background\shell\JianYa.new_here\command") ?? "";
            bool quoteOk = fileCmd.EndsWith("--cmd extract_to \"%1\"") && bgCmd.EndsWith("--cmd new_here \"%V\"");
            cs.CascadeContextMenu = true;
            ContextMenuService.Apply(cs, fakeExe);
            bool cascadeOk = RegExists(@"Software\Classes\*\shell\JianYa\shell\JianYa.smart_extract\command")
                && RegExists(@"Software\Classes\Directory\shell\JianYa\shell\JianYa.compress_zip\command")
                && RegExists(@"Software\Classes\Directory\Background\shell\JianYa\shell\JianYa.new_here\command")
                && !RegExists(@"Software\Classes\*\shell\JianYa.extract_to");
            string cascadeCompressCmd = RegValue(@"Software\Classes\*\shell\JianYa\shell\JianYa.compress_zip_delete\command") ?? "";
            bool compressArgOk = cascadeCompressCmd.EndsWith("--cmd compress_zip_delete \"%1\"")
                && !cascadeCompressCmd.Contains("%*");
            cs.HideContextMenu = true;
            ContextMenuService.Apply(cs, fakeExe);
            bool hiddenOk = !RegExists(@"Software\Classes\*\shell\JianYa.extract_to") && !RegExists(@"Software\Classes\*\shell\JianYa")
                && !RegExists(@"Software\Classes\Directory\shell\JianYa.compress_7z")
                && !RegExists(@"Software\Classes\Directory\Background\shell\JianYa.new_here");
            Check("ContextMenu file/folder/background flat/cascade/hide", flatOk && quoteOk && cascadeOk && compressArgOk && hiddenOk,
                $"flat={flatOk}, quote={quoteOk}, cascade={cascadeOk}, compressArg={compressArgOk}, hidden={hiddenOk}");
        }
        finally
        {
            ContextMenuService.Apply(new AppSettings { HideContextMenu = true }, fakeExe);
        }

        // ---------- 10. 文件关联（彩色格式图标 + 验证还原） ----------
        try
        {
            string iconDir = Path.Combine(Path.GetDirectoryName(fakeExe)!, "icons");
            Directory.CreateDirectory(iconDir);
            File.WriteAllBytes(Path.Combine(iconDir, "7z.ico"), new byte[] { 0 });
            var orig = ReadExtDefault("7z");
            // 用一个独立的原关联做基线，避免依赖本机当前是否已关联简压
            using (var extKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\.7z"))
            {
                extKey.SetValue("", "JianYaTestBackup.7z");
            }
            try
            {
                var fa = new AppSettings();
                fa.AssociatedExtensions.Add("7z");
                FileAssociationService.Apply(fa, fakeExe);
                string iconValue = RegValue(@"Software\Classes\JianYa.7z\DefaultIcon") ?? "";
                bool enabledOk = ReadExtDefault("7z") == "JianYa.7z"
                    && RegExists(@"Software\Classes\JianYa.7z\shell\open\command")
                    && iconValue == "\"" + Path.Combine(iconDir, "7z.ico") + "\"";
                FileAssociationService.Apply(new AppSettings(), fakeExe);
                bool restoredOk = ReadExtDefault("7z") == "JianYaTestBackup.7z" && !RegExists(@"Software\Classes\JianYa.7z");
                Check("FileAssociation icon + enable then restore original", enabledOk && restoredOk, $"icon='{iconValue}', after='{ReadExtDefault("7z")}'");
            }
            finally
            {
                using var extKey = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(@"Software\Classes\.7z");
                if (string.IsNullOrEmpty(orig)) extKey.DeleteValue("", throwOnMissingValue: false);
                else extKey.SetValue("", orig);
            }
        }
        catch (Exception ex)
        {
            Check("FileAssociation icon + enable then restore original", false, ex.Message);
        }

        // ---------- 11. 密码强度评估与详细信息列设置 ----------
        var pEmpty = PasswordStrength.Evaluate("");
        var p123456 = PasswordStrength.Evaluate("123456");
        var pMedium = PasswordStrength.Evaluate("abcdefgh12");
        var pStrong = PasswordStrength.Evaluate("k9#Lm2!pq");
        var pVery = PasswordStrength.Evaluate("Tr0ub4dor&3xK9!");
        Check("PasswordStrength levels",
            pEmpty.Level == PasswordStrengthLevel.None && pEmpty.FilledSegments == 0 &&
            p123456.Level == PasswordStrengthLevel.Weak &&
            pMedium.Level == PasswordStrengthLevel.Medium &&
            pStrong.Level == PasswordStrengthLevel.Strong &&
            pVery.Level == PasswordStrengthLevel.VeryStrong &&
            p123456.FilledSegments == 1 && pVery.FilledSegments == 4 &&
            p123456.Hint.Length > 0 && pStrong.Label == "强",
            $"{p123456.Label}/{pMedium.Label}/{pStrong.Label}/{pVery.Label}");

        var colSettings = new AppSettings { DetailColumns = new List<string> { "size", "ratio", "bogus", "name", "size" } };
        SettingsStore.Save(colSettings);
        var colLoaded = SettingsStore.Load();
        var defaultCols = new AppSettings();
        var colExpected = string.Join(",", colLoaded.DetailColumns);
        bool colNormalized = colExpected == "name,size,ratio";
        colSettings.DetailColumns = new List<string>();
        SettingsStore.Save(colSettings);
        var colDefaultLoaded = SettingsStore.Load();
        bool colFallback = string.Join(",", colDefaultLoaded.DetailColumns) == string.Join(",", AppSettings.DefaultDetailColumns)
            && string.Join(",", defaultCols.DetailColumns) == "name,size,packed,type,modified";
        Check("Settings DetailColumns normalize + defaults", colNormalized && colFallback,
            $"normalized='{colExpected}', fallback='{string.Join(",", colDefaultLoaded.DetailColumns)}'");

        // ---------- 12. 智能解压单实体规则与包内目录树 ----------
        ArchiveEntry E(int index, string path, bool isDir, bool anti = false) =>
            new ArchiveEntry(index, path, string.Empty, isDir, false, anti, false, 0,
                isDir ? 0UL : 10UL, isDir ? 0UL : 5UL, null, isDir ? 0x10u : 0x80u);

        var singleFile = new List<ArchiveEntry> { E(0, "readme.txt", false) };
        var singleFolder = new List<ArchiveEntry>
        {
            E(0, "only/", true), E(1, "only/a.txt", false), E(2, "only/sub/b.txt", false),
        };
        var singleEmptyFolder = new List<ArchiveEntry> { E(0, "empty/", true) };
        var twoTop = new List<ArchiveEntry>
        {
            E(0, "folder/a.txt", false), E(1, "folder/b.txt", false), E(2, "loose.txt", false),
        };
        var antiOnly = new List<ArchiveEntry> { E(0, "only/a.txt", false), E(1, "ignored.txt", false, anti: true) };
        string archiveFull = Path.GetFullPath(Path.Combine(Root, "smart.zip"));
        string archiveDir = Path.GetDirectoryName(archiveFull)!;
        bool smartOk =
            SmartExtractPlanner.CountTopLevelEntities(singleFile) == 1 &&
            SmartExtractPlanner.ResolveDestination(archiveFull, singleFile) == archiveDir &&
            SmartExtractPlanner.CountTopLevelEntities(singleFolder) == 1 &&
            SmartExtractPlanner.ResolveDestination(archiveFull, singleFolder) == archiveDir &&
            SmartExtractPlanner.CountTopLevelEntities(singleEmptyFolder) == 1 &&
            SmartExtractPlanner.ResolveDestination(archiveFull, singleEmptyFolder) == archiveDir &&
            SmartExtractPlanner.CountTopLevelEntities(antiOnly) == 1 &&
            SmartExtractPlanner.CountTopLevelEntities(twoTop) == 2 &&
            SmartExtractPlanner.ResolveDestination(archiveFull, twoTop) == Path.Combine(archiveDir, "smart") &&
            SmartExtractPlanner.ExtractStem(@"C:\tmp\my.tar.gz") == "my" &&
            SmartExtractPlanner.ExtractStem(@"C:\tmp\backup.7z.001") == "backup";
        Check("SmartExtract single top-level entity -> archive directory", smartOk);

        var tree = ArchiveFolderTree.Build(new List<ArchiveEntry>
        {
            E(0, "docs/", true),
            E(1, "docs/readme.txt", false),
            E(2, "docs/sub/a.txt", false),
            E(3, "root.txt", false),
            E(4, "docs/anti.txt", false, anti: true),
            E(5, "deep/nested/x.bin", false),
        });
        string rootNames = string.Join(",", tree.Root.Children.Select(c => c.Name));
        ArchiveTreeNode? docs = tree.FindFolder("docs");
        string docsNames = docs == null ? string.Empty : string.Join(",", docs.Children.Select(c => c.Name));
        ArchiveTreeNode? sub = tree.FindFolder("docs/sub");
        bool treeOk =
            rootNames == "deep,docs,root.txt" &&
            docs != null && docs.IsDirectory && docs.Path == "docs" &&
            docsNames == "sub,readme.txt" &&
            sub != null && sub.Children.Count == 1 && sub.Children[0].Name == "a.txt" && sub.Children[0].Path == "docs\\sub\\a.txt" &&
            tree.FindFolder("deep/nested") is { IsDirectory: true } &&
            tree.FindFolder("missing") == null;
        Check("ArchiveFolderTree hierarchy + implicit folders + folders first", treeOk,
            $"root='{rootNames}', docs='{docsNames}'");

        // ---------- 智能压缩判定 ----------
        string planDir = Path.Combine(Root, "plan");
        Directory.CreateDirectory(planDir);

        // 1) 已压缩内容占主：20 个 200 KB 的假 jpg → 应判为只打包（等级 0）
        var mediaItems = new List<CreateItemSpec>();
        for (int i = 0; i < 20; i++)
        {
            string p = Path.Combine(planDir, $"pic{i}.jpg");
            File.WriteAllBytes(p, new byte[200 * 1024]);
            mediaItems.Add(new CreateItemSpec(p, Path.GetFileName(p), false));
        }
        var mediaPlan = SmartCompressPlanner.Plan(mediaItems, "7z", 5);
        Check("SmartCompress media-heavy -> store (level 0)", mediaPlan.Level == 0, "level=" + mediaPlan.Level + ", " + mediaPlan.Reason);

        // 2) 小文件很多：2100 个 1 KB 文本 → 7z 判为高等级
        var manyItems = new List<CreateItemSpec>();
        string manyProbe = Path.Combine(planDir, "x.txt");
        File.WriteAllText(manyProbe, new string('x', 1024));
        for (int i = 0; i < 2100; i++) manyItems.Add(new CreateItemSpec(manyProbe, "x" + i + ".txt", false));
        var manyPlan = SmartCompressPlanner.Plan(manyItems, "7z", 5);
        Check("SmartCompress many small files -> level 7", manyPlan.Level == 7, "level=" + manyPlan.Level);

        // 3) 单个超大文件：默认等级 9 应被压到 ≤3
        var bigFileItems = new List<CreateItemSpec>();
        string bigPath = Path.Combine(planDir, "big.iso.bin");
        using (var fs = new FileStream(bigPath, FileMode.Create, FileAccess.Write)) fs.SetLength(300L * 1024 * 1024);
        bigFileItems.Add(new CreateItemSpec(bigPath, "big.iso.bin", false));
        var bigPlan = SmartCompressPlanner.Plan(bigFileItems, "7z", 9);
        Check("SmartCompress huge single file -> level <= 3", bigPlan.Level <= 3, "level=" + bigPlan.Level);

        // 4) 普通文本混合：保持默认等级
        var plainItems = new List<CreateItemSpec>();
        for (int i = 0; i < 10; i++)
        {
            string p = Path.Combine(planDir, $"t{i}.txt");
            File.WriteAllText(p, new string('t', 1000));
            plainItems.Add(new CreateItemSpec(p, Path.GetFileName(p), false));
        }
        var plainPlan = SmartCompressPlanner.Plan(plainItems, "7z", 5);
        Check("SmartCompress plain text -> default level", plainPlan.Level == 5, "level=" + plainPlan.Level);

        // ---------- 分卷重名自动让位 + 分卷完整性复验 + 取消现场清理 ----------
        string volSrc = Path.Combine(Root, "volank.7z");
        File.WriteAllBytes(volSrc, new byte[300 * 1024]);
        string volExpectedHash = FileHashService.ComputeSha256Hex(volSrc);
        File.WriteAllBytes(volSrc + ".001", new byte[4]);   // 先占住 .001
        var volParts = VolumeService.Split(volSrc, 128 * 1024);
        bool volOk = volParts.Count >= 2
            && volParts[0].EndsWith("volank (2).7z.001", StringComparison.OrdinalIgnoreCase)
            && !File.Exists(volSrc);
        Check("Volume split avoids existing .001 (name (2).7z.001)", volOk, volParts.Count > 0 ? volParts[0] : "none");
        bool volVerifyOk = false;
        try { VolumeService.VerifyVolumes(volParts, volExpectedHash); volVerifyOk = true; } catch { }
        IReadOnlyList<string> volPartsFromFirst = VolumeService.GetVolumeParts(volParts[0]);
        Check("Volume VerifyVolumes passes and GetVolumeParts enumerates consecutive parts",
            volVerifyOk && volPartsFromFirst.Count == volParts.Count, $"count={volPartsFromFirst.Count}");
        bool volTamperDetected = false;
        if (volParts.Count >= 2)
        {
            using (var fs = new FileStream(volParts[^1], FileMode.Append, FileAccess.Write)) fs.WriteByte(0x5A);
            try { VolumeService.VerifyVolumes(volParts, volExpectedHash); } catch (InvalidDataException) { volTamperDetected = true; }
        }
        Check("Volume VerifyVolumes detects tampered part", volTamperDetected);
        foreach (var p in volParts) VolumeService.TryDelete(p);

        string volCancelSrc = Path.Combine(Root, "volcancel.7z");
        File.WriteAllBytes(volCancelSrc, new byte[200 * 1024]);
        string volCancelHash = FileHashService.ComputeSha256Hex(volCancelSrc);
        bool cancelThrew = false;
        try { VolumeService.Split(volCancelSrc, 64 * 1024, new CancellationToken(true)); }
        catch (OperationCanceledException) { cancelThrew = true; }
        bool cancelClean = cancelThrew && File.Exists(volCancelSrc)
            && FileHashService.ComputeSha256Hex(volCancelSrc) == volCancelHash
            && !File.Exists(volCancelSrc + ".001");
        Check("Volume split cancellation keeps original intact and leaves no partial volumes", cancelClean,
            $"threw={cancelThrew}, original={File.Exists(volCancelSrc)}, part={File.Exists(volCancelSrc + ".001")}");

        // 切分进行到一半时取消：写到一半的当前分卷也必须清掉（云主机写满/取消场景发现的回归点）。
        string volMidSrc = Path.Combine(Root, "volmid.7z");
        using (var fs = new FileStream(volMidSrc, FileMode.Create, FileAccess.Write)) fs.SetLength(64L * 1024 * 1024);
        string volMidHash = FileHashService.ComputeSha256Hex(volMidSrc);
        using (var midCts = new CancellationTokenSource())
        {
            midCts.CancelAfter(1);
            bool midThrew = false;
            IReadOnlyList<string>? midParts = null;
            try { midParts = VolumeService.Split(volMidSrc, 512 * 1024, midCts.Token); }
            catch (OperationCanceledException) { midThrew = true; }
            var midLeftovers = Directory.GetFiles(Root, "volmid.7z*").Select(Path.GetFileName).ToList();
            bool midClean;
            if (midThrew)
            {
                midClean = File.Exists(volMidSrc) && FileHashService.ComputeSha256Hex(volMidSrc) == volMidHash
                    && midLeftovers.Count == 1 && midLeftovers[0] == "volmid.7z";
            }
            else
            {
                bool midVerify = false;
                try { if (midParts != null) { VolumeService.VerifyVolumes(midParts, volMidHash); midVerify = true; } } catch { }
                midClean = midVerify && !File.Exists(volMidSrc);
            }
            Check("Volume mid-flight cancel leaves no half-written part", midClean,
                $"threw={midThrew}, leftovers={string.Join(',', midLeftovers)}");
            if (midThrew)
            {
                VolumeService.TryDelete(volMidSrc);
            }
            else if (midParts != null)
            {
                foreach (var p in midParts) VolumeService.TryDelete(p);
            }
        }

        // ---------- 智能解压目标目录避让 ----------
        string occupied = Path.Combine(Root, "smart (use me)");
        Directory.CreateDirectory(occupied);
        File.WriteAllText(Path.Combine(occupied, "keep.txt"), "keep");
        string avoid = SmartExtractPlanner.UniqueDirectory(occupied);
        string empty = Path.Combine(Root, "smart-empty");
        Directory.CreateDirectory(empty);
        Check("SmartExtract existing non-empty dir -> name (2); empty dir reused",
            avoid.EndsWith("smart (use me) (2)", StringComparison.OrdinalIgnoreCase) &&
            SmartExtractPlanner.UniqueDirectory(empty) == empty,
            "avoid=" + Path.GetFileName(avoid));

        // ---------- 解压安全护栏：路径规范化 / 越界拦截 ----------
        var pathCases = new (string Raw, bool Keep, bool Ok, string Expected)[]
        {
            (@"..\evil.txt", true, false, ""),
            ("../evil.txt", true, false, ""),
            ("/etc/passwd", true, false, ""),
            (@"\\server\share\x", true, false, ""),
            (@"C:\Windows\x", true, false, ""),
            ("C:relative.txt", true, false, ""),
            ("dir/file:ads", true, false, ""),
            ("CON", true, false, ""),
            ("sub/NUL.txt", true, false, ""),
            ("COM1", true, false, ""),
            ("LPT9.log", true, false, ""),
            ("dir/.. /x", true, false, ""),
            ("...", true, false, ""),
            ("..\uF05Cout_evil\uF05Cbreakout.txt", true, false, ""),
            ("", true, false, ""),
            ("good/中文 文件.txt", true, true, @"good\中文 文件.txt"),
            ("./docs/readme.txt", true, true, @"docs\readme.txt"),
            ("dir/file. ", true, true, @"dir\file"),
            ("a/b/c.txt", false, true, "c.txt"),
            ("a<b>c?.txt", true, true, "a_b_c_.txt"),
            ("a/./b.txt", true, true, @"a\b.txt"),
        };
        bool pathTableOk = true;
        string pathFailure = string.Empty;
        foreach (var c in pathCases)
        {
            bool ok = ExtractSafetyGuard.TryNormalizeEntryPath(c.Raw, c.Keep, out string normalized, out string why);
            if (ok != c.Ok || (c.Ok && normalized != c.Expected))
            {
                pathTableOk = false;
                pathFailure = $"raw=[{c.Raw}] ok={ok} norm=[{normalized}] why=[{why}]";
                break;
            }
        }
        Check("path guard table: rejects traversal/abs/ADS/device, normalizes safe names", pathTableOk, pathFailure);

        // 打开包内文件临时目录：优先程序目录 data\temp\Open；同名重开先清旧文件；退出/启动清理不残留
        string openStem = "OpenTempSmoke_" + Guid.NewGuid().ToString("N").Substring(0, 8);
        string openDir1 = OpenTempStore.PrepareDirectory(openStem);
        File.WriteAllText(Path.Combine(openDir1, "stale.txt"), "old");
        string openDir2 = OpenTempStore.PrepareDirectory(openStem);
        bool openFresh = string.Equals(openDir1, openDir2, StringComparison.OrdinalIgnoreCase) && Directory.Exists(openDir2) &&
                         !File.Exists(Path.Combine(openDir2, "stale.txt"));
        string openSessionDir = OpenTempStore.PrepareDirectory(openStem + "_session");
        File.WriteAllText(Path.Combine(openSessionDir, "x.txt"), "x");
        OpenTempStore.CleanupSession();
        bool openSessionCleaned = !Directory.Exists(openDir2) && !Directory.Exists(openSessionDir);
        string openLeftover = Path.Combine(OpenTempStore.RootDirectory, openStem + "_leftover");
        Directory.CreateDirectory(openLeftover);
        File.WriteAllText(Path.Combine(openLeftover, "left.txt"), "x");
        OpenTempStore.CleanupAll();
        bool openAllCleaned = !Directory.Exists(openLeftover);
        string openRootWithSep = OpenTempStore.RootDirectory.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        bool openUnderRoot = openDir2.StartsWith(openRootWithSep, StringComparison.OrdinalIgnoreCase);
        Check("OpenTempStore: clean dir under program data root, same-name reopen clears stale, session/startup cleanup",
            openUnderRoot && openFresh && openSessionCleaned && openAllCleaned,
            $"root={OpenTempStore.RootDirectory}, underRoot={openUnderRoot}, fresh={openFresh}, sessionCleaned={openSessionCleaned}, allCleaned={openAllCleaned}");

        Check("symlink/reparse attributes detected",
            ExtractSafetyGuard.IsLinkOrReparse(0xA1FF8000) &&
            ExtractSafetyGuard.IsLinkOrReparse(0x400) &&
            !ExtractSafetyGuard.IsLinkOrReparse(0x81A48000) &&
            !ExtractSafetyGuard.IsLinkOrReparse(0x41ED8010));

        // ---------- 解压安全护栏：真实恶意样本 ----------
        var zip = engine;
        string secRoot = Path.Combine(Root, "security");
        Directory.CreateDirectory(secRoot);

        string secTrav = Path.Combine(secRoot, "traversal.zip");
        WriteRawZip(secTrav, "../out_evil/breakout.txt", Encoding.UTF8.GetBytes("evil"), deflate: false, externalAttrs: 0);
        var travList = await zip.ListAsync(secTrav, null);
        string secTravOut = Path.Combine(secRoot, "traversal_out");
        bool travRejected = false;
        try
        {
            await zip.ExtractAsync(new ExtractRequest(secTrav, null, secTravOut, null, OverwritePolicy.Rename, true, true, travList.Entries.Count), null);
        }
        catch (JianYaException ex)
        {
            travRejected = ex.Message.Contains("不安全的路径") || ex.Message.Contains("上级目录");
        }
        bool travEscaped = File.Exists(Path.Combine(Root, "out_evil", "breakout.txt")) ||
                           File.Exists(Path.Combine(secRoot, "out_evil", "breakout.txt")) ||
                           (Directory.Exists(secTravOut) && Directory.GetFiles(secTravOut, "*", SearchOption.AllDirectories).Length > 0);
        Check("path traversal archive rejected, nothing written/escaped", travRejected && !travEscaped,
            $"rejected={travRejected}, escaped={travEscaped}");

        string secTravBs = Path.Combine(secRoot, "traversal-backslash.zip");
        WriteRawZip(secTravBs, @"..\out_evil\breakout.txt", Encoding.UTF8.GetBytes("evil"), deflate: false, externalAttrs: 0);
        var travBsList = await zip.ListAsync(secTravBs, null);
        bool travBsRejected = false;
        try
        {
            await zip.ExtractAsync(new ExtractRequest(secTravBs, null, Path.Combine(secRoot, "traversal_backslash_out"), null, OverwritePolicy.Rename, true, true, travBsList.Entries.Count), null);
        }
        catch (JianYaException ex)
        {
            travBsRejected = ex.Message.Contains("异常路径分隔符") || ex.Message.Contains("上级目录") || ex.Message.Contains("不安全的路径");
        }
        Check("backslash traversal archive rejected", travBsRejected);

        string secSym = Path.Combine(secRoot, "symlink.zip");
        WriteRawZip(secSym, "link", Encoding.UTF8.GetBytes("../../outside"), deflate: false, externalAttrs: 0xA1FF8000u);
        var symList = await zip.ListAsync(secSym, null);
        bool symAttrSeen = symList.Entries.Count == 1 && ExtractSafetyGuard.IsLinkOrReparse(symList.Entries[0].Attributes);
        string secSymOut = Path.Combine(secRoot, "symlink_out");
        bool symRejected = false;
        try
        {
            await zip.ExtractAsync(new ExtractRequest(secSym, null, secSymOut, null, OverwritePolicy.Rename, true, true, symList.Entries.Count), null);
        }
        catch (JianYaException ex)
        {
            symRejected = ex.Message.Contains("符号链接");
        }
        Check("symlink entry rejected before write", symAttrSeen && symRejected,
            $"attrSeen={symAttrSeen}, rejected={symRejected}");

        // 目标目录里已有的目录联接（重解析点）不能被跟随写入
        string secReal = Path.Combine(secRoot, "junction_real");
        string secJDest = Path.Combine(secRoot, "junction_dest");
        Directory.CreateDirectory(secReal);
        Directory.CreateDirectory(secJDest);
        string junctionPath = Path.Combine(secJDest, "link");
        var mk = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{junctionPath}\" \"{secReal}\"")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        })!;
        mk.WaitForExit();
        bool junctionMade = mk.ExitCode == 0 && Directory.Exists(junctionPath);
        string secJZip = Path.Combine(secRoot, "junction_input.zip");
        WriteRawZip(secJZip, "link/evil.txt", Encoding.UTF8.GetBytes("evil"), deflate: false, externalAttrs: 0);
        var jList = await zip.ListAsync(secJZip, null);
        bool junctionRejected = false;
        if (junctionMade)
        {
            try
            {
                await zip.ExtractAsync(new ExtractRequest(secJZip, null, secJDest, null, OverwritePolicy.Rename, true, true, jList.Entries.Count), null);
            }
            catch (JianYaException ex)
            {
                junctionRejected = ex.Message.Contains("重解析点") || ex.Message.Contains("符号链接");
            }
        }
        bool junctionEscaped = File.Exists(Path.Combine(secReal, "evil.txt"));
        Check("existing junction in destination rejected, target untouched",
            junctionMade && junctionRejected && !junctionEscaped,
            $"made={junctionMade}, rejected={junctionRejected}, escaped={junctionEscaped}");
        if (junctionMade)
        {
            try { Directory.Delete(junctionPath); } catch { }
        }

        // 目标目录「自身」是目录联接时也要拒绝：不能把内容写进链接指向的真实目录
        string secSelfReal = Path.Combine(secRoot, "junction_self_real");
        Directory.CreateDirectory(secSelfReal);
        string secSelfLink = Path.Combine(secRoot, "junction_self_dest");
        var mkSelf = Process.Start(new ProcessStartInfo("cmd.exe", $"/c mklink /J \"{secSelfLink}\" \"{secSelfReal}\"")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
        })!;
        mkSelf.WaitForExit();
        bool selfLinkMade = mkSelf.ExitCode == 0 && Directory.Exists(secSelfLink);
        string secSelfZip = Path.Combine(secRoot, "junction_self_input.zip");
        WriteRawZip(secSelfZip, "ok.txt", Encoding.UTF8.GetBytes("ok"), deflate: false, externalAttrs: 0);
        var selfList = await zip.ListAsync(secSelfZip, null);
        bool selfRootRejected = false;
        if (selfLinkMade)
        {
            try
            {
                await zip.ExtractAsync(new ExtractRequest(secSelfZip, null, secSelfLink, null, OverwritePolicy.Rename, true, true, selfList.Entries.Count), null);
            }
            catch (JianYaException ex)
            {
                selfRootRejected = ex.Message.Contains("目标目录本身");
            }
        }
        bool selfTargetUntouched = !File.Exists(Path.Combine(secSelfReal, "ok.txt"));
        Check("destination root itself a junction rejected, target untouched",
            selfLinkMade && selfRootRejected && selfTargetUntouched,
            $"made={selfLinkMade}, rejected={selfRootRejected}, untouched={selfTargetUntouched}");
        if (selfLinkMade)
        {
            try { Directory.Delete(secSelfLink); } catch { }
        }

        // ---------- 解压安全护栏：声明总量超磁盘可用空间 ----------
        var hugeListing = new ArchiveListing(
            new ArchiveInfo("zip", 100, 0, ulong.MaxValue / 2, 1, false, false),
            new List<ArchiveEntry>
            {
                new(0, "huge.bin", "Store", false, false, false, false, 0, ulong.MaxValue / 2, 100, null, 0),
            });
        bool hugeRejected = false;
        try
        {
            ExtractSafetyGuard.BuildPlan(hugeListing, new ExtractRequest("huge.zip", null, Root, null, OverwritePolicy.Rename, true, true, 1));
        }
        catch (JianYaException ex)
        {
            hugeRejected = ex.Message.Contains("可用空间不足");
        }
        bool diskCheckRejected = !ExtractSafetyGuard.CheckDiskSpace(ulong.MaxValue / 2, Root, out string? diskErr) &&
                                 diskErr != null && diskErr.Contains("剩余空间不足");
        Check("declared huge total rejected before extraction (disk space guard)", hugeRejected && diskCheckRejected,
            $"planRejected={hugeRejected}, checkRejected={diskCheckRejected}");

        // 大小写冲突（NTFS 大小写不敏感）：Readme.txt 与 readme.txt 会互相覆盖，必须在写盘前拒绝
        var caseListing = new ArchiveListing(
            new ArchiveInfo("zip", 100, 0, 20, 2, false, false),
            new List<ArchiveEntry>
            {
                new(0, "Docs/Readme.txt", "Store", false, false, false, false, 0, 10, 100, null, 0),
                new(1, "docs/readme.TXT", "Store", false, false, false, false, 0, 10, 100, null, 0),
            });
        bool caseRejected = false;
        try
        {
            ExtractSafetyGuard.BuildPlan(caseListing, new ExtractRequest("case.zip", null, Root, null, OverwritePolicy.Rename, true, true, 2));
        }
        catch (JianYaException ex)
        {
            caseRejected = ex.Message.Contains("大小写冲突");
        }
        Check("case-only colliding entry paths rejected before extraction (NTFS)", caseRejected);

        // ---------- 解压安全护栏：解压中实际字节熔断（用调低上限的真实解压走同一套代码） ----------
        var fuseReq = new ExtractRequest(out7z, null, Path.Combine(secRoot, "fuse_out"), null,
            OverwritePolicy.Rename, true, true, listing.Entries.Count);
        var fuseBasePlan = ExtractSafetyGuard.BuildPlan(listing, fuseReq);
        bool planStopOk = fuseBasePlan.DeclaredBytes > 0 &&
                          fuseBasePlan.StopAfterBytes >= fuseBasePlan.DeclaredBytes &&
                          fuseBasePlan.AllowedDiskBytes.HasValue &&
                          fuseBasePlan.NormalizedPaths.Count == listing.Entries.Count;
        ulong tightLimit = 100_000;
        var tightPlan = new ExtractSafetyGuard.Plan(
            fuseBasePlan.SelectedFileCount, fuseBasePlan.DeclaredBytes, tightLimit,
            fuseBasePlan.AllowedDiskBytes, fuseBasePlan.NormalizedPaths);
        bool fuseTripped = false;
        string fuseMsg = string.Empty;
        try
        {
            await zip.ExtractWithSafetyPlanAsync(fuseReq, tightPlan, null);
        }
        catch (JianYaException ex)
        {
            fuseTripped = ex.Message.Contains("安全上限");
            fuseMsg = ex.Message;
        }
        bool fuseNoTemp = Directory.GetFiles(secRoot, "*.jytmp", SearchOption.AllDirectories).Length == 0;
        bool fuseNoBigFinal = !File.Exists(Path.Combine(secRoot, "fuse_out", "src", "sub", "b.bin"));
        bool fuseSourceKept = File.Exists(out7z);
        Check("runtime byte fuse aborts extraction, cleans temp, keeps source",
            planStopOk && fuseBasePlan.DeclaredBytes > tightLimit && fuseTripped && fuseNoTemp && fuseNoBigFinal && fuseSourceKept,
            $"planStop={planStopOk}, tripped={fuseTripped}, noTemp={fuseNoTemp}, noBigFinal={fuseNoBigFinal}, source={fuseSourceKept}, msg={fuseMsg}");

        // 正常提取路径在加护栏后仍可完成（同一压缩包重新解压）
        string secGoodOut = Path.Combine(secRoot, "normal_after_guard");
        var goodSum = await zip.ExtractAsync(new ExtractRequest(out7z, null, secGoodOut, null, OverwritePolicy.Rename, true, true, listing.Entries.Count), null);
        Check("normal extraction still succeeds with default guard",
            goodSum.FailedCount == 0 && Sha(Path.Combine(secGoodOut, "src", "hello.txt")) == expectedHelloHash);

        Console.WriteLine();
        Console.WriteLine($"RESULT: passed={_passed}, failed={_failed}");
        return _failed == 0 ? 0 : 1;
    }

    private static uint Crc32(byte[] data)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte b in data)
        {
            crc ^= b;
            for (int i = 0; i < 8; i++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }
        return ~crc;
    }

    /// <summary>构造单条目最小 ZIP，用于生成路径穿越/符号链接属性的恶意样本（支持伪造声明大小与 Unix 属性）。</summary>
    private static void WriteRawZip(string path, string entryName, byte[] data, bool deflate, uint externalAttrs, uint? fakeUncompressedSize = null)
    {
        byte[] payload;
        ushort method;
        if (deflate)
        {
            using var ms = new MemoryStream();
            using (var ds = new DeflateStream(ms, CompressionLevel.Optimal, true)) ds.Write(data, 0, data.Length);
            payload = ms.ToArray();
            method = 8;
        }
        else
        {
            payload = data;
            method = 0;
        }
        uint crc = Crc32(data);
        uint uncompressed = fakeUncompressedSize ?? (uint)data.Length;
        byte[] name = Encoding.UTF8.GetBytes(entryName);
        using var fs = File.Create(path);
        using var bw = new BinaryWriter(fs, Encoding.UTF8);
        bw.Write(0x04034b50u); bw.Write((ushort)20); bw.Write((ushort)0x0800); bw.Write(method);
        bw.Write((ushort)0); bw.Write((ushort)0); bw.Write(crc); bw.Write((uint)payload.Length); bw.Write(uncompressed);
        bw.Write((ushort)name.Length); bw.Write((ushort)0); bw.Write(name); bw.Write(payload);
        long cdOffset = fs.Position;
        bw.Write(0x02014b50u); bw.Write((ushort)((3 << 8) | 20)); bw.Write((ushort)20); bw.Write((ushort)0x0800);
        bw.Write(method); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write(crc); bw.Write((uint)payload.Length);
        bw.Write(uncompressed); bw.Write((ushort)name.Length); bw.Write((ushort)0); bw.Write((ushort)0);
        bw.Write((ushort)0); bw.Write((ushort)0); bw.Write(externalAttrs); bw.Write(0u); bw.Write(name);
        long cdSize = fs.Position - cdOffset;
        bw.Write(0x06054b50u); bw.Write((ushort)0); bw.Write((ushort)0); bw.Write((ushort)1); bw.Write((ushort)1);
        bw.Write((uint)cdSize); bw.Write((uint)cdOffset); bw.Write((ushort)0);
    }

    private sealed class SyncProgress : IProgress<OperationProgress>
    {
        private readonly Action<OperationProgress> _action;
        public SyncProgress(Action<OperationProgress> action) => _action = action;
        public void Report(OperationProgress value) => _action(value);
    }

    private static string Sha(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static int Run7z(string command, string archive, string? password)
    {
        var psi = new ProcessStartInfo(SevenZipExe)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add(command);
        psi.ArgumentList.Add(archive);
        if (!string.IsNullOrEmpty(password))
        {
            psi.ArgumentList.Add("-p" + password);
        }
        else
        {
            psi.ArgumentList.Add("-p-");
        }
        psi.ArgumentList.Add("-y");
        using var p = Process.Start(psi)!;
        string output = p.StandardOutput.ReadToEnd() + p.StandardError.ReadToEnd();
        p.WaitForExit();
        if (p.ExitCode != 0) Console.WriteLine("   7z output: " + output.Replace("\n", " | "));
        return p.ExitCode;
    }

    private static bool RegExists(string subKey) => Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey) != null;

    private static string? RegValue(string subKey)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(subKey);
        return k?.GetValue("") as string;
    }

    private static string ReadExtDefault(string ext)
    {
        using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(@"Software\Classes\." + ext);
        return k?.GetValue("") as string ?? string.Empty;
    }
}
