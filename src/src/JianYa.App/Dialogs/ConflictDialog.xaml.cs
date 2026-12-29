using System;
using System.IO;
using System.Windows;
using JianYa.Core.Engine;

namespace JianYa.App.Dialogs;

/// <summary>「逐项询问」覆盖策略下的单次冲突询问框：覆盖 / 跳过 / 重命名 / 取消解压。</summary>
public partial class ConflictDialog : Window
{
    public ConflictDialog(ConflictPrompt prompt)
    {
        InitializeComponent();
        PathText.Text = prompt.TargetPath;
        ExistingText.Text = Formatting.Size((ulong)Math.Max(0, prompt.ExistingSize)) +
                            (prompt.ExistingModified.HasValue ? "  ·  修改于 " + Formatting.Time(prompt.ExistingModified) : string.Empty);
        EntryText.Text = Formatting.Size((ulong)Math.Max(0, prompt.EntrySize)) +
                         (prompt.EntryModified.HasValue ? "  ·  修改于 " + Formatting.Time(prompt.EntryModified) : string.Empty);
        Loaded += (_, _) => Activate();
    }

    public ConflictDecision Decision { get; private set; } = ConflictDecision.Cancel;
    public bool ApplyToAll => ApplyAllBox.IsChecked == true;

    private void Finish(ConflictDecision decision)
    {
        Decision = decision;
        DialogResult = true;
    }

    private void OnOverwriteClick(object sender, RoutedEventArgs e) => Finish(ConflictDecision.Overwrite);
    private void OnSkipClick(object sender, RoutedEventArgs e) => Finish(ConflictDecision.Skip);
    private void OnRenameClick(object sender, RoutedEventArgs e) => Finish(ConflictDecision.Rename);
    private void OnCancelClick(object sender, RoutedEventArgs e) => Finish(ConflictDecision.Cancel);
}