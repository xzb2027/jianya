using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using JianYa.Core.Engine;
using JianYa.Core.Interop;
using JianYa.Core.Jobs;
using JianYa.Core.Services;

namespace JianYa.Stress;

internal static class Program
{
    private static readonly string ProjectRoot = Environment.GetEnvironmentVariable("JIANYA_ROOT") is { Length: > 0 } envRoot ? envRoot : @"D:\简压";
    private static readonly string Root = Path.Combine(ProjectRoot, @"testdata\stress");
    private static readonly string SevenZipDll = Path.Combine(ProjectRoot, @"vendor\7z\x64\7z.dll");
    private const long BigBytes = 512L * 1024 * 1024;
    private const long SecretBytes = 64L * 1024 * 1024;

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
        Console.WriteLine("=== 简压压力测试 " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + " ===");
        if (Directory.Exists(Root)) Directory.Delete(Root, true);
        Directory.CreateDirectory(Root);

        var engine = new NativeArchiveEngine();
        engine.Initialize(SevenZipDll);
        Check("engine initialize", engine.IsInitialized);

        var proc = Process.GetCurrentProcess();
        proc.Refresh();
        long wsStart = proc.WorkingSet64;
        Console.WriteLine($"[INFO] 起始工作集 {Mb(wsStart)}，D 盘可用 {FreeGb():0.0} GB");

        // ------------------------------------------------------------ A. 海量小文件 20,000
        Console.WriteLine();
        Console.WriteLine("--- A. 海量小文件：200 目录 × 100 文件 = 20,000 文件 ---");
        string manyRoot = Path.Combine(Root, "many", "src");
        var sampleHashes = new Dictionary<string, string>();
        CreateManyFiles(manyRoot, 200, 100, sampleHashes);
        var manyItems = BuildItems(manyRoot);
        long manySourceBytes = manyItems.Where(i => !i.IsDirectory).Sum(i => new FileInfo(i.DiskPath).Length);
        Console.WriteLine($"[INFO] 源：{manyItems.Count} 条目，{Mb(manySourceBytes)}，抽样校验 {sampleHashes.Count} 个文件");

        string many7z = Path.Combine(Root, "many", "many.7z");
        var sw = Stopwatch.StartNew();
        var sumMany7z = await engine.CreateAsync(new CreateRequest(many7z, "7z", 5, null, false, manyItems, manyItems.Count), null);
        sw.Stop();
        double cMany7z = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[METRIC] many.7z 压缩 {cMany7z:0.00}s，{Rate(manySourceBytes, cMany7z)}，包 {Mb(new FileInfo(many7z).Length)}");
        Check("20k files -> 7z create", sumMany7z.FailedCount == 0 && File.Exists(many7z));

        sw.Restart();
        var listMany = await engine.ListAsync(many7z, null);
        sw.Stop();
        Console.WriteLine($"[METRIC] many.7z 列表 {listMany.Entries.Count} 条目，{sw.Elapsed.TotalMilliseconds:0} ms");
        Check("20k files -> 7z list count", listMany.Entries.Count == manyItems.Count,
            $"actual={listMany.Entries.Count}, expected={manyItems.Count}");

        string many7zOut = Path.Combine(Root, "many", "out7z");
        sw.Restart();
        var sumMany7zX = await engine.ExtractAsync(new ExtractRequest(many7z, null, many7zOut, null, OverwritePolicy.Overwrite, true, true, manyItems.Count), null);
        sw.Stop();
        double xMany7z = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[METRIC] many.7z 解压 {xMany7z:0.00}s，{Rate(manySourceBytes, xMany7z)}");
        Check("20k files <- 7z extract", sumMany7zX.FailedCount == 0 && VerifySamples(many7zOut, "src", sampleHashes) && NoTempFiles(many7zOut));

        string manyZip = Path.Combine(Root, "many", "many.zip");
        sw.Restart();
        var sumManyZip = await engine.CreateAsync(new CreateRequest(manyZip, "zip", 5, null, false, manyItems, manyItems.Count), null);
        sw.Stop();
        double cManyZip = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[METRIC] many.zip 压缩 {cManyZip:0.00}s，{Rate(manySourceBytes, cManyZip)}，包 {Mb(new FileInfo(manyZip).Length)}");
        Check("20k files -> zip create", sumManyZip.FailedCount == 0 && File.Exists(manyZip));

