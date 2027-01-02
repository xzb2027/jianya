using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Windows;
using System.Windows.Threading;
using JianYa.Core.Engine;
using JianYa.Core.Jobs;
using JianYa.Core.Settings;

namespace JianYa.App.Dialogs;

/// <summary>
/// 独立模态进度框：单进度条（24px 高）、暂停 + 取消。
/// 窗口宽 440，条目数并入总进度标签（如「总进度（2000条/5000条）」，右侧显示容量进度），
/// 保留实时速度/已用时/剩余时间与错误明细，减少对主界面的遮挡。
/// × 等同取消并二次确认。界面只读任务状态（R5 铁律 4）。
/// </summary>
public partial class ProgressDialog : Window
{
    private readonly OperationJob _job;
    private readonly AppSettings _settings;
    private readonly bool _autoCloseWhenDone;
    private readonly DispatcherTimer _timer;
    private readonly Stopwatch _activeWatch = new();
    private readonly Queue<(double Time, ulong Bytes)> _speedSamples = new();
    private double _smoothedSpeed;
    private double _lastPositiveSpeed;
    private bool _terminalHandled;
    private bool _allowClose;

    /// <param name="autoCloseWhenDone">
    /// 右键命令（无主界面）用：压缩/解压成功后立刻关掉进度框，不要求用户点「关闭」，
    /// 否则后面的「并删除」会被卡在进度框上等人点。
    /// 失败和「完成但有错误」仍然留在屏幕上给人看清原因。
    /// </param>
    public ProgressDialog(OperationJob job, AppSettings settings, bool autoCloseWhenDone = false)
    {
        InitializeComponent();
        _job = job;
        _settings = settings;
        _autoCloseWhenDone = autoCloseWhenDone;
        TitleText.Text = job.Title;
        StateText.Text = DescribeState(job.State);
        _timer = new DispatcherTimer(DispatcherPriority.Normal) { Interval = TimeSpan.FromMilliseconds(100) };
        _timer.Tick += (_, _) => Refresh();
        Loaded += (_, _) =>
        {
            Refresh();
            _timer.Start();
        };
        Closed += (_, _) => _timer.Stop();
    }

    private static string DescribeState(OperationState state)
    {
        switch (state)
        {
            case OperationState.Queued: return "排队中";
            case OperationState.Preparing: return "准备中…";
            case OperationState.Running: return "运行中";
            case OperationState.WaitingConfirmation: return "等待确认…";
            case OperationState.Paused: return "已暂停";
            case OperationState.Cancelling: return "正在取消…";
            case OperationState.Completed: return "已完成";
            case OperationState.CompletedWithErrors: return "完成但有错误";
            case OperationState.Cancelled: return "已取消";
            case OperationState.Failed: return "失败";
            default: return string.Empty;
        }
    }

    private void Refresh()
    {
        OperationState state = _job.Snapshot(out ulong completed, out ulong total, out string? currentFile,
            out int completedItems, out int totalItems);

        UpdateSpeedAndTiming(state, completed, total);

        if (state != OperationState.Paused && state != OperationState.Cancelling && !_terminalHandled)
        {
            string? stage = state == OperationState.Running ? _job.Stage : null;
            StateText.Text = string.IsNullOrEmpty(stage) ? DescribeState(state) : stage;
        }

        double overall = total > 0 ? Math.Min(100.0, completed * 100.0 / total) : 0.0;
        OverallBar.Value = overall;
        // 条目精度并进总进度标签；无条目总数时退回纯标签，避免出现「（0条/0条）」。
        if (totalItems > 0)
        {
            int shownCompleted = Math.Min(Math.Max(completedItems, 0), totalItems);
            OverallCaptionText.Text = "总进度（" + shownCompleted.ToString(CultureInfo.InvariantCulture) + "条/"
                + totalItems.ToString(CultureInfo.InvariantCulture) + "条）";
        }
        else
        {
            OverallCaptionText.Text = "总进度";
        }
        OverallBytesText.Text = total > 0
            ? Formatting.Size(completed) + " / " + Formatting.Size(total)
            : Formatting.Size(completed);

        if (!string.IsNullOrEmpty(currentFile))
        {
            CurrentFileText.Text = "当前：" + currentFile;
        }

        if (state == OperationState.Paused)
        {
            PauseButton.Content = "继续";
        }
        else if (state == OperationState.Running)
        {
            PauseButton.Content = "暂停";
        }

        if (OperationStateMachine.IsTerminal(state) && !_terminalHandled)
        {
            _terminalHandled = true;
            HandleTerminal(state);
        }
    }

