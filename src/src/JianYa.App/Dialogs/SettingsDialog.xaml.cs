using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using JianYa.Core.Services;
using JianYa.Core.Settings;
using JyContextMenu = JianYa.Core.Services.ContextMenuService;

namespace JianYa.App.Dialogs;

/// <summary>
/// 设置模态对话框（R3 方案 A：左分类 / 右内容 / 底部按钮；无「关于」页）。
/// R6：点「保存」才生效并落盘；取消不保存；「恢复默认」只改界面，仍需点保存。
/// </summary>
public partial class SettingsDialog : Window
{
    private readonly AppSettings _edit;
    private readonly List<(string Id, CheckBox Box)> _contextBoxes = new();
    private readonly List<(string Ext, CheckBox Box)> _assocBoxes = new();

    public SettingsDialog(AppSettings current)
    {
        InitializeComponent();
        _edit = current.Clone();
        SettingsPathText.Text = SettingsStore.SettingsPath +
            (SettingsStore.IsUsingUserConfig ? Environment.NewLine + "（程序目录不可写，自动改用当前用户配置）" : string.Empty);

        BuildStaticCombos();
        ThemeList.ItemsSource = JianYa.App.Services.ThemeManager.GetThemeCards();
        BuildContextBoxes();
        BuildAssociationBoxes();
        AssocStatusText.Text = "点「全选并应用」一次登记全部 " + FormatCatalog.Formats.Count + " 种格式；也可逐项勾选后点右下角保存。";
        LoadFrom(_edit);

        Loaded += (_, _) => CategoryList.Focus();
    }

    /// <summary>保存后的最新设置（未点保存时等于传入设置的副本）。</summary>
    public AppSettings Result => _edit;

    private void BuildStaticCombos()
    {
        LevelBox.Items.Clear();
        for (int level = 0; level <= 9; level++)
        {
            LevelBox.Items.Add(new ComboBoxItem { Content = level + " · " + Formatting.LevelName(level), Tag = level.ToString() });
        }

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
    }

    private void BuildContextBoxes()
    {
        foreach (var (id, label) in JyContextMenu.Items)
        {
            var box = new CheckBox { Content = label, Margin = new Thickness(0, 0, 0, 8) };
            _contextBoxes.Add((id, box));
            ContextItemsPanel.Children.Add(box);
        }
    }

    private void BuildAssociationBoxes()
    {
        foreach (var format in FormatCatalog.Formats)
        {
            var box = new CheckBox
            {
                Content = "." + format.Extension,
                Margin = new Thickness(0, 0, 22, 10),
                MinWidth = 82,
            };
            _assocBoxes.Add((format.Extension, box));
            AssocPanel.Children.Add(box);
        }
    }

    private void LoadFrom(AppSettings s)
    {
        SelectThemeCard(JianYa.App.Services.ThemeManager.NormalizeMode(s.Theme));
        SelectTag(DefaultFormatBox, s.DefaultFormat);
        SelectTag(LevelBox, s.DefaultCompressionLevel.ToString());
        SelectTag(VolumeBox, s.DefaultVolumeBytes.ToString());
        SelectTag(OverwriteBox, s.OverwritePolicy.ToString());

        KeepStructureCheck.IsChecked = s.KeepDirectoryStructure;
        OpenFolderCheck.IsChecked = s.OpenFolderAfterExtract;
        CompletionTipCheck.IsChecked = s.ShowCompletionTip;

        EncryptNamesCheck.IsChecked = s.EncryptNames;

        HideMenuCheck.IsChecked = s.HideContextMenu;
        CascadeCheck.IsChecked = s.CascadeContextMenu;
        var enabled = new HashSet<string>(s.EnabledContextItems);
        foreach (var (id, box) in _contextBoxes) box.IsChecked = enabled.Contains(id);

        var assoc = new HashSet<string>(s.AssociatedExtensions, StringComparer.OrdinalIgnoreCase);
        foreach (var (ext, box) in _assocBoxes) box.IsChecked = assoc.Contains(ext);
    }

    private void ReadTo(AppSettings s)
    {
        s.Theme = (ThemeList.SelectedItem as JianYa.App.Services.ThemeCardItem)?.Key ?? "system";
        s.DefaultFormat = SelectedTag(DefaultFormatBox) ?? "7z";
        s.DefaultCompressionLevel = ParseInt(SelectedTag(LevelBox), 5);
        s.DefaultVolumeBytes = ParseLong(SelectedTag(VolumeBox), 0);
        s.OverwritePolicy = ParseInt(SelectedTag(OverwriteBox), 2);

        s.KeepDirectoryStructure = KeepStructureCheck.IsChecked == true;
        s.OpenFolderAfterExtract = OpenFolderCheck.IsChecked == true;
        s.ShowCompletionTip = CompletionTipCheck.IsChecked == true;

        s.EncryptNames = EncryptNamesCheck.IsChecked == true;

        s.HideContextMenu = HideMenuCheck.IsChecked == true;
        s.CascadeContextMenu = CascadeCheck.IsChecked == true;
        s.EnabledContextItems = new List<string>();
        foreach (var (id, box) in _contextBoxes)
        {
            if (box.IsChecked == true) s.EnabledContextItems.Add(id);
        }

        s.AssociatedExtensions = new List<string>();
        foreach (var (ext, box) in _assocBoxes)
        {
            if (box.IsChecked == true) s.AssociatedExtensions.Add(ext);
        }
    }