        string manyZipOut = Path.Combine(Root, "many", "outzip");
        sw.Restart();
        var sumManyZipX = await engine.ExtractAsync(new ExtractRequest(manyZip, null, manyZipOut, null, OverwritePolicy.Overwrite, true, true, manyItems.Count), null);
        sw.Stop();
        double xManyZip = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[METRIC] many.zip 解压 {xManyZip:0.00}s，{Rate(manySourceBytes, xManyZip)}");
        Check("20k files <- zip extract", sumManyZipX.FailedCount == 0 && VerifySamples(manyZipOut, "src", sampleHashes) && NoTempFiles(manyZipOut));

        // ------------------------------------------------------------ B. 512 MB 大文件
        Console.WriteLine();
        Console.WriteLine("--- B. 大文件吞吐：512 MB（7z / zip，等级 5）---");
        string bigSrcDir = Path.Combine(Root, "big", "src");
        Directory.CreateDirectory(bigSrcDir);
        string bigFile = Path.Combine(bigSrcDir, "payload.bin");
        CreateBigFile(bigFile, BigBytes);
        string bigHash = Sha(bigFile);
        Console.WriteLine($"[INFO] 源：{Mb(new FileInfo(bigFile).Length)}，SHA256={bigHash[..16]}…");
        var bigItems = new List<CreateItemSpec> { new(bigFile, "payload.bin", false) };

        string big7z = Path.Combine(Root, "big", "big512.7z");
        sw.Restart();
        var sumBig7z = await engine.CreateAsync(new CreateRequest(big7z, "7z", 5, null, false, bigItems, 1), null);
        sw.Stop();
        double cBig7z = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[METRIC] big512.7z 压缩 {cBig7z:0.00}s，{Rate(BigBytes, cBig7z)}，包 {Mb(new FileInfo(big7z).Length)}");
        Check("512MB -> 7z create", sumBig7z.FailedCount == 0 && File.Exists(big7z));

        string big7zOut = Path.Combine(Root, "big", "out7z");
        sw.Restart();
        var sumBig7zX = await engine.ExtractAsync(new ExtractRequest(big7z, null, big7zOut, null, OverwritePolicy.Overwrite, true, true, 1), null);
        sw.Stop();
        double xBig7z = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[METRIC] big512.7z 解压 {xBig7z:0.00}s，{Rate(BigBytes, xBig7z)}");
        Check("512MB <- 7z extract + SHA256", sumBig7zX.FailedCount == 0 && Sha(Path.Combine(big7zOut, "payload.bin")) == bigHash && NoTempFiles(big7zOut));

        string bigZip = Path.Combine(Root, "big", "big512.zip");
        sw.Restart();
        var sumBigZip = await engine.CreateAsync(new CreateRequest(bigZip, "zip", 5, null, false, bigItems, 1), null);
        sw.Stop();
        double cBigZip = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[METRIC] big512.zip 压缩 {cBigZip:0.00}s，{Rate(BigBytes, cBigZip)}，包 {Mb(new FileInfo(bigZip).Length)}");
        Check("512MB -> zip create", sumBigZip.FailedCount == 0 && File.Exists(bigZip));

        string bigZipOut = Path.Combine(Root, "big", "outzip");
        sw.Restart();
        var sumBigZipX = await engine.ExtractAsync(new ExtractRequest(bigZip, null, bigZipOut, null, OverwritePolicy.Overwrite, true, true, 1), null);
        sw.Stop();
        double xBigZip = sw.Elapsed.TotalSeconds;
        Console.WriteLine($"[METRIC] big512.zip 解压 {xBigZip:0.00}s，{Rate(BigBytes, xBigZip)}");
        Check("512MB <- zip extract + SHA256", sumBigZipX.FailedCount == 0 && Sha(Path.Combine(bigZipOut, "payload.bin")) == bigHash && NoTempFiles(bigZipOut));