    /// <summary>
    /// 实时速度：只在 Running 时累计活动计时；用近 2 秒滑动窗口算字节增量并做指数平滑，
    /// 暂停 / 取消时停表清零，结束后显示按活动用时计算的平均速度。
    /// </summary>
    private void UpdateSpeedAndTiming(OperationState state, ulong completed, ulong total)
    {
        string activeCaption = _job.Kind == "compress" ? "压缩速度" : _job.Kind == "test" ? "校验速度" : "解压速度";
        switch (state)
        {
            case OperationState.Running:
                if (!_activeWatch.IsRunning)
                {
                    _activeWatch.Start();
                    _speedSamples.Clear();
                    _smoothedSpeed = 0;
                }
                double now = _activeWatch.Elapsed.TotalSeconds;
                _speedSamples.Enqueue((now, completed));
                while (_speedSamples.Count > 2 && now - _speedSamples.Peek().Time > 2.0) _speedSamples.Dequeue();
                var oldest = _speedSamples.Peek();
                double deltaTime = now - oldest.Time;
                if (deltaTime >= 0.15)
                {
                    double instant = completed >= oldest.Bytes ? (completed - oldest.Bytes) / deltaTime : 0;
                    if (instant > 0)
                    {
                        _smoothedSpeed = _smoothedSpeed <= 0 ? instant : _smoothedSpeed * 0.6 + instant * 0.4;
                        _lastPositiveSpeed = _smoothedSpeed;
                    }
                    else if (_smoothedSpeed <= 0 && _lastPositiveSpeed > 0)
                    {
                        _smoothedSpeed = _lastPositiveSpeed;
                    }
                }
                SpeedCaption.Text = activeCaption;
                SpeedText.Text = Formatting.Speed(_smoothedSpeed);
                ElapsedText.Text = Formatting.Duration(_activeWatch.Elapsed);
                if (total > completed && _smoothedSpeed > 0.5)
                {
                    RemainingText.Text = Formatting.Duration(TimeSpan.FromSeconds((total - completed) / _smoothedSpeed));
                }
                else
                {
                    RemainingText.Text = total > 0 && completed >= total ? "00:00" : "—";
                }
                break;

            case OperationState.Paused:
                _activeWatch.Stop();
                _speedSamples.Clear();
                _smoothedSpeed = 0;
                SpeedCaption.Text = activeCaption;
                SpeedText.Text = "已暂停";
                ElapsedText.Text = Formatting.Duration(_activeWatch.Elapsed);
                RemainingText.Text = "—";
                break;

            case OperationState.Cancelling:
                _activeWatch.Stop();
                _speedSamples.Clear();
                _smoothedSpeed = 0;
                SpeedCaption.Text = activeCaption;
                SpeedText.Text = "—";
                ElapsedText.Text = Formatting.Duration(_activeWatch.Elapsed);
                RemainingText.Text = "—";
                break;

            case OperationState.Queued:
            case OperationState.Preparing:
            case OperationState.WaitingConfirmation:
                SpeedCaption.Text = activeCaption;
                SpeedText.Text = "—";
                ElapsedText.Text = Formatting.Duration(_activeWatch.Elapsed);
                RemainingText.Text = "—";
                break;

            default:
                // 终态：显示平均速度
                _activeWatch.Stop();
                _speedSamples.Clear();
                TimeSpan elapsed = _activeWatch.Elapsed;
                if (elapsed.TotalSeconds < 0.05 && _job.FinishedAt.HasValue)
                {
                    TimeSpan wall = _job.FinishedAt.Value - _job.StartedAt;
                    if (wall > TimeSpan.Zero) elapsed = wall;
                }
                double average = elapsed.TotalSeconds > 0.001 ? completed / elapsed.TotalSeconds : 0;
                SpeedCaption.Text = "平均速度";
                SpeedText.Text = Formatting.Speed(average);
                ElapsedText.Text = Formatting.Duration(elapsed);
                RemainingText.Text = "—";
                break;
        }
    }

