using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JianYa.Core.Engine;
using JianYa.Core.Services;

namespace JianYa.Core.Jobs;

/// <summary>一次操作任务的状态与进度快照。所有公开可变入口都加锁；界面只读。</summary>
public sealed class OperationJob : IDisposable
{
    private readonly object _gate = new();
    private readonly ManualResetEventSlim _resumeGate = new(true);
    private readonly CancellationTokenSource _cts = new();

    private OperationState _state = OperationState.Queued;
    private bool _cancelRequested;
    private ulong _completedBytes;
    private ulong _totalBytes;
    private int _completedItems;
    private int _totalItems;
    private string? _currentFile;
    private OperationSummary? _summary;
    private string? _errorMessage;
    private string? _stage;

    public OperationJob(string title, string kind)
    {
        Title = title;
        Kind = kind;
    }

    public Guid Id { get; } = Guid.NewGuid();
    public string Title { get; }
    /// <summary>extract / compress / test。</summary>
    public string Kind { get; }
    public DateTime StartedAt { get; } = DateTime.Now;
    public DateTime? FinishedAt { get; private set; }

    public OperationState State
    {
        get { lock (_gate) return _state; }
    }

    public bool IsCancelRequested
    {
        get { lock (_gate) return _cancelRequested; }
    }

    public CancellationToken Token => _cts.Token;
    public OperationSummary? Summary { get { lock (_gate) return _summary; } }
    public string? ErrorMessage { get { lock (_gate) return _errorMessage; } }
    /// <summary>当前阶段说明（如“正在校验压缩包…”）；为 null 时界面显示默认运行状态。</summary>
    public string? Stage { get { lock (_gate) return _stage; } }

    public void SetStage(string? stage)
    {
        lock (_gate) _stage = stage;
    }

    public OperationState Snapshot(out ulong completed, out ulong total, out string? currentFile,
        out int completedItems, out int totalItems)
    {
        lock (_gate)
        {
            completed = _completedBytes;
            total = _totalBytes;
            currentFile = _currentFile;
            completedItems = _completedItems;
            totalItems = _totalItems;
            return _state;
        }
    }

    // ------------------------------------------------------------ 状态转换

    internal bool Begin()
    {
        lock (_gate) return TransitionLocked(OperationState.Preparing);
    }

    public bool TryTransition(OperationState to)
    {
        lock (_gate) return TransitionLocked(to);
    }

    /// <summary>运行中 → 已暂停：复位闸门，工作线程在下一个进度回调处阻塞。</summary>
    public bool RequestPause()
    {
        lock (_gate)
        {
            if (_state != OperationState.Running) return false;
            if (!TransitionLocked(OperationState.Paused)) return false;
            _resumeGate.Reset();
            return true;
        }
    }

    /// <summary>已暂停 → 运行中。</summary>
    public bool RequestResume()
    {
        lock (_gate)
        {
            if (_state != OperationState.Paused) return false;
            if (!TransitionLocked(OperationState.Running)) return false;
            _resumeGate.Set();
            return true;
        }
    }

    /// <summary>请求取消：任意非终态 → 正在取消；唤醒暂停闸门并触发取消令牌。</summary>
    public bool RequestCancel()
    {
        bool fire = false;
        lock (_gate)
        {
            if (OperationStateMachine.IsTerminal(_state)) return false;
            _cancelRequested = true;
            if (_state != OperationState.Cancelling && OperationStateMachine.CanTransition(_state, OperationState.Cancelling))
            {
                TransitionLocked(OperationState.Cancelling);
            }
            _resumeGate.Set();
            fire = true;
        }
        if (fire)
        {
            try { _cts.Cancel(); } catch { }
        }
        return true;
    }

    internal void Finish(OperationState terminal)
    {
        lock (_gate)
        {
            if (OperationStateMachine.IsTerminal(_state)) return;
            // 从 Cancelling 完成时，如果数据其实全部成功（没被真正中断），按结果落终态
            if (OperationStateMachine.CanTransition(_state, terminal))
            {
                TransitionLocked(terminal);
            }
            else if (_state == OperationState.Cancelling && terminal == OperationState.Completed)
            {
                TransitionLocked(OperationState.Completed);
            }
            FinishedAt = DateTime.Now;
        }
    }

