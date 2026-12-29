using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using JianYa.App.Dialogs;
using JianYa.Core.Engine;
using JianYa.Core.Jobs;
using JianYa.Core.Services;
using JianYa.Core.Settings;

namespace JianYa.App.Services;

/// <summary>
/// 资源管理器右键命令的独立执行器：不创建、不显示主界面，全程只出现必要的模态对话框
/// （密码框 / 解压选项 / 高级压缩 / 进度框），操作结束并关闭对话框后由 App 退出进程。
/// </summary>
internal sealed class HeadlessCommandRunner
{
    private readonly IArchiveEngine _engine;
    private readonly AppSettings _settings;
    private readonly OperationCoordinator _coordinator;

    public HeadlessCommandRunner(IArchiveEngine engine, AppSettings settings)
    {
        _engine = engine;
        _settings = settings;
        _coordinator = new OperationCoordinator(engine, settings, null, autoCloseProgress: true);
    }

    public async Task<int> RunAsync(string cmd, IReadOnlyList<string> args)
    {
        // 资源管理器静态动词多选时会对每个选中项各启动一次进程（每次只带一个 %1）。
        // 压缩类动作先在同批进程间汇总路径，再作为一个任务执行（合并成一个包）。
        if (cmd is "compress_zip" or "compress_zip_delete" or "compress_7z" or "compress_7z_delete" or "advanced_compress")
        {
            IReadOnlyList<string>? combined = await CompressBatchCoordinator.CollectAsync(cmd, args);
            if (combined == null) return 0;   // 已交给同批的第一个进程
            args = combined;
        }

        string first = args.Count > 0 ? args[0] : string.Empty;

        switch (cmd)
        {
            case "new_here":
                {
                    string? dir = Directory.Exists(first) ? first : Path.GetDirectoryName(first);
                    ShowAdvancedCompressDialog(dir, null, null);
                    return 0;
                }
            case "compress_zip": CompressSources(args, "zip", false); return 0;
            case "compress_zip_delete": CompressSources(args, "zip", true); return 0;
            case "compress_7z": CompressSources(args, "7z", false); return 0;
            case "compress_7z_delete": CompressSources(args, "7z", true); return 0;
            case "advanced_compress":
                {
                    var existing = new List<string>();
                    foreach (string a in args)
                    {
                        if (File.Exists(a) || Directory.Exists(a)) existing.Add(a);
                    }
                    if (existing.Count == 0)
                    {
                        DialogHost.ShowMessage(null, "找不到文件：" + first, MessageBoxButton.OK, MessageBoxImage.Warning);
                        return 0;
                    }
                    string? common = CommonDirectory(existing);
                    string dir = common ?? (Path.GetDirectoryName(TrimPath(existing[0])) ?? string.Empty);
                    string baseName = existing.Count == 1 ? BaseNameOf(existing[0]) : FolderNameOf(dir);
                    ShowAdvancedCompressDialog(dir, existing, baseName);
                    return 0;
                }
            case "extract_to":
                foreach (string a in args) await ExtractToAsync(a, false);
                return 0;
            case "extract_here":
                foreach (string a in args) await ExtractHereAsync(a);
                return 0;
            case "extract_delete":
                foreach (string a in args) await ExtractToAsync(a, true);
                return 0;
            case "smart_extract":
                foreach (string a in args) await SmartExtractAsync(a, false);
                return 0;
            case "smart_extract_delete":
                foreach (string a in args) await SmartExtractAsync(a, true);
                return 0;
            default:
                DialogHost.ShowMessage(null, "不支持的简压命令：" + cmd, MessageBoxButton.OK, MessageBoxImage.Warning);
                return 2;
        }
    }

    // ================================================================ 压缩

    private void ShowAdvancedCompressDialog(string? outputDir, IEnumerable<string>? sources, string? baseName)
    {
        var dlg = new AdvancedCompressDialog(_settings, sources, outputDir, baseName);
        DialogHost.Prepare(dlg, null);
        if (dlg.ShowDialog() == true) RunCompressDialog(dlg);
    }

    private void RunCompressDialog(AdvancedCompressDialog dlg)
    {
        var request = new CreateRequest(dlg.OutputPath, dlg.Format, dlg.Level, dlg.Password,
            dlg.EncryptNames, dlg.Items, dlg.Items.Count);
        CompressRunResult result = _coordinator.RunCompress(request, dlg.VolumeBytes, Array.Empty<string>(), false,
            dlg.ShowHashResult ? dlg.HashAlgorithm : null);
        if (result.State == OperationState.Completed && dlg.ShowHashResult && result.Hashes.Count > 0)
        {
            var hashDialog = new HashResultDialog(result.Hashes);
            DialogHost.Prepare(hashDialog, null);
            hashDialog.ShowDialog();
        }
    }