        // ------------------------------------------------------------ C. 深层路径 / Unicode
        Console.WriteLine();
        Console.WriteLine("--- C. 深层路径 + 中文 / Emoji 文件名 ---");
        string deepRoot = Path.Combine(Root, "deep", "源文件夹");
        string deepDir = deepRoot;
        for (int i = 1; i <= 20; i++) deepDir = Path.Combine(deepDir, $"第{i:00}层_目录");
        Directory.CreateDirectory(deepDir);
        string longName = new string('长', 24) + "_文件_" + new string('A', 40) + ".txt";
        string deepFile = Path.Combine(deepDir, longName);
        string deepTop = Path.Combine(deepRoot, "说明 文件 😀.txt");
        File.WriteAllText(deepFile, "深层路径内容 JianYa Stress\n" + new string('x', 2000), new UTF8Encoding(false));
        File.WriteAllText(deepTop, "顶部中文文件\n", new UTF8Encoding(false));
        string deepHash = Sha(deepFile);
        string deepTopHash = Sha(deepTop);
        var deepItems = BuildItems(deepRoot);
        string deep7z = Path.Combine(Root, "deep", "deep.7z");
        var sumDeep7z = await engine.CreateAsync(new CreateRequest(deep7z, "7z", 5, null, false, deepItems, deepItems.Count), null);
        string deepOut = Path.Combine(Root, "deep", "out");
        var sumDeepX = await engine.ExtractAsync(new ExtractRequest(deep7z, null, deepOut, null, OverwritePolicy.Overwrite, true, true, deepItems.Count), null);
        string relDeep = Path.GetRelativePath(deepRoot, deepFile);
        string extractedDeep = Path.Combine(deepOut, "源文件夹", relDeep);
        string extractedTop = Path.Combine(deepOut, "源文件夹", "说明 文件 😀.txt");
        Check("deep path + unicode 7z roundtrip", sumDeep7z.FailedCount == 0 && sumDeepX.FailedCount == 0 &&
            File.Exists(extractedDeep) && Sha(extractedDeep) == deepHash && File.Exists(extractedTop) && Sha(extractedTop) == deepTopHash,
            $"pathLen={extractedDeep.Length}");

        // ------------------------------------------------------------ D. 暂停 / 继续 / 取消
        Console.WriteLine();
        Console.WriteLine("--- D. 真实负载下暂停 / 继续 / 取消 ---");
        await TestPauseCancelCompressAsync(engine, bigFile, Path.Combine(Root, "pause", "cancel.7z"));
        await TestPauseCancelExtractAsync(engine, big7z, Path.Combine(Root, "pause", "extract_cancel"));
        await TestPauseResumeExtractCompleteAsync(engine, big7z, Path.Combine(Root, "pause", "extract_ok"), bigHash);

        // ------------------------------------------------------------ E. 加密大包 64 MB
        Console.WriteLine();
        Console.WriteLine("--- E. 加密大包：64 MB（7z 加密文件名 / zip AES256）---");
        string secretDir = Path.Combine(Root, "secret");
        Directory.CreateDirectory(secretDir);
        string secretFile = Path.Combine(secretDir, "secret.bin");
        CopyPrefix(bigFile, secretFile, SecretBytes);
        string secretHash = Sha(secretFile);
        var secretItems = new List<CreateItemSpec> { new(secretFile, "secret.bin", false) };
        const string pwd = "Str0ng!Pass#2026";

        string enc7z = Path.Combine(secretDir, "secret.7z");
        sw.Restart();
        var sumEnc7z = await engine.CreateAsync(new CreateRequest(enc7z, "7z", 5, pwd, true, secretItems, 1), null);
        sw.Stop();
        Console.WriteLine($"[METRIC] secret.7z 加密压缩 {sw.Elapsed.TotalSeconds:0.00}s，{Rate(SecretBytes, sw.Elapsed.TotalSeconds)}");
        bool enc7zNoPwd = false;
        try { await engine.ListAsync(enc7z, null); }
        catch (JianYaException ex) when (ex.Code == JianYaErrorCode.PasswordRequired || ex.Code == JianYaErrorCode.WrongPassword) { enc7zNoPwd = true; }
        bool enc7zWrong = false;
        try { await engine.ListAsync(enc7z, "wrong-password"); }
        catch (JianYaException ex) when (ex.Code == JianYaErrorCode.WrongPassword || ex.Code == JianYaErrorCode.PasswordRequired) { enc7zWrong = true; }
        var enc7zList = await engine.ListAsync(enc7z, pwd);
        string enc7zOut = Path.Combine(secretDir, "out7z");
        var sumEnc7zX = await engine.ExtractAsync(new ExtractRequest(enc7z, null, enc7zOut, pwd, OverwritePolicy.Overwrite, true, true, 1), null);
        Check("64MB 7z encrypted names", sumEnc7z.FailedCount == 0 && enc7zNoPwd && enc7zWrong && enc7zList.Entries.Count == 1 &&
            sumEnc7zX.FailedCount == 0 && Sha(Path.Combine(enc7zOut, "secret.bin")) == secretHash);

