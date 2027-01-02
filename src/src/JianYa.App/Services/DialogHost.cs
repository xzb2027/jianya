using System;
using System.Windows;
using JianYa.App.Dialogs;

namespace JianYa.App.Services;

/// <summary>
/// 统一处理模态对话框的宿主：主界面已打开时以主界面为父窗口（保持居中于父窗口）；
/// 资源管理器右键命令不创建主界面，此时对话框独立居中、正常显示任务栏按钮。
/// </summary>
internal static class DialogHost
{
    public static void Prepare(Window dialog, Window? owner)
    {
        if (owner != null && owner.IsVisible)
        {
            dialog.Owner = owner;
            dialog.WindowStartupLocation = WindowStartupLocation.CenterOwner;
        }
        else
        {
            dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            dialog.ShowInTaskbar = true;
        }
    }

    public static void ShowMessage(Window? owner, string text, MessageBoxButton button = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None)
        => MessageBoxDialog.Show(owner, text, "简压", button, image);

    public static MessageBoxResult Ask(Window? owner, string text, MessageBoxButton button = MessageBoxButton.YesNo,
        MessageBoxImage image = MessageBoxImage.Question)
        => MessageBoxDialog.Show(owner, text, "简压", button, image);

    /// <summary>原生引擎的“无法打开”错误本身已带「无法打开：」前缀，避免再套一层「无法打开压缩包：」。</summary>
    public static string FormatOpenArchiveError(string message)
        => message.StartsWith("无法打开", StringComparison.Ordinal) ? message : "无法打开压缩包：" + message;
}
