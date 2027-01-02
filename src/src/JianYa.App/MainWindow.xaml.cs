using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using JianYa.App.Dialogs;
using JianYa.App.Services;
using JianYa.Core.Engine;
using JianYa.Core.Jobs;
using JianYa.Core.Services;
using JianYa.Core.Settings;
using Microsoft.Win32;

namespace JianYa.App;

public partial class MainWindow : Window
{
    private readonly IArchiveEngine _engine;
    private readonly AppSettings _settings;
    private OperationCoordinator _coordinator;
    private IReadOnlyList<EntryRow> _rows = Array.Empty<EntryRow>();

    private ArchiveListing? _listing;
    private string? _archivePath;
    private string? _password;
    private string _viewMode = "details";
    private ArchiveFolderTree? _tree;
    private ArchiveTreeNode? _currentFolder;
    private readonly List<ArchiveTreeNode> _backStack = new();
    /// <summary>每个文件夹的 EntryRow 列表缓存：来回切目录、筛选、排序都不再重新构造行对象。</summary>
    private readonly Dictionary<ArchiveTreeNode, List<EntryRow>> _rowCache = new();

    // ---- 筛选 / 排序（只作用于当前文件夹）----
    private List<EntryRow> _folderRows = new();
    private string _filterText = string.Empty;
    private string? _sortKey;
    private bool _sortAscending = true;
    private readonly DispatcherTimer _filterTimer;
    private bool _suppressFilter;

    // ---- 本地目录浏览 ----
    private bool _localMode;
    private string _localPath = string.Empty;
    private IReadOnlyList<LocalRow> _localRows = Array.Empty<LocalRow>();
    private readonly List<string> _localBackStack = new();

    private static readonly (string Key, string Header, string Binding, double Width)[] DetailColumnDefs =
    {
        ("name", "名称", "", 380),
        ("size", "大小", "SizeText", 100),
        ("packed", "压缩后", "PackedText", 100),
        ("ratio", "压缩率", "RatioText", 90),
        ("type", "类型", "TypeText", 110),
        ("method", "压缩方式", "MethodText", 96),
        ("modified", "修改时间", "ModifiedText", 150),
        ("crc", "CRC32", "CrcText", 100),
        ("encrypted", "加密", "EncryptedText", 64),
    };

    /// <summary>对齐 Windows 资源管理器的 8 种视图（顺序与资源管理器「查看」菜单一致）。</summary>
    private static readonly (string Key, string Label)[] ViewModeDefs =
    {
        ("xlarge", "超大图标"),
        ("large", "大图标"),
        ("medium", "中图标"),
        ("small", "小图标"),
        ("list", "列表"),
        ("details", "详细信息"),
        ("tiles", "平铺"),
        ("content", "内容"),
    };

    private readonly HashSet<string> _detailColumns = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, GridViewColumn> _columnByKey = new(StringComparer.OrdinalIgnoreCase);

    private readonly string? _launchArg;

    public MainWindow(IArchiveEngine engine, AppSettings settings, string? launchArg = null)
    {
        InitializeComponent();
        _engine = engine;
        _settings = settings;
        _coordinator = new OperationCoordinator(engine, settings, this);
        _launchArg = launchArg;
        _viewMode = settings.ViewMode;
        LoadDetailColumnSelection();

        // 首次启动按工作区收缩并居中，之后恢复用户调整过的大小与位置
        WindowPlacement.RestoreOrFit(this);
        Closing += (_, _) => WindowPlacement.Save(this);

        _filterTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
        _filterTimer.Tick += OnFilterTimerTick;

        EntryList.ItemsSource = _rows;
        EntryIcons.ItemsSource = _rows;
        EntryListMode.ItemsSource = _rows;
        EntryContent.ItemsSource = _rows;
        RebuildColumns(preserveWidths: false);
        EntryList.AddHandler(GridViewColumnHeader.ClickEvent, new RoutedEventHandler(OnColumnHeaderClick));

        try
        {
            if (File.Exists(AppIcons.MainIconPath)) Icon = BitmapFrame.Create(new Uri(AppIcons.MainIconPath, UriKind.Absolute));
        }
        catch { }
        EmptyIcon.Source = AppIcons.Load("main", 128);
        ArchiveIcon.Source = AppIcons.Load("main", 32);

        ApplyViewMode();

        Loaded += async (_, _) =>
        {
            if (!string.IsNullOrEmpty(_launchArg))
            {
                await OpenArchiveAsync(_launchArg!);
            }
        };
    }

    private bool HasArchive => _listing != null && _archivePath != null;

    // ================================================================ 打开 / 关闭