        string encZip = Path.Combine(secretDir, "secret.zip");
        sw.Restart();
        var sumEncZip = await engine.CreateAsync(new CreateRequest(encZip, "zip", 5, pwd, false, secretItems, 1), null);
        sw.Stop();
        Console.WriteLine($"[METRIC] secret.zip AES 加密压缩 {sw.Elapsed.TotalSeconds:0.00}s，{Rate(SecretBytes, sw.Elapsed.TotalSeconds)}");
        bool zipWrong = false;
        try { await engine.ExtractAsync(new ExtractRequest(encZip, null, Path.Combine(secretDir, "outzip_wrong"), "bad", OverwritePolicy.Overwrite, true, true, 1), null); }
        catch (JianYaException ex) when (ex.Code == JianYaErrorCode.WrongPassword || ex.Code == JianYaErrorCode.PasswordRequired) { zipWrong = true; }
        string encZipOut = Path.Combine(secretDir, "outzip");
        var sumEncZipX = await engine.ExtractAsync(new ExtractRequest(encZip, null, encZipOut, pwd, OverwritePolicy.Overwrite, true, true, 1), null);
        Check("64MB zip AES256", sumEncZip.FailedCount == 0 && zipWrong && sumEncZipX.FailedCount == 0 &&
            Sha(Path.Combine(encZipOut, "secret.bin")) == secretHash);

        // ------------------------------------------------------------ F. 分卷
        Console.WriteLine();
        Console.WriteLine("--- F. 分卷：64 MB zip 切成 16 MB × 4 卷 ---");
        string volDir = Path.Combine(Root, "vol");
        Directory.CreateDirectory(volDir);
        string volFile = Path.Combine(volDir, "vol.bin");
        CreateIncompressibleFile(volFile, SecretBytes);
        string volHash = Sha(volFile);
        var volItems = new List<CreateItemSpec> { new(volFile, "vol.bin", false) };
        long volBytes = 16L * 1024 * 1024;
        string volZip = Path.Combine(volDir, "vol.zip");
        var sumVol = await engine.CreateAsync(new CreateRequest(volZip, "zip", 1, null, false, volItems, 1), null);
        long volZipSize = new FileInfo(volZip).Length;
        var parts = VolumeService.Split(volZip, volBytes);
        bool partSizesOk = parts.Count >= 4 && parts.Take(parts.Count - 1).All(p => new FileInfo(p).Length == volBytes) &&
                           new FileInfo(parts[^1]).Length > 0 && new FileInfo(parts[^1]).Length <= volBytes &&
                           parts.Sum(p => new FileInfo(p).Length) == volZipSize;
        string vol001 = volZip + ".001";
        sw.Restart();
        var volList = await engine.ListAsync(vol001, null);
        string volOut = Path.Combine(Root, "vol", "out");
        var sumVolX = await engine.ExtractAsync(new ExtractRequest(vol001, null, volOut, null, OverwritePolicy.Overwrite, true, true, 1), null);
        sw.Stop();
        bool noVolTmp = !Directory.EnumerateFiles(volDir, "*.jyvol-*.tmp", SearchOption.TopDirectoryOnly).Any();
        Console.WriteLine($"[METRIC] 分卷 {parts.Count} 卷（包 {Mb(volZipSize)}），列表+解压 {sw.Elapsed.TotalSeconds:0.00}s");
        Check("64MB split volume roundtrip", sumVol.FailedCount == 0 && parts.Count >= 4 && partSizesOk && !File.Exists(volZip) &&
            volList.Entries.Count == 1 && sumVolX.FailedCount == 0 &&
            Sha(Path.Combine(volOut, "vol.bin")) == volHash && noVolTmp, $"parts={parts.Count}");

