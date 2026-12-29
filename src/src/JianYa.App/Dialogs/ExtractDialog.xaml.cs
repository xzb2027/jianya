using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using JianYa.Core.Engine;
using JianYa.Core.Settings;
using Microsoft.Win32;

namespace JianYa.App.Dialogs;

/// <summary>
/// 解压选项对话框：默认同名文件夹、冲突自动重命名、保留目录结构开、完成后打开文件夹关。
/// 同名文件策略以单个下拉框呈现，保持全部原有选项同时压缩窗口高度。
/// </summary>
public partial class ExtractDialog : Window
{
    public ExtractDialog(string archiveName, string suggestedDirectory, int fileCount, ulong totalBytes, AppSettings settings,
        bool selectionOnly = false)
    {
        InitializeComponent();
        TitleText.Text = selectionOnly ? "解压选中项 · " + archiveName : "解压 " + archiveName;
        InfoText.Text = (selectionOnly ? "已选 " : string.Empty) +
                        fileCount.ToString(System.Globalization.CultureInfo.InvariantCulture) +
                        " 个文件，解压后约 " + Formatting.Size(totalBytes);
        DestinationBox.Text = suggestedDirectory ?? string.Empty;

        // 配置值异常时回退自动重命名，避免下拉框空白或非法枚举进入解压流程
        Overwrite = Enum.IsDefined(typeof(OverwritePolicy), settings.OverwritePolicy)
            ? (OverwritePolicy)settings.OverwritePolicy
            : OverwritePolicy.Rename;
        OverwriteCombo.SelectedIndex = Overwrite switch
        {
            OverwritePolicy.Skip => 1,
            OverwritePolicy.Overwrite => 2,
            OverwritePolicy.Newer => 3,
            OverwritePolicy.Ask => 4,
            _ => 0,
        };
        KeepStructureBox.IsChecked = settings.KeepDirectoryStructure;
        OpenFolderBox.IsChecked = settings.OpenFolderAfterExtract;

        Loaded += (_, _) =>
        {
            DestinationBox.Focus();
            DestinationBox.SelectAll();
        };
    }

    public string DestinationDirectory { get; private set; } = string.Empty;
    public OverwritePolicy Overwrite { get; private set; } = OverwritePolicy.Rename;
    public bool KeepStructure => KeepStructureBox.IsChecked == true;
    public bool OpenFolderAfter => OpenFolderBox.IsChecked == true;
    public string? Password => string.IsNullOrEmpty(PasswordInput.Password) ? null : PasswordInput.Password;

    private void OnBrowseClick(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog { Title = "选择解压目标文件夹", Multiselect = false };
        string current = DestinationBox.Text.Trim();
        if (Directory.Exists(current)) dlg.InitialDirectory = current;
        if (dlg.ShowDialog(this) == true && !string.IsNullOrEmpty(dlg.FolderName))
        {
            DestinationBox.Text = dlg.FolderName;
            ValidationText.Text = string.Empty;
        }
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        string dest = DestinationBox.Text.Trim();
        if (string.IsNullOrWhiteSpace(dest))
        {
            ValidationText.Text = "请填写目标文件夹。";
            DestinationBox.Focus();
            return;
        }
        try { dest = Path.GetFullPath(dest); }
        catch (Exception)
        {
            ValidationText.Text = "目标文件夹路径无效。";
            DestinationBox.Focus();
            return;
        }
        if (File.Exists(dest))
        {
            ValidationText.Text = "目标路径是一个已存在的文件，请换一个文件夹。";
            DestinationBox.Focus();
            return;
        }
        DestinationDirectory = dest;

        // 从下拉项 Tag 读取策略；缺失或无法解析时保守回退为自动重命名
        string? tag = (OverwriteCombo.SelectedItem as ComboBoxItem)?.Tag as string;
        Overwrite = Enum.TryParse<OverwritePolicy>(tag, ignoreCase: false, out var policy) &&
                    Enum.IsDefined(typeof(OverwritePolicy), policy)
            ? policy
            : OverwritePolicy.Rename;
        DialogResult = true;
    }
}