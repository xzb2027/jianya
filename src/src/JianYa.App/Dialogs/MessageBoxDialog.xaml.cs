using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace JianYa.App.Dialogs;

/// <summary>
/// 主题化提示/询问框，替代系统原生 MessageBox：
/// 使用应用当前主题的 DynamicResource 画刷，深色主题下不会闪白；
/// 「跟随系统」时随 ThemeManager 的当前结果切换。支持 OK / OKCancel / YesNo / YesNoCancel。
/// </summary>
public partial class MessageBoxDialog : Window
{
    private readonly MessageBoxButton _button;
    private MessageBoxResult _result = MessageBoxResult.None;

    private MessageBoxDialog(string text, string title, MessageBoxButton button, MessageBoxImage image)
    {
        InitializeComponent();
        Title = string.IsNullOrWhiteSpace(title) ? "简压" : title;
        MessageText.Text = text ?? string.Empty;
        _button = button;
        ConfigureIcon(image);
        BuildButtons();
        Loaded += (_, _) => FocusDefaultButton();
    }

    /// <summary>弹出主题化对话框并返回用户选择；owner 为空或不可见时独立居中显示。</summary>
    public static MessageBoxResult Show(Window? owner, string text, string title,
        MessageBoxButton button = MessageBoxButton.OK, MessageBoxImage image = MessageBoxImage.None)
    {
        var dlg = new MessageBoxDialog(text, title, button, image);
        Services.DialogHost.Prepare(dlg, owner);
        dlg.ShowDialog();
        return dlg.Result;
    }

    private MessageBoxResult Result => _result != MessageBoxResult.None ? _result : DefaultCloseResult();

    private MessageBoxResult DefaultCloseResult()
    {
        switch (_button)
        {
            case MessageBoxButton.OK: return MessageBoxResult.OK;
            case MessageBoxButton.OKCancel: return MessageBoxResult.Cancel;
            case MessageBoxButton.YesNo: return MessageBoxResult.No;
            case MessageBoxButton.YesNoCancel: return MessageBoxResult.Cancel;
            default: return MessageBoxResult.None;
        }
    }

    private void ConfigureIcon(MessageBoxImage image)
    {
        string glyph;
        string brushKey;
        switch (image)
        {
            case MessageBoxImage.Error:
                glyph = "×";
                brushKey = "Brush.PassWeak";
                break;
            case MessageBoxImage.Warning:
                glyph = "!";
                brushKey = "Brush.PassMedium";
                break;
            case MessageBoxImage.Question:
                glyph = "?";
                brushKey = "Brush.Selected";
                break;
            case MessageBoxImage.Information:
                glyph = "i";
                brushKey = "Brush.Selected";
                break;
            default:
                IconBorder.Visibility = Visibility.Collapsed;
                return;
        }
        IconGlyph.Text = glyph;
        IconBorder.SetResourceReference(Border.BorderBrushProperty, brushKey);
        IconGlyph.SetResourceReference(TextBlock.ForegroundProperty, brushKey);
    }

    private void BuildButtons()
    {
        switch (_button)
        {
            case MessageBoxButton.OK:
                AddButton("确定", MessageBoxResult.OK, isDefault: true);
                break;
            case MessageBoxButton.OKCancel:
                AddButton("确定", MessageBoxResult.OK, isDefault: true);
                AddButton("取消", MessageBoxResult.Cancel, isDefault: false);
                break;
            case MessageBoxButton.YesNo:
                AddButton("是", MessageBoxResult.Yes, isDefault: true);
                AddButton("否", MessageBoxResult.No, isDefault: false);
                break;
            case MessageBoxButton.YesNoCancel:
                AddButton("是", MessageBoxResult.Yes, isDefault: true);
                AddButton("否", MessageBoxResult.No, isDefault: false);
                AddButton("取消", MessageBoxResult.Cancel, isDefault: false);
                break;
        }
    }

    private void AddButton(string content, MessageBoxResult result, bool isDefault)
    {
        var button = new Button
        {
            Content = content,
            Style = (Style)FindResource("DialogButtonStyle"),
            IsDefault = isDefault,
            Tag = result,
            MinWidth = 84,
        };
        button.Click += (_, _) =>
        {
            _result = result;
            DialogResult = true;
        };
        ButtonPanel.Children.Add(button);
    }

    private void FocusDefaultButton()
    {
        foreach (UIElement child in ButtonPanel.Children)
        {
            if (child is Button { IsDefault: true } button)
            {
                button.Focus();
                return;
            }
        }
    }

    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        _result = DefaultCloseResult();
        Close();
        e.Handled = true;
    }
}