        // ------------------------------------------------------------ G. 损坏 / 截断包
        Console.WriteLine();
        Console.WriteLine("--- G. 损坏 / 截断压缩包：优雅报错不崩溃 ---");
        string corruptDir = Path.Combine(Root, "corrupt");
        Directory.CreateDirectory(corruptDir);
        string bad7z = Path.Combine(corruptDir, "truncated.7z");
        string badZip = Path.Combine(corruptDir, "truncated.zip");
        CopyPrefix(big7z, bad7z, 64 * 1024);
        CopyPrefix(bigZip, badZip, 64 * 1024);
        bool bad7zHandled = false, badZipHandled = false;
        string bad7zDetail = "", badZipDetail = "";
        try
        {
            await engine.ExtractAsync(new ExtractRequest(bad7z, null, Path.Combine(corruptDir, "out7z"), null, OverwritePolicy.Overwrite, true, true, 1), null);
        }
        catch (Exception ex) { bad7zHandled = true; bad7zDetail = ex.GetType().Name + ": " + ex.Message; }
        try
        {
            var sumBadZip = await engine.ExtractAsync(new ExtractRequest(badZip, null, Path.Combine(corruptDir, "outzip"), null, OverwritePolicy.Overwrite, true, true, 1), null);
            // zip 的 7z.dll 处理器能从截断文件扫描出条目头，但数据不完整：以条目级失败汇总（不抛异常、不崩溃）报告。
            if (sumBadZip.HasErrors && sumBadZip.SucceededCount == 0)
            {
                badZipHandled = true;
                badZipDetail = $"条目级失败 {sumBadZip.FailedCount}/{sumBadZip.ReportedCount}（未崩溃、无残片）";
            }
        }
        catch (Exception ex) { badZipHandled = true; badZipDetail = ex.Message; }
        string outZipDir = Path.Combine(corruptDir, "outzip");
        bool outZipClean = !Directory.Exists(outZipDir) || Directory.GetFiles(outZipDir, "*", SearchOption.AllDirectories).Length == 0;
        Console.WriteLine($"[INFO] truncated.7z  → {(bad7zHandled ? "已优雅报错：" + bad7zDetail : "未报错")}");
        Console.WriteLine($"[INFO] truncated.zip → {(badZipHandled ? "已优雅报错：" + badZipDetail : "未报错")}");
        Check("truncated archives handled without crash", bad7zHandled && badZipHandled && outZipClean &&
            NoTempFiles(Path.Combine(corruptDir, "out7z")) && NoTempFiles(outZipDir));

        // ------------------------------------------------------------ H. 循环稳定性 150 次
        Console.WriteLine();
        Console.WriteLine("--- H. 循环稳定性：150 轮 压缩→列表→解压 ---");
        string loopSrc = Path.Combine(Root, "loop", "src");
        Directory.CreateDirectory(loopSrc);
        for (int i = 0; i < 4; i++) File.WriteAllText(Path.Combine(loopSrc, $"f{i}.txt"), new string((char)('a' + i), 2048));
        var loopItems = BuildItems(loopSrc);
        string loopArc = Path.Combine(Root, "loop", "loop.7z");
        string loopOut = Path.Combine(Root, "loop", "out");
        bool loopOk = true;
        sw.Restart();
        for (int i = 0; i < 150 && loopOk; i++)
        {
            try
            {
                if (File.Exists(loopArc)) File.Delete(loopArc);
                if (Directory.Exists(loopOut)) Directory.Delete(loopOut, true);
                var c = await engine.CreateAsync(new CreateRequest(loopArc, "7z", 1, null, false, loopItems, loopItems.Count), null);
                var l = await engine.ListAsync(loopArc, null);
                var x = await engine.ExtractAsync(new ExtractRequest(loopArc, null, loopOut, null, OverwritePolicy.Overwrite, true, true, loopItems.Count), null);
                int files = Directory.GetFiles(loopOut, "*", SearchOption.AllDirectories).Length;
                if (c.FailedCount != 0 || l.Entries.Count != loopItems.Count || x.FailedCount != 0 || files != 4) loopOk = false;
            }
            catch (Exception ex)
            {
                loopOk = false;
                Console.WriteLine("[FAIL] loop exception @" + i + ": " + ex.Message);
            }
        }
        sw.Stop();
        Console.WriteLine($"[METRIC] 150 轮耗时 {sw.Elapsed.TotalSeconds:0.00}s（平均 {sw.Elapsed.TotalMilliseconds / 150:0} ms/轮）");
        Check("150x create/list/extract loop", loopOk);