    private void SelectThemeCard(string key)
    {
        foreach (var item in ThemeList.Items)
        {
            if (item is JianYa.App.Services.ThemeCardItem card &&
                string.Equals(card.Key, key, StringComparison.OrdinalIgnoreCase))
            {
                ThemeList.SelectedItem = card;
                ThemeList.ScrollIntoView(card);
                return;
            }
        }
        if (ThemeList.Items.Count > 0) ThemeList.SelectedIndex = 0;
    }

    private static void SelectTag(ComboBox box, string? tag)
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

    private static string? SelectedTag(ComboBox box) => (box.SelectedItem as ComboBoxItem)?.Tag as string;

    private static int ParseInt(string? text, int fallback) => int.TryParse(text, out int v) ? v : fallback;

    private static long ParseLong(string? text, long fallback) => long.TryParse(text, out long v) ? v : fallback;

    private void OnCategoryChanged(object sender, SelectionChangedEventArgs e)
    {
        // InitializeComponent 期间 SelectionChanged 可能先于面板字段赋值触发
        if (PanelGeneral == null) return;
        int index = CategoryList.SelectedIndex;
        PanelGeneral.Visibility = index == 0 ? Visibility.Visible : Visibility.Collapsed;
        PanelExtract.Visibility = index == 1 ? Visibility.Visible : Visibility.Collapsed;
        PanelCompress.Visibility = index == 2 ? Visibility.Visible : Visibility.Collapsed;
        PanelContext.Visibility = index == 3 ? Visibility.Visible : Visibility.Collapsed;
        PanelAssociations.Visibility = index == 4 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnRestoreDefaultsClick(object sender, RoutedEventArgs e)
    {
        LoadFrom(new AppSettings());
    }

    private static string ExecutablePath()
    {
        return Environment.ProcessPath ?? System.Reflection.Assembly.GetExecutingAssembly().Location;
    }

    /// <summary>文件关联页「全选并应用」：勾选全部格式、保存设置并立即写入系统关联。</summary>
    private void OnSelectAllAssocClick(object sender, RoutedEventArgs e)
    {
        foreach (var (_, box) in _assocBoxes) box.IsChecked = true;
        ReadTo(_edit);
        try
        {
            SettingsStore.Save(_edit);
        }
        catch (Exception ex)
        {
            AssocStatusText.Text = "保存设置失败：" + ex.Message;
            return;
        }

        try
        {
            FileAssociationService.Apply(_edit, ExecutablePath());
        }
        catch (Exception ex)
        {
            AssocStatusText.Text = "应用关联失败：" + ex.Message;
            return;
        }

        IReadOnlyList<string> blocked = FileAssociationService.LastUserChoiceBlocked;
        AssocStatusText.Text = blocked.Count == 0
            ? "已全选 " + _assocBoxes.Count + " 种格式并登记到系统（设置已保存）。"
            : "已全选并登记；以下扩展名的默认程序被 Windows 锁定，请点「打开系统默认应用设置」把它们改为「简压」：" +
              string.Join(" ", blocked.Select(x => "." + x));
    }

    private void OnOpenDefaultAppsClick(object sender, RoutedEventArgs e)
    {
        FileAssociationService.OpenDefaultAppsSettings();
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        ReadTo(_edit);
        try
        {
            SettingsStore.Save(_edit);
        }
        catch (Exception ex)
        {
            Services.DialogHost.ShowMessage(this, "保存设置失败：" + ex.Message, MessageBoxButton.OK, MessageBoxImage.Error);
            return;
        }

        string exe = ExecutablePath();
        try { JyContextMenu.Apply(_edit, exe); } catch { /* 注册表被策略限制时不阻断保存 */ }
        try { FileAssociationService.Apply(_edit, exe); } catch { }

        try
        {
            IReadOnlyList<string> blocked = FileAssociationService.LastUserChoiceBlocked;
            if (blocked.Count > 0)
            {
                Services.DialogHost.ShowMessage(this,
                    "设置已保存。以下扩展名被 Windows「默认应用」锁定，资源管理器可能仍显示旧图标或旧关联：" +
                    Environment.NewLine + string.Join("、", blocked.Select(x => "." + x)) + Environment.NewLine + Environment.NewLine +
                    "Windows 不允许程序直接修改默认应用。请点「确定」打开系统「默认应用」设置，把对应扩展名改为「简压」；" +
                    "之后也可随时在设置 → 文件关联里点「打开系统默认应用设置」。",
                    MessageBoxButton.OK, MessageBoxImage.Information);
                FileAssociationService.OpenDefaultAppsSettings();
            }
        }
        catch { }

        DialogResult = true;
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        DialogResult = false;
    }
}