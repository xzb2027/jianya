using System;
using System.IO;
using System.Text.Json;
using System.Windows;
using JianYa.Core.Settings;

namespace JianYa.App.Services;

/// <summary>
/// 主窗口尺寸/位置的记忆与工作区适配。
/// 首次启动（或没有可用的历史记录）时按当前显示器工作区的 92% 收缩并居中，
/// 避免固定高度在开启任务栏或高 DPI 缩放的屏幕上被下缘遮挡；
/// 之后恢复用户上次调整并保存的大小与位置，超界时自动收回工作区内。
/// </summary>
internal static class WindowPlacement
{
    private const double WorkRatio = 0.92;
    private const double Margin = 24;
    private const double EdgeMargin = 8;

    private sealed class SavedPlacement
    {
        public double Left { get; set; }
        public double Top { get; set; }
        public double Width { get; set; }
        public double Height { get; set; }
        public bool Maximized { get; set; }
    }

    private static string PlacementPath => Path.Combine(SettingsStore.ConfigDirectory, "window.json");

    /// <summary>启动时调用：有有效历史则恢复并收口，否则按工作区等比收缩并居中。</summary>
    public static void RestoreOrFit(Window window)
    {
        Rect work = SystemParameters.WorkArea;
        if (work.Width < 200 || work.Height < 200) return;

        window.WindowStartupLocation = WindowStartupLocation.Manual;
        SavedPlacement? saved = Load();
        if (saved != null &&
            double.IsFinite(saved.Left) && double.IsFinite(saved.Top) &&
            double.IsFinite(saved.Width) && double.IsFinite(saved.Height) &&
            saved.Width >= window.MinWidth && saved.Height >= window.MinHeight)
        {
            double width = Math.Max(window.MinWidth, Math.Min(saved.Width, work.Width - EdgeMargin));
            double height = Math.Max(window.MinHeight, Math.Min(saved.Height, work.Height - EdgeMargin));
            Rect overlap = Rect.Intersect(new Rect(saved.Left, saved.Top, saved.Width, saved.Height), work);
            bool intersects = overlap.Width >= 80 && overlap.Height >= 40;
            if (intersects)
            {
                double maxLeft = Math.Max(work.Left, work.Right - width);
                double maxTop = Math.Max(work.Top, work.Bottom - height);
                window.Width = width;
                window.Height = height;
                window.Left = Math.Clamp(saved.Left, work.Left, maxLeft);
                window.Top = Math.Clamp(saved.Top, work.Top, maxTop);
            }
            else
            {
                FitAndCenter(window, work);
            }
            if (saved.Maximized) window.WindowState = WindowState.Maximized;
            return;
        }

        FitAndCenter(window, work);
    }

    private static void FitAndCenter(Window window, Rect work)
    {
        double width = Math.Min(window.Width, Math.Min(work.Width * WorkRatio, work.Width - Margin * 2));
        double height = Math.Min(window.Height, Math.Min(work.Height * WorkRatio, work.Height - Margin * 2));
        width = Math.Max(window.MinWidth, width);
        height = Math.Max(window.MinHeight, height);
        window.Width = width;
        window.Height = height;
        window.Left = work.Left + Math.Max(0, (work.Width - width) / 2);
        window.Top = work.Top + Math.Max(0, (work.Height - height) / 2);
    }

    /// <summary>关闭窗口时调用：最大化时记住还原后的尺寸，最小化忽略。</summary>
    public static void Save(Window window)
    {
        try
        {
            if (window.WindowState == WindowState.Minimized) return;
            Rect bounds = window.WindowState == WindowState.Maximized
                ? window.RestoreBounds
                : new Rect(window.Left, window.Top, window.Width, window.Height);
            if (!double.IsFinite(bounds.Left) || !double.IsFinite(bounds.Top) ||
                !double.IsFinite(bounds.Width) || !double.IsFinite(bounds.Height) ||
                bounds.Width <= 0 || bounds.Height <= 0)
            {
                return;
            }
            var state = new SavedPlacement
            {
                Left = bounds.Left,
                Top = bounds.Top,
                Width = bounds.Width,
                Height = bounds.Height,
                Maximized = window.WindowState == WindowState.Maximized,
            };
            string dir = SettingsStore.ConfigDirectory;
            Directory.CreateDirectory(dir);
            File.WriteAllText(PlacementPath, JsonSerializer.Serialize(state));
        }
        catch
        {
            // 窗口位置记忆失败不影响正常关闭
        }
    }

    private static SavedPlacement? Load()
    {
        try
        {
            string path = PlacementPath;
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<SavedPlacement>(json);
        }
        catch
        {
            return null;
        }
    }
}