        GC.Collect();
        GC.WaitForPendingFinalizers();
        GC.Collect();
        proc.Refresh();
        long wsEnd = proc.WorkingSet64;
        long peak = proc.PeakWorkingSet64;
        Console.WriteLine($"[METRIC] 结束工作集 {Mb(wsEnd)}（+{Mb(wsEnd - wsStart)}），峰值工作集 {Mb(peak)}");
        Check("working set after loop within +200 MB", wsEnd - wsStart < 200L * 1024 * 1024, $"delta={Mb(wsEnd - wsStart)}");

        Console.WriteLine();
        Console.WriteLine($"RESULT: passed={_passed}, failed={_failed}");
        return _failed == 0 ? 0 : 1;
    }

    // ================================================================ 场景 D 子测试

    private static async Task TestPauseCancelCompressAsync(NativeArchiveEngine engine, string bigFile, string output)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(output)!);
        var items = new List<CreateItemSpec> { new(bigFile, "payload.bin", false) };
        var request = new CreateRequest(output, "7z", 9, null, false, items, 1);
        var job = new OperationJob("压力-压缩暂停取消", "compress");
        JobRunner.Start(job, (ct, progress) => engine.CreateAsync(request, progress, ct));
        try
        {
            bool started = WaitUntil(() => job.State == OperationState.Running && Completed(job) > 0, 5000);
            if (!started) started = WaitUntil(() => job.State == OperationState.Running, 1000);
            bool pauseOk = job.RequestPause();
            WaitUntil(() => job.State == OperationState.Paused, 500);
            Thread.Sleep(250);
            ulong b1 = Completed(job);
            Thread.Sleep(700);
            ulong b2 = Completed(job);
            bool frozen = job.State == OperationState.Paused && b1 == b2;
            bool resumeOk = job.RequestResume();
            bool runningAgain = WaitUntil(() => job.State == OperationState.Running, 1000);
            bool advanced = WaitUntil(() => Completed(job) > b2, 4000);
            bool cancelOk = job.RequestCancel();
            bool terminal = WaitUntil(() => OperationStateMachine.IsTerminal(job.State), 20000);
            bool stateOk = job.State == OperationState.Cancelled;
            bool noLefover = !File.Exists(output) && !Directory.EnumerateFiles(Path.GetDirectoryName(output)!, "*.jytmp", SearchOption.TopDirectoryOnly).Any();
            Check("pause/resume/cancel real 7z level9 compress", started && pauseOk && frozen && resumeOk && runningAgain && advanced && cancelOk && terminal && stateOk && noLefover,
                $"state={job.State}, frozen={b1 == b2}, advanced={advanced}, at={DateTime.Now:HH:mm:ss}");
        }
        finally { job.Dispose(); }
        await Task.CompletedTask;
    }

    private static async Task TestPauseCancelExtractAsync(NativeArchiveEngine engine, string archive, string dest)
    {
        Directory.CreateDirectory(dest);
        var request = new ExtractRequest(archive, null, dest, null, OverwritePolicy.Overwrite, true, true, 1);
        var job = new OperationJob("压力-解压暂停取消", "extract");
        JobRunner.Start(job, (ct, progress) => engine.ExtractAsync(request, progress, ct));
        try
        {
            bool started = WaitUntil(() => job.State == OperationState.Running && Completed(job) > 0, 5000);
            bool pauseOk = job.RequestPause();
            WaitUntil(() => job.State == OperationState.Paused, 500);
            Thread.Sleep(250);
            ulong b1 = Completed(job);
            Thread.Sleep(700);
            ulong b2 = Completed(job);
            bool frozen = job.State == OperationState.Paused && b1 == b2;
            bool resumeOk = job.RequestResume();
            bool advanced = WaitUntil(() => Completed(job) > b2, 4000);
            bool cancelOk = job.RequestCancel();
            bool terminal = WaitUntil(() => OperationStateMachine.IsTerminal(job.State), 20000);
            bool noTmp = NoTempFiles(dest);
            Check("pause/resume/cancel 512MB 7z extract", started && pauseOk && frozen && resumeOk && advanced && cancelOk && terminal && job.State == OperationState.Cancelled && noTmp,
                $"state={job.State}, frozen={frozen}, advanced={advanced}, noTmp={noTmp}");
        }
        finally { job.Dispose(); }
        await Task.CompletedTask;
    }

    private static async Task TestPauseResumeExtractCompleteAsync(NativeArchiveEngine engine, string archive, string dest, string expectedHash)
    {
        if (Directory.Exists(dest)) Directory.Delete(dest, true);
        Directory.CreateDirectory(dest);
        var request = new ExtractRequest(archive, null, dest, null, OverwritePolicy.Overwrite, true, true, 1);
        var job = new OperationJob("压力-解压暂停继续完成", "extract");
        JobRunner.Start(job, (ct, progress) => engine.ExtractAsync(request, progress, ct));
        try
        {
            bool started = WaitUntil(() => job.State == OperationState.Running && Completed(job) > 0, 5000);
            bool pauseOk = job.RequestPause();
            WaitUntil(() => job.State == OperationState.Paused, 500);
            Thread.Sleep(500);
            ulong frozen = Completed(job);
            Thread.Sleep(300);
            bool stillFrozen = Completed(job) == frozen;
            bool resumeOk = job.RequestResume();
            bool terminal = WaitUntil(() => OperationStateMachine.IsTerminal(job.State), 60000);
            string outFile = Path.Combine(dest, "payload.bin");
            bool ok = started && pauseOk && stillFrozen && resumeOk && terminal && job.State == OperationState.Completed &&
                      File.Exists(outFile) && Sha(outFile) == expectedHash && NoTempFiles(dest);
            Check("pause/resume 512MB 7z extract -> Completed + SHA256", ok, $"state={job.State}");
        }
        finally { job.Dispose(); }
        await Task.CompletedTask;
    }

    // ================================================================ 数据生成 / 校验

    private static void CreateManyFiles(string root, int folders, int filesPerFolder, Dictionary<string, string> samples)
    {
        Directory.CreateDirectory(root);
        for (int d = 0; d < folders; d++)
        {
            string dirName = "f" + d.ToString("000");
            string dir = Path.Combine(root, dirName);
            Directory.CreateDirectory(dir);
            for (int f = 0; f < filesPerFolder; f++)
            {
                int idx = d * filesPerFolder + f;
                int size = 128 + idx % 7 * 317;
                byte[] data = new byte[size];
                byte[] prefix = Encoding.UTF8.GetBytes($"file {idx:00000} 简压压力测试\n");
                Array.Copy(prefix, data, Math.Min(prefix.Length, data.Length));
                for (int j = prefix.Length; j < size; j++) data[j] = (byte)((idx * 31 + j * 17) % 251);
                string path = Path.Combine(dir, "file_" + idx.ToString("00000") + ".dat");
                File.WriteAllBytes(path, data);
                if (idx % 800 == 0) samples[dirName + "\\file_" + idx.ToString("00000") + ".dat"] = Sha(path);
            }
        }
        if (folders > 0) Directory.CreateDirectory(Path.Combine(root, "f000", "empty_dir"));
    }

    private static void CreateBigFile(string path, long sizeBytes)
    {
        var sb = new StringBuilder();
        int line = 0;
        while (sb.Length < 60000)
        {
            sb.Append("简压压力测试文本行 ").Append((line++).ToString("000000", CultureInfo.InvariantCulture))
              .Append(" abcdefghijklmnopqrstuvwxyz ABCDEFGHIJKLMNOPQRSTUVWXYZ 0123456789 lorem ipsum dolor sit amet\r\n");
        }
        byte[] text = Encoding.UTF8.GetBytes(sb.ToString());
        byte[] randomPool = new byte[128 * 1024];
        new Random(20261222).NextBytes(randomPool);
        byte[] block = new byte[1024 * 1024];
        const int textPart = 900 * 1024;
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        long remaining = sizeBytes;
        int blockIndex = 0;
        while (remaining > 0)
        {
            int toWrite = (int)Math.Min(block.Length, remaining);
            int pos = 0;
            while (pos < Math.Min(toWrite, textPart))
            {
                int n = Math.Min(text.Length, Math.Min(toWrite, textPart) - pos);
                Buffer.BlockCopy(text, 0, block, pos, n);
                pos += n;
            }
            int randOffset = blockIndex * 7919 % randomPool.Length;
            while (pos < toWrite)
            {
                int n = Math.Min(randomPool.Length - randOffset, toWrite - pos);
                Buffer.BlockCopy(randomPool, randOffset, block, pos, n);
                pos += n;
                randOffset = 0;
            }
            // 每块写入一个变化的序号，避免所有块完全相同
            byte[] tag = Encoding.ASCII.GetBytes(blockIndex.ToString("000000"));
            Buffer.BlockCopy(tag, 0, block, 0, tag.Length);
            fs.Write(block, 0, toWrite);
            remaining -= toWrite;
            blockIndex++;
        }
    }

    private static void CreateIncompressibleFile(string path, long sizeBytes)
    {
        var rng = new Random(20261223);
        byte[] block = new byte[1024 * 1024];
        using var fs = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        long remaining = sizeBytes;
        while (remaining > 0)
        {
            rng.NextBytes(block);
            int toWrite = (int)Math.Min(block.Length, remaining);
            fs.Write(block, 0, toWrite);
            remaining -= toWrite;
        }
    }

    private static void CopyPrefix(string source, string dest, long bytes)
    {
        using var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20);
        using var output = new FileStream(dest, FileMode.Create, FileAccess.Write, FileShare.None, 1 << 20);
        byte[] buffer = new byte[1 << 20];
        long remaining = bytes;
        while (remaining > 0)
        {
            int got = input.Read(buffer, 0, (int)Math.Min(buffer.Length, remaining));
            if (got <= 0) break;
            output.Write(buffer, 0, got);
            remaining -= got;
        }
    }

    private static List<CreateItemSpec> BuildItems(string root)
    {
        string trimmed = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string rootName = Path.GetFileName(trimmed);
        var items = new List<CreateItemSpec> { new(trimmed, rootName, true) };
        var options = new EnumerationOptions
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.None,
            ReturnSpecialDirectories = false,
        };
        foreach (string entry in Directory.EnumerateFileSystemEntries(trimmed, "*", options))
        {
            string rel = Path.GetRelativePath(trimmed, entry).Replace('/', '\\');
            items.Add(new CreateItemSpec(entry, rootName + "\\" + rel, Directory.Exists(entry)));
        }
        return items;
    }

    private static bool VerifySamples(string extractedRoot, string sourceRootName, Dictionary<string, string> samples)
    {
        foreach (var pair in samples)
        {
            string path = Path.Combine(extractedRoot, sourceRootName, pair.Key);
            if (!File.Exists(path) || Sha(path) != pair.Value) return false;
        }
        return true;
    }

    private static bool NoTempFiles(string dir)
    {
        if (!Directory.Exists(dir)) return true;
        return !Directory.EnumerateFiles(dir, "*.jytmp", SearchOption.AllDirectories).Any()
            && !Directory.EnumerateFiles(dir, "*.jyvol-*.tmp", SearchOption.AllDirectories).Any();
    }

    private static string Sha(string path)
    {
        using var sha = SHA256.Create();
        using var fs = File.OpenRead(path);
        return Convert.ToHexString(sha.ComputeHash(fs));
    }

    private static ulong Completed(OperationJob job)
    {
        job.Snapshot(out ulong completed, out _, out _, out _, out _);
        return completed;
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs)
    {
        var sw = Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            if (condition()) return true;
            Thread.Sleep(40);
        }
        return condition();
    }

    private static string Mb(long bytes) => (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MB";

    private static double FreeGb() => new DriveInfo("D").AvailableFreeSpace / 1073741824.0;

    private static string Rate(long bytes, double seconds) => seconds <= 0.001
        ? "—"
        : (bytes / 1048576.0 / seconds).ToString("0.0", CultureInfo.InvariantCulture) + " MB/s";
}