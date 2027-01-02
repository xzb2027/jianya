using System;
using System.Collections.Generic;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using JianYa.Core.Engine;
using JianYa.Core.Services;
using JianYa.Core.Settings;
using Microsoft.Win32;

namespace JianYa.App.Dialogs;

/// <summary>
/// 高级压缩窗口（仿 7-Zip「添加压缩包」布局）：
/// 上方源清单；左栏「压缩」= 保存到 / 文件名 + 格式 / 压缩等级滑块 / 压缩方法 + 字典 / 分卷大小；
/// 右栏「加密」= 输入密码 / 重新输入 / 显示密码 / 四段密码强度提示 / 加密方法 / 加密文件名。
/// 「新建」按钮与右键「高级压缩」都打开本窗口。
/// </summary>
public partial class AdvancedCompressDialog : Window
{
    private readonly List<string> _sources = new();
    private readonly AppSettings _settings;
    private readonly Border[] _strengthSegments;
    private bool _syncingPassword;

    public AdvancedCompressDialog(AppSettings settings, IEnumerable<string>? initialSources = null,
        string? outputDir = null, string? baseName = null)
    {
        InitializeComponent();
        _settings = settings;
        _strengthSegments = new[] { StrengthSeg1, StrengthSeg2, StrengthSeg3, StrengthSeg4 };

        PasswordInput.PasswordChanged += OnPasswordInputChanged;
        PlainPasswordBox.TextChanged += OnPlainPasswordChanged;
        ConfirmPasswordInput.PasswordChanged += OnConfirmPasswordInputChanged;
        ConfirmPlainBox.TextChanged += OnConfirmPlainBoxChanged;

        BuildStaticCombos();
        SelectTag(FormatBox, settings.DefaultFormat);
        LevelSlider.Value = Math.Clamp(settings.DefaultCompressionLevel, 0, 9);
        SelectTag(VolumeBox, settings.DefaultVolumeBytes.ToString());
        EncryptNamesBox.IsChecked = settings.EncryptNames;
        HashCheck.IsChecked = settings.ShowHashAfterCompress;
        SelectTag(HashAlgorithmBox, FileHashService.NormalizeKey(settings.HashAlgorithm) ?? FileHashService.DefaultKey);
        UpdateHashControls();

        if (initialSources != null)
        {
            foreach (var s in initialSources)
            {
                if (!string.IsNullOrWhiteSpace(s)) _sources.Add(s);
            }
        }
        RefreshSources();

        string dir;
        if (!string.IsNullOrEmpty(outputDir) && Directory.Exists(outputDir))
        {
            dir = outputDir;
        }
        else
        {
            dir = ResolveDefaultOutputDirectory(initialSources);
        }
        OutputDirBox.Text = dir;
        FileNameBox.Text = baseName ?? string.Empty;

        OnLevelChanged(this, null!);
        OnFormatChanged(this, null!);
        UpdateStrength();
    }

