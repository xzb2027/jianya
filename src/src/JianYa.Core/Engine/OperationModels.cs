using System;
using System.Collections.Generic;

namespace JianYa.Core.Engine;

/// <summary>目标位置已存在同名文件时的策略。数值与 native 的 JY_OVERWRITE_* 一致。</summary>
public enum OverwritePolicy
{
    Overwrite = 0,
    Skip = 1,
    Rename = 2,
    /// <summary>仅当压缩包内条目的修改时间比目标文件新时才覆盖，否则跳过。</summary>
    Newer = 3,
    /// <summary>逐项询问（由 ExtractRequest.OnConflict 回调决定；未提供回调时按跳过处理）。</summary>
    Ask = 4,
}

/// <summary>逐项询问覆盖冲突时用户的选择，数值与 native 约定一致。</summary>
public enum ConflictDecision
{
    Overwrite = 0,
    Skip = 1,
    Rename = 2,
    Cancel = 3,
}

/// <summary>一次覆盖冲突询问：目标磁盘上已存在同名文件。</summary>
public sealed record ConflictPrompt(
    string TargetPath,
    long ExistingSize,
    DateTime? ExistingModified,
    long EntrySize,
    DateTime? EntryModified);

/// <summary>
/// 一次解压请求。Indices 为 null 或空集合表示解压全部条目。
/// SafeWrite 为 true 时原生层先写同目录随机唯一临时文件（.jytmp 后缀、CREATE_NEW），成功后原子替换目标（取消/失败只删本次临时文件）。
/// Overwrite 为 Ask 时，每遇到一个已存在的同名文件就调用 OnConflict（在解压工作线程上触发，需要自行切回界面线程）。
/// </summary>
public sealed record ExtractRequest(
    string ArchivePath,
    IReadOnlyList<int>? Indices,
    string DestinationDirectory,
    string? Password,
    OverwritePolicy Overwrite,
    bool KeepDirectoryStructure,
    bool SafeWrite = true,
    int TotalItems = 0,
    Func<ConflictPrompt, ConflictDecision>? OnConflict = null);

/// <summary>一次压缩请求里的单个待压缩项（磁盘路径 + 压缩包内路径）。</summary>
public sealed record CreateItemSpec(string DiskPath, string ArcPath, bool IsDirectory);

/// <summary>一次压缩请求（新建压缩包）。</summary>
public sealed record CreateRequest(
    string OutputPath,
    string Format,
    int Level,
    string? Password,
    bool EncryptNames,
    IReadOnlyList<CreateItemSpec> Items,
    int TotalItems = 0);

/// <summary>一次测试请求。Indices 为 null 或空集合表示测试全部条目。</summary>
public sealed record TestRequest(
    string ArchivePath,
    IReadOnlyList<int>? Indices,
    string? Password,
    int TotalItems = 0);

/// <summary>
/// 进度快照。Completed / Total 单位为字节；Total 可能为 0（未知）。
/// CompletedItems / TotalItems 为条目计数进度（TotalItems 为 0 表示未知）。
/// </summary>
public sealed record OperationProgress(
    ulong Completed,
    ulong Total,
    string? CurrentPath,
    int CompletedItems = 0,
    int TotalItems = 0)
{
    /// <summary>0..1 的比例；Total 未知时为 0。</summary>
    public double Fraction => Total == 0 ? 0.0 : (double)Completed / Total;

    /// <summary>条目进度 0..1；TotalItems 未知时为 0。</summary>
    public double ItemFraction => TotalItems <= 0 ? 0.0 : (double)CompletedItems / TotalItems;
}

/// <summary>
/// 条目级结果码。0..9 与 7-Zip 的 NExtract::NOperationResult 一一对应，
/// 100+ 为简压桥接层自行判定的结果（与 native/include/jianya_bridge.h 保持一致）。
/// </summary>
public static class ItemResultCodes
{
    public const int Ok = 0;
    public const int UnsupportedMethod = 1;
    public const int DataError = 2;
    public const int CrcError = 3;
    public const int Unavailable = 4;
    public const int UnexpectedEnd = 5;
    public const int DataAfterEnd = 6;
    public const int IsNotArchive = 7;
    public const int HeadersError = 8;
    public const int WrongPassword = 9;

    // 桥自定（100+）
    public const int Skipped = 100;
    public const int InvalidPath = 101;
    public const int CreateFailed = 102;

    /// <summary>把结果码转成给用户看的中文说明。</summary>
    public static string Describe(int code)
    {
        switch (code)
        {
            case Ok: return "成功";
            case UnsupportedMethod: return "不支持的压缩算法";
            case DataError: return "数据错误";
            case CrcError: return "CRC 校验失败";
            case Unavailable: return "数据不可用";
            case UnexpectedEnd: return "数据意外结束（压缩包可能被截断）";
            case DataAfterEnd: return "数据末尾存在多余内容";
            case IsNotArchive: return "不是有效的压缩包";
            case HeadersError: return "压缩包头部或索引损坏";
            case WrongPassword: return "密码错误";
            case Skipped: return "已跳过（目标文件已存在）";
            case InvalidPath: return "路径无效，已拒绝写入";
            case CreateFailed: return "无法创建目标文件或文件夹";
            default: return "未知结果（代码 " + code + "）";
        }
    }
}

/// <summary>单个条目的处理结果。每个被处理（或本地被拒绝/跳过）的条目对应一条。</summary>
public sealed record ItemIssue(int Index, string Path, int ResultCode, string Description)
{
    /// <summary>跳过不算错误；其余非 0 结果码都算失败。</summary>
    public bool IsError => ResultCode != ItemResultCodes.Ok && ResultCode != ItemResultCodes.Skipped;
}

/// <summary>一次解压 / 测试的汇总结果。</summary>
public sealed class OperationSummary
{
    public OperationSummary(
        int reportedCount,
        int succeededCount,
        int skippedCount,
        int failedCount,
        IReadOnlyList<ItemIssue> issues)
    {
        ReportedCount = reportedCount;
        SucceededCount = succeededCount;
        SkippedCount = skippedCount;
        FailedCount = failedCount;
        Issues = issues;
    }

    /// <summary>收到回调的条目总数（含目录）。</summary>
    public int ReportedCount { get; }

    public int SucceededCount { get; }

    public int SkippedCount { get; }

    public int FailedCount { get; }

    /// <summary>全部条目结果，按回调顺序排列，供界面列出失败项。</summary>
    public IReadOnlyList<ItemIssue> Issues { get; }

    public bool HasErrors => FailedCount > 0;
}