    /// <summary>
    /// 右键「压缩为 7z / zip（并删除）」：多选时同批进程先由 CompressBatchCoordinator 汇总路径，
    /// 再把所有选中项合并成<b>一个</b>压缩包。包名：单源取它自己的名字；多源取所有源的公共父目录名。
    /// 压缩等级交给 SmartCompressPlanner 判定，不再固定用设置里的 5。
    /// </summary>
    private void CompressSources(IReadOnlyList<string> inputs, string format, bool deleteAfter)
    {
        var sources = new List<string>();
        foreach (string raw in inputs)
        {
            if (!File.Exists(raw) && !Directory.Exists(raw)) continue;
            string full = Path.GetFullPath(TrimPath(raw));
            if (!sources.Exists(s => string.Equals(s, full, StringComparison.OrdinalIgnoreCase))) sources.Add(full);
        }
        if (sources.Count == 0)
        {
            DialogHost.ShowMessage(null, "找不到文件：" + (inputs.Count > 0 ? inputs[0] : string.Empty),
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        List<CreateItemSpec> items;
        int unreadable = 0;
        try { items = AdvancedCompressDialog.BuildItems(sources, out unreadable); }
        catch (Exception ex)
        {
            DialogHost.ShowMessage(null, "扫描源文件失败：" + ex.Message, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }
        if (items.Count == 0)
        {
            DialogHost.ShowMessage(null, "没有可压缩的内容。", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        if (deleteAfter && unreadable > 0)
        {
            // 扫描阶段就有打不开的目录：这个包注定不完整，此时删源等于删掉没备份的东西。
            DialogHost.ShowMessage(null,
                "有 " + unreadable + " 个目录无法访问，压缩包会缺少内容，因此没有删除源文件。",
                MessageBoxButton.OK, MessageBoxImage.Warning);
            deleteAfter = false;
        }

        string? common = sources.Count == 1 ? null : CommonDirectory(sources);

        // 单源时包必须放在源「旁边」的父目录，不能放进源目录内部：
        // 压一个文件夹 → 包落到该文件夹里，既会造成包自包含，
        // 更会在「压缩并删除」时把刚写好的包连同源一起删掉（等于直接丢数据）。
        string outDir;
        if (sources.Count == 1)
        {
            string single = NormDir(sources[0]);
            string? parent = Path.GetDirectoryName(single);
            outDir = string.IsNullOrEmpty(parent) ? single : parent;
        }
        else
        {
            outDir = common ?? (Path.GetDirectoryName(TrimPath(sources[0])) ?? string.Empty);
        }

        string baseName = sources.Count == 1 ? BaseNameOf(sources[0]) : FolderNameOf(outDir);
        if (string.IsNullOrWhiteSpace(baseName)) baseName = "新建压缩包";
        string output = OperationCoordinator.UniquePath(Path.Combine(outDir, baseName + "." + format));

        SmartCompressPlan plan = SmartCompressPlanner.Plan(items, format, _settings.DefaultCompressionLevel);
        var request = new CreateRequest(output, format, plan.Level, null, false, items, items.Count);
        var deletePaths = deleteAfter ? sources.ToArray() : Array.Empty<string>();
        _coordinator.RunCompress(request, _settings.DefaultVolumeBytes, deletePaths, false);
    }

    private static string TrimPath(string path)
        => path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);

    /// <summary>单个源在压缩包里的默认名字：文件夹取目录名，文件取去掉扩展名的文件名。</summary>
    private static string BaseNameOf(string path)
    {
        string trimmed = TrimPath(path);
        return Directory.Exists(path) ? Path.GetFileName(trimmed) : Path.GetFileNameWithoutExtension(trimmed);
    }

    private static string FolderNameOf(string directory)
    {
        if (string.IsNullOrEmpty(directory)) return string.Empty;
        return Path.GetFileName(TrimPath(directory));
    }

    /// <summary>规范化目录：去掉末尾分隔符，但盘符根目录保留（"D:\" 而不是 "D:"）。</summary>
    private static string NormDir(string dir)
    {
        string full = Path.GetFullPath(dir);
        string root = Path.GetPathRoot(full) ?? string.Empty;
        if (full.Length <= root.Length) return full;
        return TrimPath(full);
    }

    /// <summary>所有源（文件取父目录、文件夹取自身）的公共目录；没有公共目录时返回 null。</summary>
    private static string? CommonDirectory(IReadOnlyList<string> paths)
    {
        var candidates = new List<string>();
        foreach (string path in paths)
        {
            string full = Path.GetFullPath(TrimPath(path));
            string? parent = Directory.Exists(full) ? full : Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent)) candidates.Add(NormDir(parent));
        }
        if (candidates.Count == 0) return null;

        string common = candidates[0];
        for (int i = 1; i < candidates.Count; i++)
        {
            string other = candidates[i];
            while (!string.Equals(common, other, StringComparison.OrdinalIgnoreCase))
            {
                if (other.StartsWith(common + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) break;
                string? up = Path.GetDirectoryName(common);
                if (string.IsNullOrEmpty(up)) return null;
                common = NormDir(up);
            }
        }
        return Directory.Exists(common) ? common : null;
    }

    // ================================================================ 解压

    private async Task<(string FullPath, string? Password, ArchiveListing Listing)?> LoadArchiveAsync(string path)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch
        {
            DialogHost.ShowMessage(null, "压缩包路径无效。", MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }
        if (!File.Exists(full))
        {
            DialogHost.ShowMessage(null, "找不到文件：" + full, MessageBoxButton.OK, MessageBoxImage.Warning);
            return null;
        }

        string? pwd = null;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                ArchiveListing listing = await _engine.ListAsync(full, pwd);
                return (full, pwd, listing);
            }
            catch (JianYaException ex) when (ex.Code == JianYaErrorCode.PasswordRequired || ex.Code == JianYaErrorCode.WrongPassword)
            {
                string message = ex.Code == JianYaErrorCode.WrongPassword ? "密码不正确，请重新输入。" : "这个压缩包需要密码才能打开。";
                string? entered = PasswordDialog.Ask(null, Path.GetFileName(full), message);
                if (entered == null) return null;
                pwd = entered;
            }
            catch (Exception ex)
            {
                DialogHost.ShowMessage(null, "无法打开压缩包：" + ex.Message, MessageBoxButton.OK, MessageBoxImage.Error);
                return null;
            }
        }
        DialogHost.ShowMessage(null, "密码连续错误，已放弃打开。", MessageBoxButton.OK, MessageBoxImage.Warning);
        return null;
    }

    private static bool TryResolvePassword(string fullPath, ArchiveListing listing, string? candidate, out string? password)
    {
        password = candidate;
        if (!string.IsNullOrEmpty(password)) return true;
        if (listing.Info.IsEncrypted)
        {
            password = PasswordDialog.Ask(null, Path.GetFileName(fullPath), "这个压缩包已加密，请输入解压密码。");
            return password != null;
        }
        return true;
    }

    private async Task ExtractToAsync(string archivePath, bool deleteSource)
    {
        var opened = await LoadArchiveAsync(archivePath);
        if (opened == null) return;
        (string full, string? savedPassword, ArchiveListing listing) = opened.Value;

        string dir = Path.GetDirectoryName(full) ?? string.Empty;
        string suggested = Path.Combine(dir, SmartExtractPlanner.ExtractStem(full));
        var dlg = new ExtractDialog(Path.GetFileName(full), suggested,
            listing.Entries.Count(e => !e.IsDirectory), listing.Info.TotalSize, _settings);
        DialogHost.Prepare(dlg, null);
        if (dlg.ShowDialog() != true) return;

        if (!TryResolvePassword(full, listing, dlg.Password ?? savedPassword, out string? pwd)) return;
        Func<ConflictPrompt, ConflictDecision>? resolver = dlg.Overwrite == OverwritePolicy.Ask
            ? ConflictPromptService.Create(null)
            : null;
        var request = new ExtractRequest(full, null, dlg.DestinationDirectory, pwd,
            dlg.Overwrite, dlg.KeepStructure, true, listing.Entries.Count, resolver);
        _coordinator.RunExtract(request, dlg.DestinationDirectory, deleteSource, dlg.OpenFolderAfter);
    }

    private async Task ExtractHereAsync(string archivePath)
    {
        var opened = await LoadArchiveAsync(archivePath);
        if (opened == null) return;
        (string full, string? savedPassword, ArchiveListing listing) = opened.Value;

        string dir = Path.GetDirectoryName(full) ?? string.Empty;
        if (!TryResolvePassword(full, listing, savedPassword, out string? pwd)) return;
        OverwritePolicy policy = Enum.IsDefined(typeof(OverwritePolicy), _settings.OverwritePolicy)
            ? (OverwritePolicy)_settings.OverwritePolicy
            : OverwritePolicy.Rename;
        Func<ConflictPrompt, ConflictDecision>? resolver = policy == OverwritePolicy.Ask
            ? ConflictPromptService.Create(null)
            : null;
        var request = new ExtractRequest(full, null, dir, pwd,
            policy, _settings.KeepDirectoryStructure, true,
            listing.Entries.Count, resolver);
        _coordinator.RunExtract(request, dir, false, false);
    }

    private async Task SmartExtractAsync(string archivePath, bool deleteSource)
    {
        var opened = await LoadArchiveAsync(archivePath);
        if (opened == null) return;
        (string full, string? savedPassword, ArchiveListing listing) = opened.Value;

        string destination = SmartExtractPlanner.ResolveDestination(full, listing.Entries);
        if (!TryResolvePassword(full, listing, savedPassword, out string? pwd)) return;
        var request = new ExtractRequest(full, null, destination, pwd,
            OverwritePolicy.Rename, true, true, listing.Entries.Count);
        _coordinator.RunExtract(request, destination, deleteSource, false);
    }
}