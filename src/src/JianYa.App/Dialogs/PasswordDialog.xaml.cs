using System.Windows;

namespace JianYa.App.Dialogs;

/// <summary>密码询问对话框。只能通过 <see cref="Ask"/> 使用，取消时返回 null。</summary>
public partial class PasswordDialog : Window
{
    private PasswordDialog(string archiveName, string message)
    {
        InitializeComponent();
        TitleText.Text = "需要密码：" + archiveName;
        MessageText.Text = message;

        Loaded += (_, _) => PasswordInput.Focus();
    }

    public string Password => PasswordInput.Password;

    /// <summary>弹出模态密码框；用户取消或关闭窗口返回 null。owner 为空时独立居中显示。</summary>
    public static string? Ask(Window? owner, string archiveName, string message)
    {
        var dlg = new PasswordDialog(archiveName, message);
        Services.DialogHost.Prepare(dlg, owner);
        return dlg.ShowDialog() == true ? dlg.Password : null;
    }

    private void OnOkClick(object sender, RoutedEventArgs e)
    {
        if (PasswordInput.Password.Length == 0)
        {
            ValidationText.Text = "请输入密码。";
            PasswordInput.Focus();
            return;
        }
        ValidationText.Text = string.Empty;
        DialogResult = true;
    }
}