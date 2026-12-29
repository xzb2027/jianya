using System;
using System.Threading;
using System.Threading.Tasks;

namespace JianYa.Core.Engine;

/// <summary>
/// 内核适配层的唯一抽象。界面层只依赖这个接口，不直接接触 7z.dll 或 P/Invoke。
///
/// 线程约定：
///   - 所有异步方法都可以从 UI 线程调用，内部在工作线程执行原生调用；
///   - 回调（progress）通过 IProgress&lt;T&gt; 投递，由创建者是 UI 线程时自动回到 UI 线程；
///   - 同一引擎实例允许顺序调用多次操作；不支持同时发起多个操作（v1 单任务模型）。
///
/// 取消约定：
///   - cancellationToken 被触发后，方法抛出 <see cref="OperationCanceledException"/>；
///   - 取消是协作式的：原生侧在下一个进度回调点（≤约 50ms）感知并中止。
/// </summary>
public interface IArchiveEngine : IDisposable
{
    /// <summary>是否已成功加载 7z.dll。</summary>
    bool IsInitialized { get; }

    /// <summary>加载 7z.dll 并枚举格式处理器。可重复调用。</summary>
    /// <exception cref="JianYaException">加载失败（EngineLoadFailed / InvalidArgument）。</exception>
    void Initialize(string sevenZipDllPath);

    /// <summary>读取压缩包条目列表。</summary>
    /// <exception cref="JianYaException">
    /// PasswordRequired / WrongPassword / CannotOpenArchive / Io / Internal。
    /// </exception>
    Task<ArchiveListing> ListAsync(string archivePath, string? password, CancellationToken cancellationToken = default);

    /// <summary>
    /// 解压。成功返回逐条汇总；有条目失败时同样正常返回（界面读 HasErrors 与 Issues），
    /// 只有整体性失败（打不开、密码、IO、取消）才抛异常。
    /// </summary>
    Task<OperationSummary> ExtractAsync(ExtractRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken = default);

    /// <summary>只读校验压缩包（不写盘），返回语义同 <see cref="ExtractAsync"/>。</summary>
    Task<OperationSummary> TestAsync(TestRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken = default);

    /// <summary>
    /// 新建压缩包（7z / zip）。成功返回逐条汇总；整体失败抛 <see cref="JianYaException"/>，取消抛
    /// <see cref="OperationCanceledException"/>。分卷不在这里处理（由上层调用 VolumeService 切分）。
    /// </summary>
    Task<OperationSummary> CreateAsync(CreateRequest request, IProgress<OperationProgress>? progress, CancellationToken cancellationToken = default);
}