    internal void SetSummary(OperationSummary summary)
    {
        lock (_gate) _summary = summary;
    }

    internal void SetError(string message)
    {
        lock (_gate) _errorMessage = message;
    }

    // ------------------------------------------------------------ 进度

    /// <summary>安全点等待：仅在 Paused 时阻塞工作线程；取消时由 RequestCancel 唤醒。</summary>
    public void WaitIfPaused()
    {
        _resumeGate.Wait();
    }

    /// <summary>只在 Running 时推进进度；其他状态（含 Paused/Cancelling/终态）一律忽略。</summary>
    internal void ReportProgress(OperationProgress p)
    {
        lock (_gate)
        {
            if (_state != OperationState.Running) return;
            _completedBytes = p.Completed;
            _totalBytes = p.Total;
            _currentFile = p.CurrentPath;
            _completedItems = p.CompletedItems;
            _totalItems = p.TotalItems;
        }
    }

    private bool TransitionLocked(OperationState to)
    {
        if (!OperationStateMachine.CanTransition(_state, to)) return false;
        _state = to;
        return true;
    }

    public void Dispose()
    {
        _cts.Dispose();
        _resumeGate.Dispose();
    }
}

/// <summary>把引擎回调接到任务上：先过暂停闸门，再写进度。</summary>
public sealed class JobProgressSink : IProgress<OperationProgress>
{
    private readonly OperationJob _job;
    public JobProgressSink(OperationJob job) => _job = job;

    public void Report(OperationProgress value)
    {
        _job.WaitIfPaused();
        _job.ReportProgress(value);
    }
}

/// <summary>把一次异步操作包成任务并负责最终状态落定。</summary>
public static class JobRunner
{
    public static void Start(OperationJob job, Func<CancellationToken, IProgress<OperationProgress>, Task<OperationSummary>> work)
    {
        if (!job.Begin())
        {
            // 任务在启动前就被取消（或已不可启动）时也要落到终态，不能永远停在 Cancelling/Queued。
            if (job.IsCancelRequested || job.State == OperationState.Cancelling)
            {
                AppLog.Info("任务已取消（启动前）：" + job.Title);
                job.Finish(OperationState.Cancelled);
            }
            else if (!OperationStateMachine.IsTerminal(job.State))
            {
                const string message = "任务无法进入启动状态。";
                job.SetError(message);
                AppLog.Error(message + "（" + job.Title + "）");
                job.Finish(OperationState.Failed);
            }
            return;
        }
        _ = Task.Run(async () =>
        {
            try
            {
                if (!job.TryTransition(OperationState.Running))
                {
                    // 极端竞态：进度框刚显示就被取消（Preparing → Cancelling），工作线程晚一步启动。
                    // 此时不能再执行 work，但必须把任务落到终态，否则界面永远停在“正在取消…”。
                    if (job.IsCancelRequested || job.State == OperationState.Cancelling)
                    {
                        AppLog.Info("任务已取消（启动前）：" + job.Title);
                        job.Finish(OperationState.Cancelled);
                    }
                    else
                    {
                        const string message = "任务无法进入运行状态。";
                        job.SetError(message);
                        AppLog.Error(message + "（" + job.Title + "）");
                        job.Finish(OperationState.Failed);
                    }
                    return;
                }
                var sink = new JobProgressSink(job);
                OperationSummary summary = await work(job.Token, sink).ConfigureAwait(false);
                job.SetSummary(summary);
                if (job.IsCancelRequested)
                {
                    AppLog.Info("任务已取消：" + job.Title);
                    job.Finish(OperationState.Cancelled);
                }
                else if (summary.HasErrors)
                {
                    AppLog.Warn("任务完成但有错误：" + job.Title + "，失败 " + summary.FailedCount + " 项");
                    job.Finish(OperationState.CompletedWithErrors);
                }
                else
                {
                    AppLog.Info("任务完成：" + job.Title);
                    job.Finish(OperationState.Completed);
                }
            }
            catch (OperationCanceledException)
            {
                AppLog.Info("任务被取消：" + job.Title);
                job.Finish(OperationState.Cancelled);
            }
            catch (Exception ex)
            {
                AppLog.Error("任务失败：" + job.Title + "（" + job.Kind + "）", ex);
                job.SetError(ex.Message);
                job.Finish(OperationState.Failed);
            }
        });
    }
}