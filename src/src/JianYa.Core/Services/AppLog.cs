using System;
using System.IO;
using System.Text;
using JianYa.Core.Settings;

namespace JianYa.Core.Services;

/// <summary>
/// 轻量本地诊断日志：写到设置目录同级的 logs\jianya.log（便携版在程序目录，受保护目录回退到 %LOCALAPPDATA%）。
/// 只记录时间、级别、操作类型、路径与错误消息；绝不记录密码。写日志失败不影响主流程。
/// </summary>
public static class AppLog
{
    private static readonly object Gate = new();
    private const long MaxBytes = 2L * 1024 * 1024;

    public static string LogDirectory => Path.Combine(SettingsStore.ConfigDirectory, "logs");
    public static string LogPath => Path.Combine(LogDirectory, "jianya.log");

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message) => Write("ERROR", message);

    public static void Error(string message, Exception ex)
        => Write("ERROR", message + " | " + ex.GetType().Name + ": " + ex.Message);

    private static void Write(string level, string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(LogDirectory);
                string path = LogPath;
                var info = new FileInfo(path);
                if (info.Exists && info.Length >= MaxBytes)
                {
                    string old = path + ".old";
                    try
                    {
                        if (File.Exists(old)) File.Delete(old);
                        File.Move(path, old);
                    }
                    catch
                    {
                        // 轮转失败时继续追加，不让日志影响业务。
                    }
                }
                string singleLine = (message ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ');
                string line = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " [" + level + "] " + singleLine + Environment.NewLine;
                File.AppendAllText(path, line, new UTF8Encoding(false));
            }
        }
        catch
        {
            // 诊断日志是辅助功能：磁盘满、无权限等情况下静默忽略，不能打断压缩/解压。
        }
    }
}