    private void HandleTerminal(OperationState state)
    {
        _timer.Stop();
        StateText.Text = DescribeState(state);
        PauseButton.Visibility = Visibility.Collapsed;
        CancelButton.Visibility = Visibility.Collapsed;
        CloseButton.Visibility = Visibility.Visible;
        CloseButton.Focus();

        OperationSummary? summary = _job.Summary;
        switch (state)
        {
            case OperationState.Completed:
                if (_job.Kind == "test")
                {
                    SummaryText.Text = BuildTestSummary("测试通过", summary);
                    SummaryPanel.Visibility = Visibility.Visible;
                }
                else if (_autoCloseWhenDone)
                {
                    _allowClose = true;
                    Close();
                }
                else if (_settings.ShowCompletionTip)
                {
                    SummaryText.Text = BuildSummaryText("已完成", summary);
                    SummaryPanel.Visibility = Visibility.Visible;
                }
                else
                {
                    _allowClose = true;
                    Close();
                }
                break;

            case OperationState.CompletedWithErrors:
                SummaryText.Text = _job.Kind == "test"
                    ? BuildTestSummary("测试未通过", summary) + " 失败的条目列在下方。"
                    : BuildSummaryText("完成但有错误，已成功解出/写入的文件已保留在目标位置。", summary);
                FillIssues(summary);
                SummaryPanel.Visibility = Visibility.Visible;
                break;

            case OperationState.Cancelled:
                SummaryText.Text = "已取消。" + (summary != null ? "（已处理 " + summary.ReportedCount + " 项）" : string.Empty);
                SummaryPanel.Visibility = Visibility.Visible;
                break;

            case OperationState.Failed:
                SummaryText.Text = "失败：" + (_job.ErrorMessage ?? "未知错误");
                SummaryPanel.Visibility = Visibility.Visible;
                break;
        }
    }

    private static string BuildTestSummary(string prefix, OperationSummary? summary)
    {
        if (summary == null) return prefix;
        return prefix + "：共检查 " + summary.ReportedCount + " 项，正常 " + summary.SucceededCount + " 项" +
               (summary.FailedCount > 0 ? "，校验失败 " + summary.FailedCount + " 项" : string.Empty) + "。";
    }

    private static string BuildSummaryText(string prefix, OperationSummary? summary)
    {
        if (summary == null) return prefix;
        return prefix + "：成功 " + summary.SucceededCount + " 项" +
               (summary.SkippedCount > 0 ? "，跳过 " + summary.SkippedCount + " 项" : string.Empty) +
               (summary.FailedCount > 0 ? "，失败 " + summary.FailedCount + " 项" : string.Empty) + "。";
    }

    private void FillIssues(OperationSummary? summary)
    {
        var lines = new List<string>();
        if (summary != null)
        {
            int shown = 0;
            foreach (var issue in summary.Issues)
            {
                if (!issue.IsError) continue;
                if (shown >= 300) break;
                lines.Add(issue.Path + "    —    " + issue.Description);
                shown++;
            }
            if (summary.FailedCount > shown) lines.Add("…… 其余 " + (summary.FailedCount - shown) + " 项未列出");
        }
        IssuesList.ItemsSource = lines;
    }

    private void OnPauseClick(object sender, RoutedEventArgs e)
    {
        OperationState state = _job.State;
        if (state == OperationState.Running)
        {
            if (_job.RequestPause())
            {
                PauseButton.Content = "继续";
                StateText.Text = "已暂停";
            }
        }
        else if (state == OperationState.Paused)
        {
            if (_job.RequestResume())
            {
                PauseButton.Content = "暂停";
                StateText.Text = "运行中";
            }
        }
    }

    private void OnCancelClick(object sender, RoutedEventArgs e)
    {
        RequestCancelWithConfirm();
    }

    private void RequestCancelWithConfirm()
    {
        if (OperationStateMachine.IsTerminal(_job.State)) return;
        var result = Services.DialogHost.Ask(this, "确定要取消当前操作吗？", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (result != MessageBoxResult.Yes) return;
        _job.RequestCancel();
        PauseButton.IsEnabled = false;
        CancelButton.IsEnabled = false;
        StateText.Text = "正在取消…";
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        if (!OperationStateMachine.IsTerminal(_job.State)) return;
        _allowClose = true;
        Close();
    }

    private void OnWindowClosing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_allowClose) return;
        if (OperationStateMachine.IsTerminal(_job.State))
        {
            // 完成提示关闭开关为关时走这里：由 Refresh 自动关闭；其余情况点 × 等同关闭按钮
            e.Cancel = true;
            _allowClose = true;
            Dispatcher.BeginInvoke(new Action(Close));
            return;
        }
        e.Cancel = true;
        RequestCancelWithConfirm();
    }
}