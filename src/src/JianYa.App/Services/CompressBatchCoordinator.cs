using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Text;
using System.Threading.Tasks;

namespace JianYa.App.Services;

/// <summary>
/// 资源管理器静态右键动词（注册表 command）每次只会给一个被选中的项目调用一次，且不会展开 %*。
/// 为了让「多选压缩」仍然合并成一个压缩包，多个同时启动的简压进程在这里汇合：
/// 通过限制为<b>单实例</b>的本地命名管道做领队选举，第一个创建成功的进程等待同一批的其它进程把路径送进来；
/// 其它进程发送成功后直接退出。只有等待窗口结束后，领队才继续执行压缩。
/// </summary>
internal static class CompressBatchCoordinator
{
    private const int IdleWindowMs = 650;
    private const int MaxWindowMs = 4000;
    private const int MaxBatchPaths = 200;

    /// <summary>
    /// 返回应处理的全部路径；返回 null 表示本次路径已经交给同批的领队进程，当前进程直接退出即可。
    /// 找不到领队也当不上领队时退化为本进程独立处理，绝不丢任务。
    /// </summary>
    public static async Task<IReadOnlyList<string>?> CollectAsync(string command, IReadOnlyList<string> initial)
    {
        string pipeName = BuildPipeName(command);
        NamedPipeServerStream? server = null;

        try
        {
            // maxNumberOfServerInstances 必须为 1：否则同时启动的多个进程会各自创建出服务端实例，
            // 把同一批多选拆成几个压缩包。第二个进程创建失败后转入重试投递，路径自然汇入唯一领队。
            server = new NamedPipeServerStream(
                pipeName,
                PipeDirection.In,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
        }
        catch (Exception)
        {
            // 领队已经存在（或管道暂不可用）：重试把路径投递给领队；仍投不进去就独立执行，绝不丢任务。
            for (int i = 0; i < 12; i++)
            {
                if (await TrySendOnceAsync(pipeName, command, initial).ConfigureAwait(false))
                    return null;
                await Task.Delay(50).ConfigureAwait(false);
            }
            return initial;
        }

        using (server)
        {
            var all = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (string path in initial) AddUnique(all, seen, path);

            var sw = Stopwatch.StartNew();
            long lastActivityMs = 0;

            while (true)
            {
                int idleLeft = IdleWindowMs - (int)(sw.ElapsedMilliseconds - lastActivityMs);
                int maxLeft = MaxWindowMs - (int)sw.ElapsedMilliseconds;
                int waitMs = Math.Min(idleLeft, maxLeft);
                if (waitMs <= 0) break;

                Task connectTask = server.WaitForConnectionAsync();
                Task delayTask = Task.Delay(waitMs);
                Task winner = await Task.WhenAny(connectTask, delayTask).ConfigureAwait(false);
                if (winner != connectTask && !connectTask.IsCompleted)
                {
                    // 超时无人再来：结束收集（服务端 Dispose 时挂起的 WaitForConnectionAsync 会一起结束）。
                    break;
                }

                try
                {
                    await connectTask.ConfigureAwait(false);
                    using (var reader = new StreamReader(server, Encoding.UTF8, detectEncodingFromByteOrderMarks: false, 4096, leaveOpen: true))
                    {
                        string? peerCommand = await reader.ReadLineAsync().ConfigureAwait(false);
                        string? countLine = await reader.ReadLineAsync().ConfigureAwait(false);
                        if (peerCommand == command && int.TryParse(countLine, out int count) && count > 0 && count <= MaxBatchPaths)
                        {
                            for (int i = 0; i < count; i++)
                            {
                                string? encoded = await reader.ReadLineAsync().ConfigureAwait(false);
                                if (string.IsNullOrEmpty(encoded)) break;
                                try
                                {
                                    string path = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
                                    AddUnique(all, seen, path);
                                }
                                catch
                                {
                                    // 单条损坏不影响其它路径
                                }
                            }
                        }
                    }
                    lastActivityMs = sw.ElapsedMilliseconds;
                }
                catch
                {
                    // 单个连接异常不拖垮整批；继续等下一个或按超时收尾。
                }
                finally
                {
                    try { server.Disconnect(); } catch { }
                }
            }

            return all;
        }
    }

    private static string BuildPipeName(string command)
    {
        int sessionId = 0;
        try { sessionId = Process.GetCurrentProcess().SessionId; } catch { }
        return "JianYa.CompressBatch." + sessionId + "." + command;
    }

    private static async Task<bool> TrySendOnceAsync(string pipeName, string command, IReadOnlyList<string> paths)
    {
        try
        {
            using var client = new NamedPipeClientStream(
                ".", pipeName, PipeDirection.Out,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);

            await client.ConnectAsync(150).ConfigureAwait(false);

            using var writer = new StreamWriter(client, new UTF8Encoding(false), 4096, leaveOpen: true);
            await writer.WriteLineAsync(command).ConfigureAwait(false);
            await writer.WriteLineAsync(paths.Count.ToString()).ConfigureAwait(false);
            foreach (string path in paths)
            {
                string encoded = Convert.ToBase64String(Encoding.UTF8.GetBytes(path));
                await writer.WriteLineAsync(encoded).ConfigureAwait(false);
            }
            await writer.FlushAsync().ConfigureAwait(false);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void AddUnique(List<string> paths, HashSet<string> seen, string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        if (paths.Count >= MaxBatchPaths) return;
        if (seen.Add(path)) paths.Add(path);
    }
}