    public async Task OpenArchiveAsync(string path, string? password = null)
    {
        string full;
        try { full = Path.GetFullPath(path); }
        catch { DialogHost.ShowMessage(this, "压缩包路径无效。", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (!File.Exists(full))
        {
            DialogHost.ShowMessage(this, "找不到文件：" + full, MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        StatusText.Text = "正在读取压缩包…";
        string? pwd = password;
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                ArchiveListing listing = await _engine.ListAsync(full, pwd);
                ApplyListing(full, pwd, listing);
                return;
            }
            catch (JianYaException ex) when (ex.Code == JianYaErrorCode.PasswordRequired || ex.Code == JianYaErrorCode.WrongPassword)
            {
                string message = ex.Code == JianYaErrorCode.WrongPassword ? "密码不正确，请重新输入。" : "这个压缩包需要密码才能打开。";
                string? entered = PasswordDialog.Ask(this, Path.GetFileName(full), message);
                if (entered == null)
                {
                    StatusText.Text = "已取消打开";
                    return;
                }
                pwd = entered;
            }
            catch (JianYaException ex)
            {
                DialogHost.ShowMessage(this, DialogHost.FormatOpenArchiveError(ex.Message), MessageBoxButton.OK, MessageBoxImage.Error);
                StatusText.Text = "打开失败";
                return;
            }
            catch (Exception ex)
            {
                DialogHost.ShowMessage(this, DialogHost.FormatOpenArchiveError(ex.Message), MessageBoxButton.OK, MessageBoxImage.Error);
                StatusText.Text = "打开失败";
                return;
            }
        }
        DialogHost.ShowMessage(this, "密码连续错误，已放弃打开。", MessageBoxButton.OK, MessageBoxImage.Warning);
        StatusText.Text = "打开失败";
    }

    private void ApplyListing(string fullPath, string? password, ArchiveListing listing)
    {
        _archivePath = fullPath;
        _password = password;
        _listing = listing;
        _tree = ArchiveFolderTree.Build(listing.Entries);
        _currentFolder = _tree.Root;
        _backStack.Clear();
        _rowCache.Clear();
        _localMode = false;
        _sortKey = null;
        _sortAscending = true;
        ResetFilter();
        UpdateHeaderLabels();

        ArchiveNameText.Text = Path.GetFileName(fullPath);
        string info = listing.Info.Format + "  ·  " + listing.Entries.Count + " 个条目  ·  解压后 " +
                      Formatting.Size(listing.Info.TotalSize) + "  ·  压缩包 " + Formatting.Size(listing.Info.PhysicalSize);
        if (listing.Info.IsEncrypted) info += "  ·  已加密";
        ArchiveInfoText.Text = info;
        ArchiveIcon.Source = AppIcons.Load(FormatCatalog.IconIdForFile(fullPath), 32);
        Title = Path.GetFileName(fullPath) + " - 简压";

        ShowCurrentFolder();
        ApplyViewMode();
    }

    private void CloseArchive()
    {
        _listing = null;
        _archivePath = null;
        _password = null;
        _tree = null;
        _currentFolder = null;
        _backStack.Clear();
        _rowCache.Clear();
        _folderRows = new List<EntryRow>();
        _rows = Array.Empty<EntryRow>();
        _sortKey = null;
        _sortAscending = true;
        ResetFilter();
        UpdateHeaderLabels();
        EntryList.ItemsSource = _rows;
        EntryIcons.ItemsSource = _rows;
        EntryListMode.ItemsSource = _rows;
        EntryContent.ItemsSource = _rows;
        Title = "简压";
        ApplyViewMode();
    }

    private List<EntryRow> GetRowsForFolder(ArchiveTreeNode folder)
    {
        if (_rowCache.TryGetValue(folder, out List<EntryRow>? cached)) return cached;
        var rows = new List<EntryRow>(folder.Children.Count);
        foreach (ArchiveTreeNode node in folder.Children) rows.Add(new EntryRow(node.Entry));
        _rowCache[folder] = rows;
        return rows;
    }

    private void ShowCurrentFolder()
    {
        _folderRows = (_tree != null && _currentFolder != null) ? GetRowsForFolder(_currentFolder) : new List<EntryRow>();
        ApplyFolderView();
        UpdateNavigationUI();
    }

    /// <summary>把当前文件夹（经筛选 + 排序后）的结果整体替换为列表控件的数据源（一次 Reset，不逐条通知）。</summary>
    private void ApplyFolderView()
    {
        IEnumerable<EntryRow> query = _folderRows;
        if (_filterText.Length > 0)
        {
            string filter = _filterText;
            query = query.Where(r => r.DisplayName.IndexOf(filter, StringComparison.OrdinalIgnoreCase) >= 0);
        }
        if (_sortKey != null) query = SortRows(query, _sortKey, _sortAscending);
        _rows = query.ToList();
        EntryList.ItemsSource = _rows;
        EntryIcons.ItemsSource = _rows;
        EntryListMode.ItemsSource = _rows;
        EntryContent.ItemsSource = _rows;
        UpdateStatusText();
    }

    private void NavigateTo(ArchiveTreeNode folder, bool rememberCurrent)
    {
        if (!HasArchive || _tree == null || _currentFolder == null) return;
        if (ReferenceEquals(folder, _currentFolder)) return;
        if (!folder.IsRoot && !folder.IsDirectory) return;
        if (rememberCurrent) _backStack.Add(_currentFolder);
        _currentFolder = folder;
        ShowCurrentFolder();
    }

    private void NavigateUp()
    {
        if (!HasArchive || _currentFolder == null || _currentFolder.IsRoot) return;
        ArchiveTreeNode? parent = _currentFolder.Parent;
        if (parent == null) return;
        _backStack.Add(_currentFolder);
        _currentFolder = parent;
        ShowCurrentFolder();
    }

    private void NavigateBack()
    {
        if (!HasArchive || _currentFolder == null) return;
        while (_backStack.Count > 0)
        {
            ArchiveTreeNode target = _backStack[^1];
            _backStack.RemoveAt(_backStack.Count - 1);
            if (ReferenceEquals(target, _currentFolder)) continue;
            _currentFolder = target;
            ShowCurrentFolder();
            return;
        }
        NavigateUp();
    }

    private void UpdateNavigationUI()
    {
        bool has = HasArchive && _tree != null && _currentFolder != null && !_localMode;
        BackButton.IsEnabled = has && _backStack.Count > 0;
        UpButton.IsEnabled = has && _currentFolder != null && !_currentFolder.IsRoot;
        BreadcrumbPanel.Children.Clear();
        if (!has) return;

        var chain = new List<ArchiveTreeNode>();
        for (ArchiveTreeNode? node = _currentFolder; node != null && !node.IsRoot; node = node.Parent)
            chain.Add(node);
        chain.Reverse();

        AddBreadcrumb(_tree!.Root, Path.GetFileName(_archivePath!), isCurrent: chain.Count == 0);
        foreach (ArchiveTreeNode node in chain)
        {
            AddBreadcrumbSeparator();
            AddBreadcrumb(node, node.Name, isCurrent: ReferenceEquals(node, _currentFolder));
        }

        UpdateStatusText();
    }

    private void AddBreadcrumb(ArchiveTreeNode node, string label, bool isCurrent)
    {
        if (isCurrent)
        {
            BreadcrumbPanel.Children.Add(new TextBlock
            {
                Text = label,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(4, 0, 4, 0),
            });
            return;
        }
        var button = new Button
        {
            // 用 TextBlock 而非字符串：避免 WPF 把文件名里的下划线当成快捷键标记吞掉
            Content = new TextBlock { Text = label, VerticalAlignment = VerticalAlignment.Center },
            Style = (Style)FindResource("ToolButtonStyle"),
            Padding = new Thickness(8, 2, 8, 2),
            Margin = new Thickness(0),
            Tag = node,
            ToolTip = node.IsRoot ? _archivePath : node.Path,
        };
        button.Click += OnBreadcrumbClick;
        BreadcrumbPanel.Children.Add(button);
    }

    private void AddBreadcrumbSeparator()
    {
        BreadcrumbPanel.Children.Add(new TextBlock
        {
            Text = "›",
            Opacity = 0.65,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(2, 0, 2, 0),
        });
    }

    private void OnBackClick(object sender, RoutedEventArgs e) => NavigateBack();
    private void OnUpClick(object sender, RoutedEventArgs e) => NavigateUp();

    private void OnBreadcrumbClick(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: ArchiveTreeNode node }) NavigateTo(node, rememberCurrent: true);
    }

    // ================================================================ 选中 / 打开条目

    private ItemsControl ActiveListControl()
    {
        if (_viewMode == "details") return EntryList;
        if (_viewMode == "list") return EntryListMode;
        if (_viewMode == "content") return EntryContent;
        return EntryIcons;
    }

    private List<EntryRow> SelectedRows()
    {
        if (_localMode) return new List<EntryRow>();
        if (_viewMode == "details") return EntryList.SelectedItems.Cast<EntryRow>().ToList();
        if (_viewMode == "list") return EntryListMode.SelectedItems.Cast<EntryRow>().ToList();
        if (_viewMode == "content") return EntryContent.SelectedItems.Cast<EntryRow>().ToList();
        return EntryIcons.SelectedItems.Cast<EntryRow>().ToList();
    }

    private EntryRow? SelectedRow() => SelectedRows().FirstOrDefault();

