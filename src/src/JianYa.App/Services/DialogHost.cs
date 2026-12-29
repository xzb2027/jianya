using System.Windows;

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
    {
        if (owner != null && owner.IsVisible)
        {
            MessageBox.Show(owner, text, "简压", button, image);
        }
        else
        {
            MessageBox.Show(text, "简压", button, image);
        }
    }

    public static MessageBoxResult Ask(Window? owner, string text, MessageBoxButton button = MessageBoxButton.YesNo,
        MessageBoxImage image = MessageBoxImage.Question)
    {
        return owner != null && owner.IsVisible
            ? MessageBox.Show(owner, text, "简压", button, image)
            : MessageBox.Show(text, "简压", button, image);
    }
}