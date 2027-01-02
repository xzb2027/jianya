using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Threading;
using JianYa.Core.Services;

namespace JianYa.App.Dialogs;

/// <summary>压缩完成后显示最终文件（分卷时逐卷）的哈希值，支持一键复制与文本选中复制。</summary>
public partial class HashResultDialog : Window
{
    private sealed class HashRow
    {
        public string FileName { get; init; } = string.Empty;
        public string HashHex { get; init; } = string.Empty;
    }

    private readonly IReadOnlyList<FileHashResult> _hashes;
    private readonly DispatcherTimer _statusTimer;

    public HashResultDialog(IReadOnlyList<FileHashResult> hashes)
    {
        InitializeComponent();
        _hashes = hashes ?? Array.Empty<FileHashResult>();
        var rows = new List<HashRow>(_hashes.Count);
        foreach (FileHashResult item in _hashes)
        {
            rows.Add(new HashRow { FileName = item.FileName, HashHex = item.HashHex });
        }
        ResultsList.ItemsSource = rows;
        if (_hashes.Count > 0)
        {
            string algorithm = _hashes[0].AlgorithmName;
            MetaText.Text = _hashes.Count == 1
                ? algorithm + " · 压缩包哈希值"
                : algorithm + " · 共 " + _hashes.Count + " 个分卷，逐卷哈希值";
        }
        _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(2.5) };
        _statusTimer.Tick += (_, _) =>
        {
            _statusTimer.Stop();
            CopyStatusText.Text = string.Empty;
        };
        Closed += (_, _) => _statusTimer.Stop();
        Loaded += (_, _) => CopyButton.Focus();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (_hashes.Count == 0) return;
        string text = _hashes.Count == 1
            ? _hashes[0].HashHex
            : string.Join(Environment.NewLine, _hashes.Select(h => h.FileName + ": " + h.HashHex));
        for (int attempt = 0; attempt < 3; attempt++)
        {
            try
            {
                Clipboard.SetText(text);
                CopyStatusText.Text = _hashes.Count == 1 ? "已复制哈希值到剪贴板" : "已复制全部分卷哈希值到剪贴板";
                _statusTimer.Stop();
                _statusTimer.Start();
                return;
            }
            catch (COMException)
            {
                Thread.Sleep(40);
            }
            catch (Exception ex)
            {
                Services.DialogHost.ShowMessage(this, "复制到剪贴板失败：" + ex.Message + "\n可以手动选中上方文本复制。",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                return;
            }
        }
        Services.DialogHost.ShowMessage(this, "复制到剪贴板失败：剪贴板正被其他程序占用，请稍后重试或手动选中复制。",
            MessageBoxButton.OK, MessageBoxImage.Warning);
    }

    }