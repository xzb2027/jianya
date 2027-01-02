using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Threading;
using JianYa.App.Services;
using JianYa.Core.Interop;
using JianYa.Core.Services;
using JianYa.Core.Settings;

namespace JianYa.App;

public partial class App : Application
{
    private const int PreferredAppModeAllowDark = 1;
    private bool _headless;

    [DllImport("uxtheme.dll", EntryPoint = "#135")]
    private static extern int SetPreferredAppMode(int appMode);

    public App()
    {
        // 让本进程弹出的系统原生窗口（删源时的“删除文件”确认框、资源管理器风格公共对话框）跟随 Windows 深/浅色主题。
        // 不调用时这类 Win32 窗口默认走浅色：系统是深色主题也会显示成一片白底。
        // 旧版 Windows 没有这个 uxtheme 导出，失败直接忽略，不影响启动。
        try { SetPreferredAppMode(PreferredAppModeAllowDark); } catch { }
    }

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;

        // 上次运行残留的「打开包内文件」临时目录（包括异常退出留下的）在启动时清掉，避免无限累积
        try { OpenTempStore.CleanupAll(); } catch { }

        AppSettings settings = SettingsStore.Load();
        ThemeManager.Initialize();
        ThemeManager.Apply(settings.Theme);

        // 红线 R4：程序启动时不再写注册表。右键菜单与文件关联只在安装时（安装包调用 --register）
        // 或用户在设置里点「应用关联」时写入。
        string selfExe = Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "简压.exe");
        foreach (string arg in e.Args)
        {
            if (string.Equals(arg, "--register", StringComparison.OrdinalIgnoreCase))
            {
                _headless = true;
                ShutdownMode = ShutdownMode.OnExplicitShutdown;
                try { ContextMenuService.Apply(settings, selfExe); } catch { }
                try { FileAssociationService.Apply(settings, selfExe); } catch { }
                Shutdown(0);
                return;
            }
        }

        var engine = new NativeArchiveEngine();
        try
        {
            // 约定：7z.dll 与 JianYa.Native.dll 都放在程序目录（绿色单目录）
            engine.Initialize(Path.Combine(AppContext.BaseDirectory, "7z.dll"));
        }
        catch (Exception ex)
        {
            DialogHost.ShowMessage(
                null,
                "无法启动简压：" + ex.Message + Environment.NewLine + Environment.NewLine +
                "请确认 7z.dll 与 JianYa.Native.dll 都位于程序目录：" + Environment.NewLine +
                AppContext.BaseDirectory,
                MessageBoxButton.OK,
                MessageBoxImage.Error);
            Shutdown(1);
            return;
        }

        string? launchCommand = null;
        var launchArgs = new List<string>();
        bool hasCmdFlag = false;
        for (int i = 0; i < e.Args.Length; i++)
        {
            if (e.Args[i] == "--cmd")
            {
                hasCmdFlag = true;
                if (i + 1 < e.Args.Length) launchCommand = e.Args[i + 1];
                // 右键菜单每个选中项各启动一次进程并传 "%1"；这里收集 --cmd 之后的全部参数
                //（直接命令行调用也可以一次带多个路径），压缩类多选由 CompressBatchCoordinator 合并。
                for (int j = i + 2; j < e.Args.Length; j++)
                {
                    string raw = e.Args[j];
                    if (string.IsNullOrWhiteSpace(raw)) continue;
                    // 资源管理器没展开的占位符原样传进来时直接丢掉
                    if (raw == "%1" || raw == "%*") continue;
                    launchArgs.Add(raw);
                }
                break;
            }
        }

        // 含空格的路径若被引用或转义弄坏，把能拼成真实路径的相邻段拼回去。
        launchArgs = RepairSplitPaths(launchArgs);

        // 资源管理器右键命令：不创建也不显示主界面，只弹出必要的模态对话框；结束后退出进程。
        if (hasCmdFlag)
        {
            _headless = true;
            ShutdownMode = ShutdownMode.OnExplicitShutdown;
            if (string.IsNullOrEmpty(launchCommand) || launchArgs.Count == 0)
            {
                DialogHost.ShowMessage(null, "右键命令参数不完整，请重新安装或修复简压右键菜单。",
                    MessageBoxButton.OK, MessageBoxImage.Warning);
                Shutdown(2);
                return;
            }

            var runner = new HeadlessCommandRunner(engine, settings);
            string command = launchCommand!;
            var args = new List<string>(launchArgs);
            Dispatcher.BeginInvoke(new Action(async () =>
            {
                int exitCode;
                try
                {
                    exitCode = await runner.RunAsync(command, args);
                }
                catch (Exception ex)
                {
                    DialogHost.ShowMessage(null, "任务执行失败：" + ex.Message,
                        MessageBoxButton.OK, MessageBoxImage.Error);
                    exitCode = 1;
                }
                Shutdown(exitCode);
            }));
            return;
        }

        // 普通打开（双击/关联/命令行直接传包路径）也走一遍路径修复：
        // 含空格的路径若没带引号，会被拆成多段，直接取 e.Args[0] 就会打开一个不存在的路径。
        string? openArg = null;
        if (e.Args.Length > 0 && !e.Args[0].StartsWith("--", StringComparison.Ordinal))
        {
            List<string> repairedArgs = RepairSplitPaths(new List<string>(e.Args));
            if (repairedArgs.Count > 0) openArg = repairedArgs[0];
        }
        var window = new MainWindow(engine, settings, openArg);
        MainWindow = window;
        window.Show();
    }

    /// <summary>
    /// 路径如果含空格可能被切成多段；按"能拼成真实路径"的最长组合把相邻段拼回去，拼不回来的段丢掉。
    /// </summary>
    private static List<string> RepairSplitPaths(List<string> raw)
    {
        var result = new List<string>();
        int i = 0;
        while (i < raw.Count)
        {
            string candidate = NormalizeDriveRootArg(raw[i]);
            if (File.Exists(candidate) || Directory.Exists(candidate))
            {
                result.Add(candidate);
                i++;
                continue;
            }

            int matched = 0;
            for (int j = raw.Count - 1; j > i; j--)
            {
                string joined = string.Join(' ', raw.GetRange(i, j - i + 1));
                if (File.Exists(joined) || Directory.Exists(joined))
                {
                    candidate = joined;
                    matched = j - i + 1;
                    break;
                }
            }
            if (matched > 0)
            {
                result.Add(candidate);
                i += matched;
            }
            else
            {
                i++;   // 拼不成路径，丢弃
            }
        }
        return result;
    }

    /// <summary>
    /// 资源管理器把 "%V" 展开为 D:\ 时，Windows 命令行解析会把结尾的 \" 当成转义引号，
    /// 程序收到的是 D:"（盘符加冒号加引号）。这里还原成 D:\，修复盘符根目录右键新建失败的问题。
    /// </summary>
    private static string NormalizeDriveRootArg(string raw)
    {
        if (raw.Length == 2 && char.IsLetter(raw[0]) && raw[1] == ':') return raw + "\\";
        if (raw.Length == 3 && char.IsLetter(raw[0]) && raw[1] == ':' && raw[2] == '"') return raw.Substring(0, 2) + "\\";
        return raw;
    }

    protected override void OnExit(ExitEventArgs e)
    {
        // 退出时清理本次会话临时解压出来的「打开包内文件」目录
        try { OpenTempStore.CleanupSession(); } catch { }
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        if (_headless)
        {
            e.Handled = true;
            try
            {
                DialogHost.ShowMessage(null, "任务执行失败：" + e.Exception.Message,
                    MessageBoxButton.OK, MessageBoxImage.Error);
            }
            catch { }
            Shutdown(1);
            return;
        }
        DialogHost.ShowMessage(null, "发生未处理的错误：" + e.Exception.Message, MessageBoxButton.OK, MessageBoxImage.Error);
        e.Handled = true;
    }
}