    /// <summary>
    /// 默认输出目录不落 C 盘：优先用首个来源文件所在目录；没有来源时用系统盘以外的 D 盘根目录，
    /// 仅在机器没有 D 盘时才退回系统「文档」。
    /// </summary>
    private static string ResolveDefaultOutputDirectory(IEnumerable<string>? sources)
    {
        if (sources != null)
        {
            foreach (var source in sources)
            {
                try
                {
                    string? parent = Path.GetDirectoryName(source);
                    if (!string.IsNullOrEmpty(parent) && Directory.Exists(parent)) return parent;
                }
                catch { /* 忽略非法路径，继续找下一个 */ }
            }
        }
        try
        {
            foreach (var drive in DriveInfo.GetDrives())
            {
                if (drive.IsReady && string.Equals(drive.Name, "D:\\", StringComparison.OrdinalIgnoreCase))
                    return drive.RootDirectory.FullName;
            }
        }
        catch { /* 枚举驱动器失败时退回文档目录 */ }
        return Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments);
    }

    public string OutputPath { get; private set; } = string.Empty;
    public string Format { get; private set; } = "7z";
    public int Level { get; private set; } = 5;
    public string? Password { get; private set; }
    public bool EncryptNames { get; private set; }
    public long VolumeBytes { get; private set; }
    public bool ShowHashResult { get; private set; }
    public HashAlgorithmKind HashAlgorithm { get; private set; } = HashAlgorithmKind.Sha256;
    public List<CreateItemSpec> Items { get; private set; } = new();
    public List<string> Sources => new(_sources);

    private void BuildStaticCombos()
    {
        VolumeBox.Items.Clear();
        var volumes = new (string Label, long Bytes)[]
        {
            ("不分卷", 0),
            ("10 MB", 10L * 1024 * 1024),
            ("100 MB", 100L * 1024 * 1024),
            ("512 MB", 512L * 1024 * 1024),
            ("1 GB", 1024L * 1024 * 1024),
            ("2 GB", 2048L * 1024 * 1024),
            ("4 GB", 4096L * 1024 * 1024),
        };
        foreach (var (label, bytes) in volumes)
        {
            VolumeBox.Items.Add(new ComboBoxItem { Content = label, Tag = bytes.ToString() });
        }

        HashAlgorithmBox.Items.Clear();
        foreach (HashAlgorithmKind algorithm in FileHashService.All)
        {
            HashAlgorithmBox.Items.Add(new ComboBoxItem
            {
                Content = FileHashService.DisplayName(algorithm),
                Tag = FileHashService.Key(algorithm),
                ToolTip = FileHashService.Hint(algorithm),
            });
        }
    }

    private HashAlgorithmKind SelectedHashAlgorithm()
    {
        string tag = SelectedTag(HashAlgorithmBox);
        return FileHashService.TryParse(tag, out HashAlgorithmKind algorithm) ? algorithm : HashAlgorithmKind.Sha256;
    }

    private void UpdateHashControls()
    {
        if (HashAlgorithmBox == null || HashHintText == null) return;
        bool enabled = HashCheck.IsChecked == true;
        HashAlgorithmBox.IsEnabled = enabled;
        HashAlgorithmKind algorithm = SelectedHashAlgorithm();
        HashHintText.Text = enabled
            ? FileHashService.Hint(algorithm) + "；对最终压缩包文件计算，分卷时逐卷计算"
            : "针对最终压缩包文件；分卷则逐卷计算";
    }

    private void OnHashOptionChanged(object sender, RoutedEventArgs e) => UpdateHashControls();

    private void OnHashAlgorithmChanged(object sender, SelectionChangedEventArgs e) => UpdateHashControls();

    private void SelectTag(ComboBox box, string tag)
    {
        foreach (var item in box.Items)
        {
            if (item is ComboBoxItem cbi && string.Equals(cbi.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                box.SelectedItem = cbi;
                return;
            }
        }
        if (box.Items.Count > 0) box.SelectedIndex = 0;
    }

    private static string SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;

    private string CurrentFormat => SelectedTag(FormatBox) is { Length: > 0 } f ? f : "7z";

    private void RefreshSources()
    {
        SourcesList.Items.Clear();
        foreach (var s in _sources) SourcesList.Items.Add(s);
    }

    private void OnAddFilesClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog { Title = "选择要压缩的文件", Multiselect = true };
        if (dlg.ShowDialog(this) == true)
        {
            foreach (var file in dlg.FileNames) AddSource(file);
        }
    }

    private void OnAddFolderClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择要压缩的文件夹", Multiselect = false };
        if (dlg.ShowDialog(this) == true && !string.IsNullOrEmpty(dlg.FolderName)) AddSource(dlg.FolderName);
    }

    private void AddSource(string path)
    {
        path = Path.GetFullPath(path);
        if (_sources.Exists(p => string.Equals(p, path, StringComparison.OrdinalIgnoreCase))) return;
        _sources.Add(path);
        SourcesList.Items.Add(path);
        if (string.IsNullOrWhiteSpace(FileNameBox.Text))
        {
            string name = Path.GetFileNameWithoutExtension(path.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            if (!string.IsNullOrEmpty(name)) FileNameBox.Text = name;
        }
        ValidationText.Text = string.Empty;
    }

    private void OnRemoveClick(object sender, RoutedEventArgs e)
    {
        int index = SourcesList.SelectedIndex;
        if (index < 0 || index >= _sources.Count) return;
        _sources.RemoveAt(index);
        SourcesList.Items.RemoveAt(index);
        if (SourcesList.Items.Count > 0) SourcesList.SelectedIndex = Math.Min(index, SourcesList.Items.Count - 1);
    }

    private void OnBrowseOutputClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择保存位置", Multiselect = false };
        if (Directory.Exists(OutputDirBox.Text)) dlg.InitialDirectory = OutputDirBox.Text;
        if (dlg.ShowDialog(this) == true && !string.IsNullOrEmpty(dlg.FolderName)) OutputDirBox.Text = dlg.FolderName;
    }

    // ------------------------------------------------------------ 参数联动

    private void OnLevelChanged(object? sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (LevelText == null) return;
        int level = (int)Math.Round(LevelSlider.Value);
        LevelText.Text = "等级 " + level + " · " + Formatting.LevelName(level);
        UpdateCompressionInfo();
    }

    private void OnFormatChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (EncryptNamesBox == null) return;
        bool is7z = CurrentFormat == "7z";
        EncryptNamesBox.IsEnabled = is7z;
        if (!is7z) EncryptNamesBox.IsChecked = false;
        UpdateCompressionInfo();
    }

    /// <summary>7-Zip 风格的方法/字典提示：只随格式和等级显示，不暴露底层不支持的手动参数。</summary>
    private void UpdateCompressionInfo()
    {
        if (MethodText == null || DictionaryText == null || LevelSlider == null) return;
        bool is7z = CurrentFormat == "7z";
        int level = (int)Math.Round(LevelSlider.Value);
        MethodText.Text = is7z ? "LZMA2" : "Deflate";
        string dict = is7z ? DictionaryForLevel(level) : "32 KB";
        DictionaryText.Text = "字典 " + dict;
        if (EncryptionMethodText != null) EncryptionMethodText.Text = "AES-256";
    }

    private static string DictionaryForLevel(int level)
    {
        if (level <= 0) return "—";
        if (level <= 2) return "2 MB";
        if (level <= 4) return "8 MB";
        if (level <= 6) return "16 MB";
        if (level <= 8) return "32 MB";
        return "64 MB";
    }

    // ------------------------------------------------------------ 密码同步 / 强度

    private void OnShowPasswordChanged(object sender, RoutedEventArgs e)
    {
        if (PasswordInput == null || PlainPasswordBox == null) return;
        bool show = ShowPasswordCheck.IsChecked == true;
        PasswordInput.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        PlainPasswordBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        ConfirmPasswordInput.Visibility = show ? Visibility.Collapsed : Visibility.Visible;
        ConfirmPlainBox.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        if (show)
        {
            PlainPasswordBox.Text = PasswordInput.Password;
            ConfirmPlainBox.Text = ConfirmPasswordInput.Password;
        }
        else
        {
            PasswordInput.Password = PlainPasswordBox.Text;
            ConfirmPasswordInput.Password = ConfirmPlainBox.Text;
        }
    }

    private void OnPasswordInputChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword) return;
        _syncingPassword = true;
        PlainPasswordBox.Text = PasswordInput.Password;
        _syncingPassword = false;
        UpdateStrength();
    }

    private void OnPlainPasswordChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingPassword) return;
        _syncingPassword = true;
        PasswordInput.Password = PlainPasswordBox.Text;
        _syncingPassword = false;
        UpdateStrength();
    }

    private void OnConfirmPasswordInputChanged(object sender, RoutedEventArgs e)
    {
        if (_syncingPassword) return;
        _syncingPassword = true;
        ConfirmPlainBox.Text = ConfirmPasswordInput.Password;
        _syncingPassword = false;
        UpdateStrength();
    }

    private void OnConfirmPlainBoxChanged(object sender, TextChangedEventArgs e)
    {
        if (_syncingPassword) return;
        _syncingPassword = true;
        ConfirmPasswordInput.Password = ConfirmPlainBox.Text;
        _syncingPassword = false;
        UpdateStrength();
    }

    private void UpdateStrength()
    {
        if (StrengthLabelText == null || StrengthHintText == null || _strengthSegments == null) return;

        PasswordStrengthResult result = PasswordStrength.Evaluate(PasswordInput.Password);
        Brush idle = (Brush)FindResource("Brush.Hover");
        Brush textMuted = (Brush)FindResource("Brush.TextMuted");

        string? brushKey = result.Level switch
        {
            PasswordStrengthLevel.Weak => "Brush.PassWeak",
            PasswordStrengthLevel.Medium => "Brush.PassMedium",
            PasswordStrengthLevel.Strong => "Brush.PassStrong",
            PasswordStrengthLevel.VeryStrong => "Brush.PassVeryStrong",
            _ => null,
        };

        if (brushKey != null)
        {
            Brush levelBrush = (Brush)FindResource(brushKey);
            StrengthLabelText.Text = "密码强度：" + result.Label;
            StrengthLabelText.Foreground = levelBrush;
            for (int i = 0; i < _strengthSegments.Length; i++)
            {
                _strengthSegments[i].Background = i < result.FilledSegments ? levelBrush : idle;
            }
        }
        else
        {
            StrengthLabelText.Text = "密码强度：未设置";
            StrengthLabelText.Foreground = textMuted;
            for (int i = 0; i < _strengthSegments.Length; i++) _strengthSegments[i].Background = idle;
        }
        StrengthHintText.Text = result.Hint;

        const string mismatch = "两次输入的密码不一致。";
        bool isMismatch = ConfirmPasswordInput.Password.Length > 0 &&
                          !string.Equals(ConfirmPasswordInput.Password, PasswordInput.Password, StringComparison.Ordinal);
        if (isMismatch)
        {
            ValidationText.Text = mismatch;
        }
        else if (ValidationText.Text == mismatch)
        {
            ValidationText.Text = string.Empty;
        }
    }

    // ------------------------------------------------------------ 确认

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        ValidationText.Text = string.Empty;

        if (_sources.Count == 0)
        {
            ValidationText.Text = "请至少添加一个文件或文件夹。";
            return;
        }

        string dir = OutputDirBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir))
        {
            ValidationText.Text = "保存位置不存在，请重新选择。";
            return;
        }

        string format = CurrentFormat;
        string name = FileNameBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(name))
        {
            ValidationText.Text = "请填写文件名。";
            FileNameBox.Focus();
            return;
        }
        foreach (char c in Path.GetInvalidFileNameChars())
        {
            if (name.IndexOf(c) >= 0)
            {
                ValidationText.Text = "文件名包含无效字符：" + c;
                FileNameBox.Focus();
                return;
            }
        }
        if (name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 3);
        else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) name = name.Substring(0, name.Length - 4);
        if (string.IsNullOrWhiteSpace(name)) name = "压缩包";
        string outputPath = Path.Combine(dir, name + "." + format);

        if (OutputCollidesWithSource(outputPath))
        {
            ValidationText.Text = "保存位置和文件名不能与要压缩的源文件重合，否则会覆盖源文件。请修改文件名或保存位置。";
            FileNameBox.Focus();
            return;
        }

        if (File.Exists(outputPath))
        {
            var confirm = Services.DialogHost.Ask(this, "目标位置已存在同名文件：\n" + outputPath + "\n\n要覆盖它吗？\n（新压缩包成功生成后才会替换原文件，中途取消或失败不会破坏它。）",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (confirm != MessageBoxResult.Yes) return;
        }

        string pwd = PasswordInput.Password;
        if (pwd != ConfirmPasswordInput.Password)
        {
            ValidationText.Text = "两次输入的密码不一致。";
            ConfirmPasswordInput.Focus();
            return;
        }

        List<CreateItemSpec> items;
        try
        {
            items = BuildItems(_sources);
        }
        catch (Exception ex)
        {
            ValidationText.Text = "扫描源文件失败：" + ex.Message;
            return;
        }
        if (items.Count == 0)
        {
            ValidationText.Text = "所选内容为空，没有可压缩的文件。";
            return;
        }

        OutputPath = outputPath;
        Format = format;
        Level = (int)Math.Round(LevelSlider.Value);
        Password = string.IsNullOrEmpty(pwd) ? null : pwd;
        EncryptNames = EncryptNamesBox.IsChecked == true && format == "7z";
        VolumeBytes = long.TryParse(SelectedTag(VolumeBox), out long v) ? v : 0;
        ShowHashResult = HashCheck.IsChecked == true;
        HashAlgorithm = SelectedHashAlgorithm();
        Items = items;
        _settings.ShowHashAfterCompress = ShowHashResult;
        _settings.HashAlgorithm = FileHashService.Key(HashAlgorithm);
        try { SettingsStore.Save(_settings); } catch { /* 设置落盘失败不影响本次压缩 */ }
        DialogResult = true;
    }

    private static string PathKey(string path)
    {
        try
        {
            string full = Path.GetFullPath(path);
            string root = Path.GetPathRoot(full) ?? string.Empty;
            return full.Length > root.Length ? full.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) : full;
        }
        catch
        {
            return path;
        }
    }

    /// <summary>
    /// 输出压缩包不能覆盖任何待压缩的源文件，也不能覆盖即将被扫描进源文件夹的已有同名文件。
    /// 输出到源文件夹内的新文件名是允许的（此时扫描清单里没有这个新文件）。
    /// </summary>
    private bool OutputCollidesWithSource(string outputPath)
    {
        string outKey = PathKey(outputPath);
        foreach (string source in _sources)
        {
            string srcKey = PathKey(source);
            if (string.Equals(srcKey, outKey, StringComparison.OrdinalIgnoreCase)) return true;
            if (Directory.Exists(source) && File.Exists(outputPath))
            {
                string prefix = srcKey.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? srcKey
                    : srcKey + Path.DirectorySeparatorChar;
                if (outKey.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            }
        }
        return false;
    }

    /// <summary>把源文件/文件夹展开成压缩条目：文件夹保留自身名字，内部路径用 \ 分隔。</summary>
    public static List<CreateItemSpec> BuildItems(IEnumerable<string> sources)
        => BuildItems(sources, out _);

    /// <summary>
    /// 展开源清单，并统计「打不开、被跳过」的目录数（unreadableCount）。
    /// 自己递归而不用 RecurseSubdirectories：这样才能逐目录捕获失败并计数，
    /// 同时把 junction / 符号链接挡在递归之外（否则会重复遍历甚至死循环）。
    /// </summary>
    public static List<CreateItemSpec> BuildItems(IEnumerable<string> sources, out int unreadableCount)
    {
        var items = new List<CreateItemSpec>();
        int unreadable = 0;
        // 包内路径唯一化：多选合并后（或两个源目录同名时）容易出现同一个 \a\b.txt，
        // 7z/zip 会直接写出两个同名条目，解压时互相覆盖。这里按 name (2).ext 递增。
        var usedArcPaths = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        var options = new EnumerationOptions
        {
            RecurseSubdirectories = false,
            IgnoreInaccessible = false,
            AttributesToSkip = FileAttributes.None,
            ReturnSpecialDirectories = false,
        };

        foreach (var source in sources)
        {
            if (Directory.Exists(source))
            {
                string rootName = Path.GetFileName(Path.TrimEndingDirectorySeparator(source));
                if (string.IsNullOrEmpty(rootName)) rootName = "文件夹";
                rootName = UniqueArcPath(usedArcPaths, rootName);
                items.Add(new CreateItemSpec(source, rootName, true));

                var pending = new Stack<(string Dir, string Prefix)>();
                pending.Push((source, rootName));
                while (pending.Count > 0)
                {
                    (string dir, string prefix) = pending.Pop();

                    string[] entries;
                    try
                    {
                        entries = Directory.GetFileSystemEntries(dir, "*", options);
                    }
                    catch
                    {
                        // 整层目录不可读（权限/占用）：记一笔，交给上层决定能不能仍算「完整」
                        unreadable++;
                        continue;
                    }

                    foreach (string entry in entries)
                    {
                        FileAttributes attributes;
                        try
                        {
                            attributes = File.GetAttributes(entry);
                        }
                        catch
                        {
                            unreadable++;
                            continue;
                        }

                        bool isDir = (attributes & FileAttributes.Directory) != 0;
                        string arcPath = UniqueArcPath(usedArcPaths, prefix + "\\" + Path.GetFileName(entry));
                        items.Add(new CreateItemSpec(entry, arcPath, isDir));

                        if (isDir && (attributes & FileAttributes.ReparsePoint) == 0)
                        {
                            pending.Push((entry, arcPath));
                        }
                    }
                }
            }
            else if (File.Exists(source))
            {
                items.Add(new CreateItemSpec(source, UniqueArcPath(usedArcPaths, Path.GetFileName(source)), false));
            }
        }

        unreadableCount = unreadable;
        return items;
    }

    /// <summary>
    /// 给包内路径分配一个不重名的位置：已占用时按 "名字 (2).扩展名" 递增
    /// （目录同理，目录的递增名会作为它内部条目的前缀继续使用）。
    /// </summary>
    private static string UniqueArcPath(Dictionary<string, int> used, string wanted)
    {
        string key = wanted.ToLowerInvariant();
        if (!used.ContainsKey(key))
        {
            used[key] = 1;
            return wanted;
        }

        int slash = wanted.LastIndexOf('\\');
        string dirPart = slash >= 0 ? wanted.Substring(0, slash + 1) : string.Empty;
        string leaf = slash >= 0 ? wanted.Substring(slash + 1) : wanted;
        string ext = Path.GetExtension(leaf);
        string stem = ext.Length > 0 ? leaf.Substring(0, leaf.Length - ext.Length) : leaf;

        int n = used[key] + 1;
        string candidate;
        do
        {
            candidate = dirPart + stem + " (" + n + ")" + ext;
            n++;
        }
        while (used.ContainsKey(candidate.ToLowerInvariant()));

        used[key] = n;
        used[candidate.ToLowerInvariant()] = 1;
        return candidate;
    }
}