    private void OnEntrySelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded) return;
        UpdateStatusText();
    }

    private void OnEntryDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (_localMode) return;
        object? dc;
        if (ReferenceEquals(sender, EntryList))
            dc = FindVisualAncestor<ListViewItem>(e.OriginalSource as DependencyObject)?.DataContext;
        else
            dc = FindVisualAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext;
        if (dc is not EntryRow row) return;

        if (row.Entry.IsDirectory)
        {
            ArchiveTreeNode? folder = _tree?.FindFolder(row.FullPath);
            if (folder != null)
            {
                NavigateTo(folder, rememberCurrent: true);
                e.Handled = true;
            }
            return;
        }
        e.Handled = true;
        _ = OpenEntryTempAsync(row);
    }

    /// <summary>双击/「打开」压缩包内文件：临时解压到程序数据目录 data\temp\Open（不可写回退系统临时目录），再用系统默认程序打开。</summary>
    private async Task OpenEntryTempAsync(EntryRow row)
    {
        if (!HasArchive || row.Entry.IsDirectory) return;
        string archive = _archivePath!;
        if (!TryResolvePassword(_password, out string? pwd)) return;

        if (row.Entry.Size > 300UL * 1024 * 1024)
        {
            MessageBoxResult answer = DialogHost.Ask(this,
                "「" + row.DisplayName + "」解压后约 " + Formatting.Size(row.Entry.Size) +
                "，将临时解压到程序临时目录（data\\temp\\Open）再用默认程序打开。\n\n继续吗？",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer != MessageBoxResult.Yes) return;
        }

        string stem = Path.GetFileNameWithoutExtension(archive);
        string tempDir;
        try
        {
            // 优先程序目录 data\temp\Open（不可写时自动回退系统临时目录）；每次打开前先清旧同名目录
            tempDir = OpenTempStore.PrepareDirectory(stem);
        }
        catch (Exception ex)
        {
            StatusText.Text = "临时解压失败";
            DialogHost.ShowMessage(this, "无法打开「" + row.DisplayName + "」：无法准备临时解压目录。\n" + ex.Message,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        try
        {
            StatusText.Text = "正在临时解压：" + row.DisplayName;
            var request = new ExtractRequest(archive, new List<int> { row.Entry.Index }, tempDir, pwd,
                OverwritePolicy.Overwrite, true, true, 1);
            await _engine.ExtractAsync(request, null);
        }
        catch (Exception ex)
        {
            StatusText.Text = "临时解压失败";
            DialogHost.ShowMessage(this, "无法打开「" + row.DisplayName + "」：临时解压失败。\n" + ex.Message,
                MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        string rel = string.Join(Path.DirectorySeparatorChar, SmartExtractPlanner.SplitPath(row.Entry.Path));
        string file = Path.Combine(tempDir, rel);
        if (!File.Exists(file))
        {
            try { file = Directory.GetFiles(tempDir, row.DisplayName, SearchOption.AllDirectories).FirstOrDefault() ?? file; }
            catch { }
        }
        if (!File.Exists(file))
        {
            StatusText.Text = "临时解压后找不到文件：" + row.DisplayName;
            return;
        }
        OpenLocalFile(file, row.DisplayName);
    }

    private void OpenLocalFile(string path, string? displayName = null)
    {
        string label = displayName ?? Path.GetFileName(path);
        try
        {
            Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
            StatusText.Text = "已用默认程序打开：" + label;
        }
        catch (Exception ex)
        {
            DialogHost.ShowMessage(this, "无法用默认程序打开「" + label + "」。\n" + ex.Message +
                "\n\n可以点「解压到」把它解出来再打开。", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Handled) return;

        if (_localMode)
        {
            if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.Left) { LocalGoBack(); e.Handled = true; return; }
            if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Back && Keyboard.FocusedElement is not TextBox) { LocalGoBack(); e.Handled = true; return; }
            if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.L) { LocalPathBox.Focus(); LocalPathBox.SelectAll(); e.Handled = true; return; }
            return;
        }

        if (!HasArchive) return;

        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.F)
        {
            FilterBox.Focus();
            FilterBox.SelectAll();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Control && e.Key == Key.T)
        {
            RunTest();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.Left)
        {
            NavigateBack();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.Alt && e.Key == Key.Up)
        {
            NavigateUp();
            e.Handled = true;
            return;
        }
        if (Keyboard.FocusedElement is TextBox) return;
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Back)
        {
            if (_backStack.Count > 0) NavigateBack();
            else NavigateUp();
            e.Handled = true;
            return;
        }
        if (Keyboard.Modifiers == ModifierKeys.None && e.Key == Key.Enter)
        {
            EntryRow? row = SelectedRow();
            if (row == null) return;
            if (row.Entry.IsDirectory)
            {
                ArchiveTreeNode? folder = _tree?.FindFolder(row.FullPath);
                if (folder != null)
                {
                    NavigateTo(folder, rememberCurrent: true);
                    e.Handled = true;
                }
            }
            else
            {
                e.Handled = true;
                _ = OpenEntryTempAsync(row);
            }
        }
    }

    private void OnCloseArchiveClick(object sender, RoutedEventArgs e) => CloseArchive();

    // ================================================================ 顶部按钮

    private void OnNewClick(object sender, RoutedEventArgs e) => ShowNewCompressDialog(null);

    private void ShowNewCompressDialog(IEnumerable<string>? sources)
    {
        var dlg = new AdvancedCompressDialog(_settings, sources) { Owner = this };
        if (dlg.ShowDialog() == true) RunCompressDialog(dlg);
    }

    private void OnOpenClick(object sender, RoutedEventArgs e) => OpenWithDialog();

    private async void OpenWithDialog()
    {
        var dlg = new OpenFileDialog
        {
            Title = "打开压缩包",
            Filter = "压缩包|*.7z;*.zip;*.rar;*.tar;*.gz;*.bz2;*.xz;*.zst;*.tgz;*.iso;*.pmfx;*.cab;*.wim;*.esd;*.vhd;*.001;*.apk;*.cbr;*.cbz;*.epub;*.jar;*.msi|所有文件|*.*",
            Multiselect = false,
        };
        if (dlg.ShowDialog(this) == true) await OpenArchiveAsync(dlg.FileName);
    }

    private async void OnExtractToClick(object sender, RoutedEventArgs e) => await ShowExtractDialogAsync(false);

    private void OnTestClick(object sender, RoutedEventArgs e) => RunTest();

    /// <summary>测试压缩包（有选中项就只测选中项；否则测全部）。</summary>
    private void RunTest()
    {
        if (!HasArchive) return;
        if (!TryResolvePassword(_password, out string? pwd)) return;
        List<EntryRow> selected = SelectedRows();
        IReadOnlyList<int>? indices = selected.Count > 0 ? selected.Select(r => r.Entry.Index).ToList() : null;
        int total = selected.Count > 0 ? selected.Count : _listing!.Entries.Count;

        OperationState state = _coordinator.RunTest(_archivePath!, indices, pwd, total,
            out OperationSummary? summary, out string? error);
        switch (state)
        {
            case OperationState.Completed:
                StatusText.Text = "测试通过：共 " + (summary?.ReportedCount ?? total) + " 项校验正常";
                break;
            case OperationState.CompletedWithErrors:
                StatusText.Text = "测试未通过：" + (summary?.FailedCount ?? 0) + " 项校验失败";
                break;
            case OperationState.Cancelled:
                StatusText.Text = "已取消测试";
                break;
            case OperationState.Failed:
                StatusText.Text = "测试失败：" + (error ?? "未知错误");
                break;
        }
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        var dlg = new SettingsDialog(_settings) { Owner = this };
        if (dlg.ShowDialog() == true)
        {
            CopySettings(_settings, dlg.Result);
            ThemeManager.Apply(_settings.Theme);
            ShellIconService.ClearCache();
            _coordinator = new OperationCoordinator(_engine, _settings, this);
            _viewMode = _settings.ViewMode;
            ApplyViewMode();
            LoadDetailColumnSelection();
            RebuildColumns(preserveWidths: true);
            StatusText.Text = "设置已保存并生效";
            UpdateStatusText();
        }
    }

    private static void CopySettings(AppSettings target, AppSettings source)
    {
        target.Theme = source.Theme;
        target.DefaultCompressionLevel = source.DefaultCompressionLevel;
        target.DefaultFormat = source.DefaultFormat;
        target.DefaultVolumeBytes = source.DefaultVolumeBytes;
        target.ViewMode = source.ViewMode;
        target.DetailColumns = new List<string>(source.DetailColumns);
        target.OverwritePolicy = source.OverwritePolicy;
        target.KeepDirectoryStructure = source.KeepDirectoryStructure;
        target.OpenFolderAfterExtract = source.OpenFolderAfterExtract;
        target.ShowCompletionTip = source.ShowCompletionTip;
        target.EncryptNames = source.EncryptNames;
        target.EnabledContextItems = new List<string>(source.EnabledContextItems);
        target.CascadeContextMenu = source.CascadeContextMenu;
        target.HideContextMenu = source.HideContextMenu;
        target.AssociatedExtensions = new List<string>(source.AssociatedExtensions);
    }

    // ================================================================ 筛选 / 排序

    private void ResetFilter()
    {
        _filterText = string.Empty;
        _filterTimer?.Stop();
        if (FilterBox != null && FilterBox.Text.Length > 0)
        {
            _suppressFilter = true;
            FilterBox.Text = string.Empty;
            _suppressFilter = false;
        }
    }

    private void OnFilterTextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressFilter) return;
        _filterTimer.Stop();
        _filterTimer.Start();
    }

    private void OnFilterTimerTick(object? sender, EventArgs e)
    {
        _filterTimer.Stop();
        string text = FilterBox.Text.Trim();
        if (text == _filterText) return;
        _filterText = text;
        if (HasArchive && !_localMode) ApplyFolderView();
    }

    private void OnFilterPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            _filterText = string.Empty;
            _filterTimer.Stop();
            _suppressFilter = true;
            FilterBox.Text = string.Empty;
            _suppressFilter = false;
            if (HasArchive) ApplyFolderView();
            ActiveListControl().Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Enter)
        {
            _filterTimer.Stop();
            _filterText = FilterBox.Text.Trim();
            if (HasArchive) ApplyFolderView();
            ActiveListControl().Focus();
            e.Handled = true;
        }
    }

    private void OnColumnHeaderClick(object sender, RoutedEventArgs e)
    {
        if (!HasArchive || _localMode) return;
        var header = e.OriginalSource as GridViewColumnHeader ?? FindVisualAncestor<GridViewColumnHeader>(e.OriginalSource as DependencyObject);
        if (header?.Column == null) return;
        string? key = null;
        foreach (var pair in _columnByKey)
        {
            if (ReferenceEquals(pair.Value, header.Column)) { key = pair.Key; break; }
        }
        if (key == null) return;
        if (_sortKey == key) _sortAscending = !_sortAscending;
        else { _sortKey = key; _sortAscending = true; }
        UpdateHeaderLabels();
        ApplyFolderView();
        StatusText.Text = "已按「" + HeaderLabel(key) + "」" + (_sortAscending ? "升序" : "降序") + "排序";
    }

    private static string HeaderLabel(string key)
    {
        foreach (var def in DetailColumnDefs)
        {
            if (def.Key == key) return def.Header;
        }
        return key;
    }

    private void UpdateHeaderLabels()
    {
        foreach (var def in DetailColumnDefs)
        {
            if (!_columnByKey.TryGetValue(def.Key, out GridViewColumn? column)) continue;
            column.Header = _sortKey == def.Key ? def.Header + (_sortAscending ? "  ▲" : "  ▼") : def.Header;
        }
    }

    private static IEnumerable<EntryRow> SortRows(IEnumerable<EntryRow> source, string key, bool asc)
    {
        switch (key)
        {
            case "size":
                return asc
                    ? source.OrderBy(r => r.Entry.IsDirectory ? 0UL : r.Entry.Size)
                    : source.OrderByDescending(r => r.Entry.IsDirectory ? 0UL : r.Entry.Size);
            case "packed":
                return asc
                    ? source.OrderBy(r => r.Entry.IsDirectory ? 0UL : r.Entry.PackedSize)
                    : source.OrderByDescending(r => r.Entry.IsDirectory ? 0UL : r.Entry.PackedSize);
            case "ratio":
                return asc ? source.OrderBy(RatioOf) : source.OrderByDescending(RatioOf);
            case "type":
                return asc
                    ? source.OrderBy(r => r.TypeText, StringComparer.CurrentCultureIgnoreCase)
                    : source.OrderByDescending(r => r.TypeText, StringComparer.CurrentCultureIgnoreCase);
            case "method":
                return asc
                    ? source.OrderBy(r => r.MethodText, StringComparer.CurrentCultureIgnoreCase)
                    : source.OrderByDescending(r => r.MethodText, StringComparer.CurrentCultureIgnoreCase);
            case "modified":
                return asc
                    ? source.OrderBy(r => r.Entry.Modified ?? DateTime.MinValue)
                    : source.OrderByDescending(r => r.Entry.Modified ?? DateTime.MinValue);
            case "crc":
                return asc
                    ? source.OrderBy(r => r.CrcText, StringComparer.Ordinal)
                    : source.OrderByDescending(r => r.CrcText, StringComparer.Ordinal);
            case "encrypted":
                return asc ? source.OrderBy(r => r.Entry.IsEncrypted) : source.OrderByDescending(r => r.Entry.IsEncrypted);
            default:
                return asc
                    ? source.OrderBy(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase)
                    : source.OrderByDescending(r => r.DisplayName, StringComparer.CurrentCultureIgnoreCase);
        }
    }

    private static double RatioOf(EntryRow row)
    {
        if (row.Entry.IsDirectory || row.Entry.Size == 0) return -1;
        return 1.0 - (double)row.Entry.PackedSize / row.Entry.Size;
    }

    // ================================================================ 条目右键菜单

    private void OnEntryPreviewRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not ItemsControl list) return;
        object? dc;
        if (list is ListView)
            dc = FindVisualAncestor<ListViewItem>(e.OriginalSource as DependencyObject)?.DataContext;
        else
            dc = FindVisualAncestor<ListBoxItem>(e.OriginalSource as DependencyObject)?.DataContext;
        if (dc is not EntryRow) return;

        if (list is ListBox lb)
        {
            if (!lb.SelectedItems.Contains(dc)) { lb.SelectedItems.Clear(); lb.SelectedItems.Add(dc); }
        }
        else if (list is ListView lv)
        {
            if (!lv.SelectedItems.Contains(dc)) { lv.SelectedItems.Clear(); lv.SelectedItems.Add(dc); }
        }
    }

    private async void OnCtxOpenClick(object sender, RoutedEventArgs e)
    {
        EntryRow? row = SelectedRow();
        if (row == null) return;
        if (row.Entry.IsDirectory)
        {
            ArchiveTreeNode? folder = _tree?.FindFolder(row.FullPath);
            if (folder != null) NavigateTo(folder, rememberCurrent: true);
        }
        else
        {
            await OpenEntryTempAsync(row);
        }
    }

    private async void OnCtxExtractSelectedClick(object sender, RoutedEventArgs e) => await ShowExtractDialogAsync(false);

    private void OnCtxCopyNameClick(object sender, RoutedEventArgs e)
    {
        List<EntryRow> rows = SelectedRows();
        if (rows.Count == 0) return;
        TrySetClipboard(string.Join(Environment.NewLine, rows.Select(r => r.DisplayName)), "已复制 " + rows.Count + " 个文件名");
    }

    private void OnCtxCopyPathClick(object sender, RoutedEventArgs e)
    {
        List<EntryRow> rows = SelectedRows();
        if (rows.Count == 0) return;
        TrySetClipboard(string.Join(Environment.NewLine, rows.Select(r => r.FullPath)), "已复制 " + rows.Count + " 个路径");
    }

    private void TrySetClipboard(string text, string okStatus)
    {
        try
        {
            Clipboard.SetText(text);
            StatusText.Text = okStatus;
        }
        catch (Exception ex)
        {
            StatusText.Text = "复制失败：" + ex.Message;
        }
    }

    private void OnCtxSelectAllClick(object sender, RoutedEventArgs e)
    {
        if (EntryList.IsVisible) EntryList.SelectAll();
        else if (EntryIcons.IsVisible) EntryIcons.SelectAll();
        else if (EntryListMode.IsVisible) EntryListMode.SelectAll();
        else if (EntryContent.IsVisible) EntryContent.SelectAll();
    }

    private void OnCtxTestClick(object sender, RoutedEventArgs e) => RunTest();

    // ================================================================ 详细信息列定制

    private void LoadDetailColumnSelection()
    {
        _detailColumns.Clear();
        _detailColumns.Add("name");
        if (_settings.DetailColumns != null)
        {
            var known = new HashSet<string>(DetailColumnDefs.Select(d => d.Key), StringComparer.OrdinalIgnoreCase);
            foreach (string raw in _settings.DetailColumns)
            {
                string key = (raw ?? string.Empty).Trim();
                if (key.Length > 0 && known.Contains(key)) _detailColumns.Add(key);
            }
        }
    }

    private List<string> OrderedDetailColumns()
    {
        var list = new List<string>();
        foreach (var def in DetailColumnDefs)
        {
            if (def.Key == "name" || _detailColumns.Contains(def.Key)) list.Add(def.Key);
        }
        return list;
    }

    private void RebuildColumns(bool preserveWidths)
    {
        var oldWidths = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (preserveWidths)
        {
            foreach (var pair in _columnByKey)
            {
                if (!double.IsNaN(pair.Value.Width) && pair.Value.Width > 24) oldWidths[pair.Key] = pair.Value.Width;
            }
        }

        EntryGridView.Columns.Clear();
        _columnByKey.Clear();
        var nameTemplate = (DataTemplate)FindResource("EntryNameCellTemplate");
        foreach (var def in DetailColumnDefs)
        {
            if (def.Key != "name" && !_detailColumns.Contains(def.Key)) continue;
            double width = oldWidths.TryGetValue(def.Key, out double savedWidth) ? savedWidth : def.Width;
            var column = new GridViewColumn { Header = def.Header, Width = width };
            if (def.Key == "name") column.CellTemplate = nameTemplate;
            else column.DisplayMemberBinding = new Binding(def.Binding);
            EntryGridView.Columns.Add(column);
            _columnByKey[def.Key] = column;
        }
        UpdateHeaderLabels();
    }

    private void OnEntryListPreviewRightClick(object sender, MouseButtonEventArgs e)
    {
        GridViewColumnHeader? header = FindVisualAncestor<GridViewColumnHeader>(e.OriginalSource as DependencyObject);
        if (header == null) return;

        var menu = new ContextMenu { PlacementTarget = header, Placement = PlacementMode.MousePoint };
        foreach (var def in DetailColumnDefs)
        {
            var item = new MenuItem
            {
                Header = def.Header,
                IsCheckable = true,
                IsChecked = def.Key == "name" || _detailColumns.Contains(def.Key),
                IsEnabled = def.Key != "name",
                Tag = def.Key,
            };
            if (def.Key != "name") item.Click += OnDetailColumnToggleClick;
            menu.Items.Add(item);
        }
        menu.Items.Add(new Separator());
        var reset = new MenuItem { Header = "恢复默认列" };
        reset.Click += OnDetailColumnResetClick;
        menu.Items.Add(reset);

        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnDetailColumnToggleClick(object sender, RoutedEventArgs e)
    {
        if (sender is not MenuItem item || item.Tag is not string key || key == "name") return;
        if (item.IsChecked) _detailColumns.Add(key);
        else _detailColumns.Remove(key);
        _detailColumns.Add("name");
        RebuildColumns(preserveWidths: true);
        PersistDetailColumns();
    }

    private void OnDetailColumnResetClick(object sender, RoutedEventArgs e)
    {
        _detailColumns.Clear();
        _detailColumns.Add("name");
        foreach (string key in AppSettings.DefaultDetailColumns) _detailColumns.Add(key);
        RebuildColumns(preserveWidths: false);
        PersistDetailColumns();
    }

    private void PersistDetailColumns()
    {
        _settings.DetailColumns = OrderedDetailColumns();
        try { SettingsStore.Save(_settings); } catch { /* 配置写入失败不影响当前显示 */ }
        StatusText.Text = "已更新详细信息显示列";
    }

    private static T? FindVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        DependencyObject? current = source;
        while (current != null)
        {
            if (current is T match) return match;
            current = current is Visual || current is System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(current)
                : LogicalTreeHelper.GetParent(current);
        }
        return null;
    }

    // ================================================================ 视图

    private static bool IsKnownViewMode(string? mode)
    {
        if (string.IsNullOrEmpty(mode)) return false;
        foreach (var (key, _) in ViewModeDefs)
        {
            if (key == mode) return true;
        }
        return false;
    }

    private static string ViewModeLabel(string mode)
    {
        foreach (var (key, label) in ViewModeDefs)
        {
            if (key == mode) return label;
        }
        return "详细信息";
    }

    private void ApplyViewMode()
    {
        if (!IsKnownViewMode(_viewMode)) _viewMode = "details";
        bool has = HasArchive && !_localMode;
        bool local = _localMode;

        EmptyPanel.Visibility = has || local ? Visibility.Collapsed : Visibility.Visible;
        ArchiveBar.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        NavBar.Visibility = has ? Visibility.Visible : Visibility.Collapsed;
        LocalNavBar.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        LocalList.Visibility = local ? Visibility.Visible : Visibility.Collapsed;
        LocalToggleButton.Content = local ? "压缩包" : "本地文件";
        ExtractToButton.IsEnabled = has;
        TestButton.IsEnabled = has;
        FilterBox.IsEnabled = has;
        ViewButton.IsEnabled = has;

        if (has) UpdateNavigationUI();
        else if (!local)
        {
            BreadcrumbPanel.Children.Clear();
            UpdateStatusText();
        }

        EntryList.Visibility = has && _viewMode == "details" ? Visibility.Visible : Visibility.Collapsed;
        EntryListMode.Visibility = has && _viewMode == "list" ? Visibility.Visible : Visibility.Collapsed;
        EntryContent.Visibility = has && _viewMode == "content" ? Visibility.Visible : Visibility.Collapsed;
        bool isIconView = has && _viewMode != "details" && _viewMode != "list" && _viewMode != "content";
        EntryIcons.Visibility = isIconView ? Visibility.Visible : Visibility.Collapsed;

        EntryListMode.ItemTemplate = (DataTemplate)FindResource("EntryListTemplate");
        EntryContent.ItemTemplate = (DataTemplate)FindResource("EntryContentTemplate");

        if (isIconView)
        {
            string templateKey = _viewMode switch
            {
                "xlarge" => "EntryExtraLargeTemplate",
                "large" => "EntryLargeTemplate",
                "medium" => "EntryMediumTemplate",
                "small" => "EntrySmallTemplate",
                _ => "EntryTileTemplate",
            };
            EntryIcons.ItemTemplate = (DataTemplate)FindResource(templateKey);
        }

        ViewButton.Content = "查看：" + ViewModeLabel(_viewMode) + " ▾";
    }

    private void SetViewMode(string mode)
    {
        if (!IsKnownViewMode(mode)) return;
        if (mode == _viewMode)
        {
            ApplyViewMode();
            return;
        }
        _viewMode = mode;
        _settings.ViewMode = mode;
        try { SettingsStore.Save(_settings); } catch { /* 写入失败不影响本次会话切换视图 */ }
        ApplyViewMode();
    }

    private void OnViewMenuClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem item && item.Tag is string mode) SetViewMode(mode);
    }

    private void OnViewButtonClick(object sender, RoutedEventArgs e)
    {
        var menu = new ContextMenu { PlacementTarget = ViewButton, Placement = PlacementMode.Top };
        foreach (var (key, label) in ViewModeDefs)
        {
            var item = new MenuItem
            {
                Header = label,
                IsCheckable = true,
                IsChecked = key == _viewMode,
                Tag = key,
            };
            item.Click += OnViewMenuClick;
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }

    // ================================================================ 状态栏

    private void UpdateStatusText()
    {
        if (_localMode)
        {
            int selCount = LocalList.SelectedItems.Count;
            StatusText.Text = _localPath + "    （" + _localRows.Count + " 项" +
                              (selCount > 0 ? "，已选 " + selCount + " 项" : string.Empty) + "）";
            return;
        }
        if (!HasArchive || _currentFolder == null || _listing == null || _archivePath == null)
        {
            if (StatusText.Text != "设置已保存并生效" && StatusText.Text != "已更新详细信息显示列") StatusText.Text = "就绪";
            return;
        }

        string subPath = _currentFolder.IsRoot ? string.Empty : "\\" + _currentFolder.Path;
        var sb = new StringBuilder();
        sb.Append(_archivePath).Append(subPath).Append("    ");
        sb.Append("当前文件夹 ").Append(_folderRows.Count).Append(" 项");
        if (_filterText.Length > 0) sb.Append("，筛选出 ").Append(_rows.Count).Append(" 项");
        sb.Append(" · 共 ").Append(_listing.Entries.Count).Append(" 个条目");

        List<EntryRow> selected = SelectedRows();
        if (selected.Count > 0)
        {
            ulong bytes = 0;
            foreach (EntryRow row in selected)
            {
                if (!row.Entry.IsDirectory) bytes += row.Entry.Size;
            }
            sb.Append(" · 已选 ").Append(selected.Count).Append(" 项");
            if (bytes > 0) sb.Append("（").Append(Formatting.Size(bytes)).Append("）");
        }
        StatusText.Text = sb.ToString();
    }

    // ================================================================ 解压动作

    private static string ExtractStem(string archivePath) => SmartExtractPlanner.ExtractStem(archivePath);

    /// <summary>压缩包已加密但手里没有密码时，解压前先弹密码框；用户取消返回 false。</summary>
    private bool TryResolvePassword(string? candidate, out string? password)
    {
        password = candidate;
        if (!string.IsNullOrEmpty(password)) return true;
        if (_listing?.Info.IsEncrypted == true)
        {
            password = PasswordDialog.Ask(this, Path.GetFileName(_archivePath!), "这个压缩包已加密，请输入解压密码。");
            return password != null;
        }
        return true;
    }

    /// <summary>P1-13：解压前做磁盘剩余空间预检；不足时让用户确认是否继续。</summary>
    private bool ConfirmDiskSpace(ulong requiredBytes, string destination)
    {
        if (requiredBytes == 0) return true;
        try
        {
            if (ExtractSafetyGuard.CheckDiskSpace(requiredBytes, destination, out string? problem)) return true;
            DialogHost.ShowMessage(this, problem!, MessageBoxButton.OK, MessageBoxImage.Warning);
            return false;
        }
        catch
        {
            return true;   // 读不到磁盘信息时不在这里拦，引擎层护栏会继续兜底
        }
    }

    /// <summary>「逐项询问」覆盖策略改用公用 ConflictPromptService（见 Services/ConflictPromptService.cs）。</summary>

    private async Task ShowExtractDialogAsync(bool deleteSource)
    {
        if (!HasArchive) return;
        string archive = _archivePath!;
        List<EntryRow> selected = SelectedRows();
        bool selectionOnly = selected.Count > 0;
        IReadOnlyList<int>? indices = selectionOnly ? selected.Select(r => r.Entry.Index).ToList() : null;

        int fileCount;
        ulong totalBytes;
        if (selectionOnly)
        {
            fileCount = selected.Count(r => !r.Entry.IsDirectory);
            totalBytes = 0;
            foreach (EntryRow r in selected) { if (!r.Entry.IsDirectory) totalBytes += r.Entry.Size; }
        }
        else
        {
            fileCount = _listing!.Entries.Count(e => !e.IsDirectory);
            totalBytes = _listing.Info.TotalSize;
        }

        string dir = Path.GetDirectoryName(archive) ?? string.Empty;
        string suggested = Path.Combine(dir, ExtractStem(archive));
        var dlg = new ExtractDialog(Path.GetFileName(archive), suggested, fileCount, totalBytes, _settings, selectionOnly) { Owner = this };
        if (dlg.ShowDialog() != true) return;

        if (!TryResolvePassword(dlg.Password ?? _password, out string? pwd)) return;
        if (!ConfirmDiskSpace(totalBytes, dlg.DestinationDirectory)) return;

        Func<ConflictPrompt, ConflictDecision>? resolver = dlg.Overwrite == OverwritePolicy.Ask
            ? ConflictPromptService.Create(this)
            : null;
        var request = new ExtractRequest(archive, indices, dlg.DestinationDirectory, pwd,
            dlg.Overwrite, dlg.KeepStructure, true,
            selectionOnly ? selected.Count : _listing!.Entries.Count, resolver);
        await RunExtractAsync(request, dlg.DestinationDirectory, deleteSource, dlg.OpenFolderAfter);
    }

    private Task RunExtractAsync(ExtractRequest request, string destination, bool deleteSource, bool openFolderAfter)
    {
        // 进度框是模态窗口，必须在 UI 线程调用；阻塞期间由 DispatcherTimer 驱动界面刷新
        OperationState state = _coordinator.RunExtract(request, destination, deleteSource, openFolderAfter);
        switch (state)
        {
            case OperationState.Completed: StatusText.Text = "解压完成：" + destination; break;
            case OperationState.CompletedWithErrors: StatusText.Text = "解压完成但有错误：" + destination; break;
            case OperationState.Cancelled: StatusText.Text = "已取消解压"; break;
            case OperationState.Failed: StatusText.Text = "解压失败"; break;
        }
        RefreshLocalViewIfNeeded();
        return Task.CompletedTask;
    }

    // ================================================================ 压缩动作

    private void RunCompressDialog(AdvancedCompressDialog dlg)
    {
        var request = new CreateRequest(dlg.OutputPath, dlg.Format, dlg.Level, dlg.Password,
            dlg.EncryptNames, dlg.Items, dlg.Items.Count);
        CompressRunResult result = _coordinator.RunCompress(request, dlg.VolumeBytes, Array.Empty<string>(), false,
            dlg.ShowHashResult ? dlg.HashAlgorithm : null);
        if (result.State == OperationState.Completed)
        {
            string mainPath = result.OutputFiles.Count > 0 ? result.OutputFiles[0] : dlg.OutputPath;
            StatusText.Text = dlg.VolumeBytes > 0
                ? "已生成分卷压缩包：" + mainPath + " …"
                : "已生成压缩包：" + mainPath;
            if (dlg.ShowHashResult && result.Hashes.Count > 0)
            {
                var hashDialog = new HashResultDialog(result.Hashes);
                DialogHost.Prepare(hashDialog, this);
                hashDialog.ShowDialog();
            }
        }
        RefreshLocalViewIfNeeded();
    }

    /// <summary>操作完成时若正停留在「本地浏览」模式，立即重新读取当前目录，让新生成的压缩包/解压结果立刻出现。</summary>
    private void RefreshLocalViewIfNeeded()
    {
        if (_localMode && Directory.Exists(_localPath)) LoadLocalDirectory(_localPath);
    }

    // ================================================================ 本地文件浏览

    private sealed class LocalRow
    {
        private ImageSource? _icon;
        public string Name { get; init; } = string.Empty;
        public string FullPath { get; init; } = string.Empty;
        public bool IsDirectory { get; init; }
        public long Size { get; init; }
        public string SizeText { get; init; } = string.Empty;
        public string TypeText { get; init; } = string.Empty;
        public string ModifiedText { get; init; } = string.Empty;
        public bool IsArchive { get; init; }
        public ImageSource? Icon => _icon ??= ShellIconService.Get(IsDirectory, FullPath, 32);

        public static LocalRow ForDirectory(DirectoryInfo d)
        {
            DateTime? time = null;
            try { time = d.LastWriteTime; } catch { }
            return new LocalRow
            {
                Name = d.Name,
                FullPath = d.FullName,
                IsDirectory = true,
                TypeText = "文件夹",
                ModifiedText = Formatting.Time(time),
            };
        }

        public static LocalRow ForFile(FileInfo f)
        {
            long length = 0;
            DateTime? time = null;
            string ext = string.Empty;
            try { length = f.Length; time = f.LastWriteTime; ext = f.Extension; } catch { }
            return new LocalRow
            {
                Name = f.Name,
                FullPath = f.FullName,
                IsDirectory = false,
                Size = length,
                SizeText = Formatting.Size((ulong)Math.Max(0, length)),
                TypeText = string.IsNullOrEmpty(ext) ? "文件" : ext.TrimStart('.').ToUpperInvariant() + " 文件",
                ModifiedText = Formatting.Time(time),
                IsArchive = FormatCatalog.IsArchiveExtension(f.Name),
            };
        }
    }

    private static string DefaultLocalPath()
    {
        foreach (string candidate in new[] { "D:\\", "E:\\" })
        {
            if (Directory.Exists(candidate)) return candidate;
        }
        return Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    }

    private void OnLocalToggleClick(object sender, RoutedEventArgs e)
    {
        if (_localMode)
        {
            ExitLocalMode();
            return;
        }
        EnterLocalMode(_localPath.Length > 0 && Directory.Exists(_localPath) ? _localPath : DefaultLocalPath());
    }

    private void EnterLocalMode(string path)
    {
        _localMode = true;
        _localBackStack.Clear();
        _localPath = string.Empty;
        LoadLocalDirectory(path);
        ApplyViewMode();
    }

    private void ExitLocalMode()
    {
        if (!_localMode) return;
        _localMode = false;
        ApplyViewMode();
    }

    private void LoadLocalDirectory(string path, bool rememberCurrent = false)
    {
        try
        {
            string full = (path ?? string.Empty).Trim().Trim('"');
            if (full.Length == 0) return;
            try { full = Path.GetFullPath(full); } catch { }
            if (!Directory.Exists(full))
            {
                string? root = Path.GetPathRoot(full);
                if (string.IsNullOrEmpty(root) || !Directory.Exists(root))
                {
                    DialogHost.ShowMessage(this, "找不到文件夹：" + path, MessageBoxButton.OK, MessageBoxImage.Warning);
                    return;
                }
                full = root;
            }
            if (rememberCurrent && _localPath.Length > 0 && !string.Equals(_localPath, full, StringComparison.OrdinalIgnoreCase))
                _localBackStack.Add(_localPath);
            _localPath = full;

            var rows = new List<LocalRow>();
            var di = new DirectoryInfo(full);
            try { foreach (DirectoryInfo d in di.EnumerateDirectories()) rows.Add(LocalRow.ForDirectory(d)); } catch { }
            try { foreach (FileInfo f in di.EnumerateFiles()) rows.Add(LocalRow.ForFile(f)); } catch { }
            _localRows = rows.OrderBy(r => r.IsDirectory ? 0 : 1)
                             .ThenBy(r => r.Name, StringComparer.CurrentCultureIgnoreCase)
                             .ToList();
            LocalList.ItemsSource = _localRows;
            LocalPathBox.Text = _localPath;
            string? parent = Path.GetDirectoryName(_localPath.TrimEnd(Path.DirectorySeparatorChar));
            LocalUpButton.IsEnabled = !string.IsNullOrEmpty(parent);
            UpdateStatusText();
        }
        catch (Exception ex)
        {
            DialogHost.ShowMessage(this, "无法读取文件夹：" + ex.Message, MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void LocalGoUp()
    {
        string trimmed = _localPath.TrimEnd(Path.DirectorySeparatorChar);
        string? parent = Path.GetDirectoryName(trimmed);
        if (!string.IsNullOrEmpty(parent)) LoadLocalDirectory(parent, true);
    }

    private void LocalGoBack()
    {
        while (_localBackStack.Count > 0)
        {
            string target = _localBackStack[^1];
            _localBackStack.RemoveAt(_localBackStack.Count - 1);
            if (Directory.Exists(target))
            {
                LoadLocalDirectory(target);
                return;
            }
        }
        LocalGoUp();
    }

    private void OnLocalUpClick(object sender, RoutedEventArgs e) => LocalGoUp();

    private void OnLocalRefreshClick(object sender, RoutedEventArgs e) => LoadLocalDirectory(_localPath);

    private void OnLocalPathKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            LoadLocalDirectory(LocalPathBox.Text, rememberCurrent: true);
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            LocalPathBox.Text = _localPath;
            e.Handled = true;
        }
    }

    private List<LocalRow> SelectedLocalRows()
    {
        return LocalList.SelectedItems.Cast<LocalRow>().ToList();
    }

    private void OnLocalSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!IsLoaded || !_localMode) return;
        UpdateStatusText();
    }

    private void OnLocalPreviewRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        var item = FindVisualAncestor<ListViewItem>(e.OriginalSource as DependencyObject);
        if (item?.DataContext is not LocalRow row) return;
        if (!LocalList.SelectedItems.Contains(row))
        {
            LocalList.SelectedItems.Clear();
            LocalList.SelectedItems.Add(row);
        }
    }

    private void OnLocalDoubleClick(object sender, MouseButtonEventArgs e)
    {
        var row = FindVisualAncestor<ListViewItem>(e.OriginalSource as DependencyObject)?.DataContext as LocalRow;
        if (row == null) return;
        e.Handled = true;
        ActivateLocalRow(row);
    }

    private void ActivateLocalRow(LocalRow row)
    {
        if (row.IsDirectory)
        {
            LoadLocalDirectory(row.FullPath, rememberCurrent: true);
            return;
        }
        if (row.IsArchive)
        {
            ExitLocalMode();
            _ = OpenArchiveAsync(row.FullPath);
            return;
        }
        OpenLocalFile(row.FullPath);
    }

    private void OnLocalMenuOpened(object sender, RoutedEventArgs e)
    {
        if (sender is not ContextMenu menu) return;
        List<LocalRow> selected = SelectedLocalRows();
        bool canOpenArchive = selected.Count == 1 && selected[0].IsArchive;
        foreach (MenuItem item in menu.Items.OfType<MenuItem>())
        {
            if (item.Tag as string == "openArchive") item.IsEnabled = canOpenArchive;
        }
    }

    private void OnLocalCtxOpenClick(object sender, RoutedEventArgs e)
    {
        List<LocalRow> selected = SelectedLocalRows();
        if (selected.Count > 0) ActivateLocalRow(selected[0]);
    }

    private void OnLocalCtxOpenArchiveClick(object sender, RoutedEventArgs e)
    {
        List<LocalRow> selected = SelectedLocalRows();
        if (selected.Count != 1 || !selected[0].IsArchive) return;
        string path = selected[0].FullPath;
        ExitLocalMode();
        _ = OpenArchiveAsync(path);
    }

    private void OnLocalCtxCompressClick(object sender, RoutedEventArgs e)
    {
        List<LocalRow> selected = SelectedLocalRows();
        if (selected.Count == 0) return;
        ShowNewCompressDialog(selected.Select(r => r.FullPath).ToList());
    }

    private void OnLocalCtxCopyPathClick(object sender, RoutedEventArgs e)
    {
        List<LocalRow> selected = SelectedLocalRows();
        if (selected.Count == 0) return;
        TrySetClipboard(string.Join(Environment.NewLine, selected.Select(r => r.FullPath)), "已复制 " + selected.Count + " 个路径");
    }

    private void OnLocalCtxRevealClick(object sender, RoutedEventArgs e)
    {
        List<LocalRow> selected = SelectedLocalRows();
        if (selected.Count == 0) return;
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", "/select,\"" + selected[0].FullPath + "\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            StatusText.Text = "无法打开资源管理器：" + ex.Message;
        }
    }

    // ================================================================ 拖拽

    private void OnDragOver(object sender, DragEventArgs e)
    {
        e.Effects = e.Data.GetDataPresent(DataFormats.FileDrop) ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
    }

    private async void OnDrop(object sender, DragEventArgs e)
    {
        if (!e.Data.GetDataPresent(DataFormats.FileDrop)) return;
        if (e.Data.GetData(DataFormats.FileDrop) is not string[] raw || raw.Length == 0) return;

        var archives = new List<string>();
        var ordinary = new List<string>();
        foreach (string item in raw)
        {
            if (string.IsNullOrWhiteSpace(item)) continue;
            if (File.Exists(item))
            {
                if (FormatCatalog.IsArchiveExtension(item)) archives.Add(item);
                else ordinary.Add(item);
            }
            else if (Directory.Exists(item))
            {
                ordinary.Add(item);
            }
        }

        if (archives.Count > 0)
        {
            await OpenArchiveAsync(archives[0]);
            int ignored = archives.Count - 1 + ordinary.Count;
            if (ignored > 0)
            {
                StatusText.Text = "已打开 " + Path.GetFileName(archives[0]) + "；其余 " + ignored + " 项已忽略（简压一次只能打开一个压缩包）";
            }
            return;
        }

        if (ordinary.Count > 0)
        {
            MessageBoxResult answer = DialogHost.Ask(this, "要压缩拖进来的 " + ordinary.Count + " 项吗？",
                MessageBoxButton.YesNo, MessageBoxImage.Question);
            if (answer == MessageBoxResult.Yes) ShowNewCompressDialog(ordinary);
            return;
        }

        StatusText.Text = "没有可打开或压缩的项目";
    }
}