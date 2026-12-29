using System.Collections.Generic;

namespace JianYa.Core.Jobs;

/// <summary>操作状态机的 10 个状态（R5 定稿）。</summary>
public enum OperationState
{
    Queued,               // 排队中（v1 单任务，占位）
    Preparing,            // 准备中
    Running,              // 运行中
    WaitingConfirmation,  // 等待确认（独立状态）
    Paused,               // 已暂停
    Cancelling,           // 正在取消
    Completed,            // 已完成（全部成功）
    CompletedWithErrors,  // 完成但有错误（保留已解出文件 + 列失败项）
    Cancelled,            // 已取消
    Failed,               // 失败
}

/// <summary>
/// 零依赖手写状态转换表。铁律：
///   1. 终态不可变；
///   2. 只在安全点暂停（由工作线程在进度回调里阻塞等待，不在 7z.dll 内部强停）；
///   3. 进度只在 Running 时推进；
///   4. 界面只读状态。
/// </summary>
public static class OperationStateMachine
{
    private static readonly Dictionary<OperationState, OperationState[]> Table = new()
    {
        [OperationState.Queued] = new[] { OperationState.Preparing, OperationState.Cancelling, OperationState.Failed },
        [OperationState.Preparing] = new[] { OperationState.Running, OperationState.WaitingConfirmation, OperationState.Cancelling, OperationState.Cancelled, OperationState.Failed },
        [OperationState.Running] = new[] { OperationState.WaitingConfirmation, OperationState.Paused, OperationState.Cancelling, OperationState.Completed, OperationState.CompletedWithErrors, OperationState.Cancelled, OperationState.Failed },
        [OperationState.WaitingConfirmation] = new[] { OperationState.Running, OperationState.Cancelling, OperationState.Cancelled, OperationState.Failed },
        [OperationState.Paused] = new[] { OperationState.Running, OperationState.Cancelling, OperationState.Cancelled, OperationState.Completed, OperationState.CompletedWithErrors, OperationState.Failed },
        [OperationState.Cancelling] = new[] { OperationState.Cancelled, OperationState.Completed, OperationState.CompletedWithErrors, OperationState.Failed },
        [OperationState.Completed] = new OperationState[0],
        [OperationState.CompletedWithErrors] = new OperationState[0],
        [OperationState.Cancelled] = new OperationState[0],
        [OperationState.Failed] = new OperationState[0],
    };

    public static bool CanTransition(OperationState from, OperationState to)
    {
        if (from == to) return false;
        var allowed = Table[from];
        for (int i = 0; i < allowed.Length; i++)
        {
            if (allowed[i] == to) return true;
        }
        return false;
    }

    public static bool IsTerminal(OperationState state) => state == OperationState.Completed
        || state == OperationState.CompletedWithErrors
        || state == OperationState.Cancelled
        || state == OperationState.Failed;

    public static IReadOnlyList<OperationState> NextStates(OperationState from) => Table[from];
}