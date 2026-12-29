using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using Microsoft.Win32;

namespace JianYa.App.Services;

/// <summary>
/// 第二层：主题表。使用老版简记的 7 套原色（纯净素白 / 护眼米黄 / 淡豆沙绿 / 淡中国红 / 沉敛暗紫 / 深邃暗黑 / 墨绿护眼）+ 跟随系统。
/// ThemeSpec 只保存色值池里的键名，不直接写颜色；应用主题时再映射成 DynamicResource 语义画刷供控件使用。
/// 模态进度条使用当前主题的强调色（accent）生成上亮下深的实体渐变。
/// </summary>
public static class ThemeManager
{
    private sealed record ThemeSpec(
        string Key,
        string Label,
        bool IsDark,
        string Bg,
        string Fg,
        string Border,
        string Surface,
        string Hover,
        string Pressed,
        string Toolbar,
        string Status,
        string Accent,
        string AccentText,
        string ControlBorder);

    private static bool _initialized;
    private static string _mode = "system";

    public static bool IsDark { get; private set; }
    public static string CurrentMode => _mode;

    /// <summary>主题表：每个键都指向 Palette 色值池中的原始色号。</summary>
    private static readonly Dictionary<string, ThemeSpec> Specs = new(StringComparer.OrdinalIgnoreCase)
    {
        ["white"] = new("white", "纯净素白", false,
            "white.ui-bg", "white.ui-fg", "white.ui-border", "white.ui-btn-bg", "white.ui-btn-hover",
            "white.outline-active", "white.toolbar-bg", "white.statusbar-bg", "white.accent", "white.btn-pri-fg", "white.btn-bd"),
        ["yellow"] = new("yellow", "护眼米黄", false,
            "yellow.ui-bg", "yellow.ui-fg", "yellow.ui-border", "yellow.ui-btn-bg", "yellow.ui-btn-hover",
            "yellow.outline-active", "yellow.toolbar-bg", "yellow.statusbar-bg", "yellow.accent", "yellow.btn-pri-fg", "yellow.btn-bd"),
        ["green"] = new("green", "淡豆沙绿", false,
            "green.ui-bg", "green.ui-fg", "green.ui-border", "green.ui-btn-bg", "green.ui-btn-hover",
            "green.outline-active", "green.toolbar-bg", "green.statusbar-bg", "green.accent", "green.btn-pri-fg", "green.btn-bd"),
        ["chinared"] = new("chinared", "淡中国红", false,
            "chinared.ui-bg", "chinared.ui-fg", "chinared.ui-border", "chinared.ui-btn-bg", "chinared.ui-btn-hover",
            "chinared.outline-active", "chinared.toolbar-bg", "chinared.statusbar-bg", "chinared.accent", "chinared.btn-pri-fg", "chinared.btn-bd"),
        ["purple"] = new("purple", "沉敛暗紫", true,
            "purple.ui-bg", "purple.ui-fg", "purple.ui-border", "purple.ui-btn-bg", "purple.ui-btn-hover",
            "purple.outline-active", "purple.toolbar-bg", "purple.statusbar-bg", "purple.accent", "purple.btn-pri-fg", "purple.btn-bd"),
        ["black"] = new("black", "深邃暗黑", true,
            "black.ui-bg", "black.ui-fg", "black.ui-border", "black.ui-btn-bg", "black.ui-btn-hover",
            "black.outline-active", "black.toolbar-bg", "black.statusbar-bg", "black.accent", "black.btn-pri-fg", "black.btn-bd"),
        ["inkgreen"] = new("inkgreen", "墨绿护眼", true,
            "inkgreen.ui-bg", "inkgreen.ui-fg", "inkgreen.ui-border", "inkgreen.ui-btn-bg", "inkgreen.ui-btn-hover",
            "inkgreen.outline-active", "inkgreen.toolbar-bg", "inkgreen.statusbar-bg", "inkgreen.accent", "inkgreen.btn-pri-fg", "inkgreen.btn-bd"),
    };

    private static readonly string[] CardOrder =
    {
        "white", "yellow", "green", "chinared", "purple", "black", "inkgreen",
    };

    private static readonly (string Key, string LightKey, string DarkKey)[] PassPalette =
    {
        ("Brush.PassWeak", "shared.pass-weak.light", "shared.pass-weak.dark"),
        ("Brush.PassMedium", "shared.pass-medium.light", "shared.pass-medium.dark"),
        ("Brush.PassStrong", "shared.pass-strong.light", "shared.pass-strong.dark"),
        ("Brush.PassVeryStrong", "shared.pass-very-strong.light", "shared.pass-very-strong.dark"),
    };

    private const int DwmwaUseImmersiveDarkMode = 20;
    private const int DwmwaUseImmersiveDarkModeBefore20H1 = 19;

    [DllImport("dwmapi.dll")]
    private static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

    public static void Initialize()
    {
        if (_initialized) return;
        _initialized = true;
        SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
        // 所有窗口加载完成后自动套用暗色标题栏（对话框同样生效）
        EventManager.RegisterClassHandler(
            typeof(Window), FrameworkElement.LoadedEvent, new RoutedEventHandler(OnWindowLoaded), handledEventsToo: true);
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.Color) return;
        Application? app = Application.Current;
        if (app == null) return;
        app.Dispatcher.BeginInvoke(new Action(() =>
        {
            if (_mode == "system") Apply("system");
        }));
    }

    private static void OnWindowLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is Window window) ApplyTitleBar(window, IsDark);
    }

    /// <summary>
    /// 套用主题：system / white / yellow / green / chinared / purple / black / inkgreen。
    /// 兼容旧设置值 light（按纯净素白）和 dark（按深邃暗黑）；follow 视作 system。
    /// </summary>
    public static void Apply(string? mode)
    {
        _mode = NormalizeMode(mode);
        ThemeSpec spec = ResolveSpec(_mode);
        IsDark = spec.IsDark;
        ApplyPalette(spec);

        Application? app = Application.Current;
        if (app != null)
        {
            foreach (Window window in app.Windows) ApplyTitleBar(window, spec.IsDark);
        }
    }

    public static string NormalizeMode(string? mode)
    {
        string key = (mode ?? string.Empty).Trim().ToLowerInvariant();
        if (key == "light") return "white";
        if (key == "dark") return "black";
        if (key == "follow") return "system";
        if (key == "system" || Specs.ContainsKey(key)) return key;
        return "system";
    }

    private static ThemeSpec ResolveSpec(string mode)
    {
        if (mode == "system")
            return IsSystemDark() ? Specs["black"] : Specs["white"];
        return Specs.TryGetValue(mode, out ThemeSpec? spec) ? spec : Specs["white"];
    }

    private static bool IsSystemDark()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int value) return value == 0;
        }
        catch { }
        return false;
    }

    /// <summary>第三层：把主题表映射成应用级语义画刷，控件通过 DynamicResource 读取。</summary>
    private static void ApplyPalette(ThemeSpec spec)
    {
        Application? app = Application.Current;
        if (app == null) return;
        ResourceDictionary resources = app.Resources;

        Color bg = ParseColor(Palette.Get(spec.Bg));
        Color fg = ParseColor(Palette.Get(spec.Fg));
        Color border = ParseColor(Palette.Get(spec.Border));
        Color surface = ParseColor(Palette.Get(spec.Surface));
        Color accent = ParseColor(Palette.Get(spec.Accent));
        Color accentText = ParseColor(Palette.Get(spec.AccentText));
        bool dark = spec.IsDark;

        SetBrush(resources, "Brush.Surface", surface);
        SetBrush(resources, "Brush.Chrome", ParseColor(Palette.Get(spec.Toolbar)));
        SetBrush(resources, "Brush.Text", fg);
        SetBrush(resources, "Brush.TextMuted", Mix(fg, surface, dark ? 0.30 : 0.40));
        SetBrush(resources, "Brush.TextFaint", Mix(fg, surface, dark ? 0.50 : 0.58));
        SetBrush(resources, "Brush.Line", border);
        SetBrush(resources, "Brush.ControlLine", ParseColor(Palette.Get(spec.ControlBorder)));
        SetBrush(resources, "Brush.Hover", ParseColor(Palette.Get(spec.Hover)));
        SetBrush(resources, "Brush.Pressed", ParseColor(Palette.Get(spec.Pressed)));
        SetBrush(resources, "Brush.Selected", accent);
        SetBrush(resources, "Brush.SelectedText", accentText);
        SetBrush(resources, "Brush.Disabled", Mix(fg, surface, dark ? 0.58 : 0.52));

        // 模态进度条：填充柱和边框全部由主题强调色推导
        SetBrush(resources, "Brush.ProgressFill", accent);
        SetBrush(resources, "Brush.ProgressBorder", Mix(border, fg, 0.18));
        SetBrush(resources, "Brush.ProgressFillBorder", Mix(accent, Colors.Black, dark ? 0.22 : 0.30));
        SetBrush(resources, "Brush.ProgressBevelLight", Mix(surface, Colors.White, dark ? 0.12 : 0.72));
        SetBrush(resources, "Brush.ProgressBevelDark", Mix(surface, Colors.Black, dark ? 0.55 : 0.12));
        // 扁平进度条的凹槽底色：与旧的凹槽渐变首色完全同值（亮色就是画布压暗 10%），换样式不让颜色变
        SetBrush(resources, "Brush.ProgressTrackFlat", Mix(surface, Colors.Black, dark ? 0.35 : 0.10));

        foreach (var (key, lightKey, darkKey) in PassPalette)
        {
            resources[key] = new SolidColorBrush(ParseColor(Palette.Get(dark ? darkKey : lightKey)));
        }

        ApplyProgressBrushes(resources, spec, surface, accent, dark);

        // 系统高亮色跟随主题强调色（文本框选区等仍沿用系统模板的控件）
        resources[SystemColors.HighlightBrushKey] = new SolidColorBrush(accent);
        resources[SystemColors.HighlightTextBrushKey] = new SolidColorBrush(accentText);
        resources[SystemColors.InactiveSelectionHighlightBrushKey] = new SolidColorBrush(Mix(accent, surface, 0.72));
        resources[SystemColors.InactiveSelectionHighlightTextBrushKey] = new SolidColorBrush(fg);
    }

    private static void SetBrush(ResourceDictionary resources, string key, Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        resources[key] = brush;
    }

    /// <summary>给设置页主题窗口预览卡片提供各主题的画刷快照（不改变当前主题）。</summary>
    public static IReadOnlyList<ThemeCardItem> GetThemeCards()
    {
        ThemeSpec light = Specs["white"];
        ThemeSpec dark = Specs["black"];
        var list = new List<ThemeCardItem>
        {
            BuildCard("system", "跟随系统", true, false, light, dark),
        };
        foreach (string key in CardOrder)
        {
            ThemeSpec spec = Specs[key];
            list.Add(BuildCard(spec.Key, spec.Label, false, spec.IsDark, spec, spec));
        }
        return list;
    }

    private static ThemeCardItem BuildCard(string key, string label, bool isFollow, bool isDark, ThemeSpec main, ThemeSpec alt)
    {
        return new ThemeCardItem
        {
            Key = key,
            Label = label,
            IsFollow = isFollow,
            IsDark = isDark,
            BgBrush = BrushOf(main.Bg),
            ChromeBrush = BrushOf(main.Toolbar),
            StatusBrush = BrushOf(main.Status),
            FgBrush = BrushOf(main.Fg),
            BorderBrush = BrushOf(main.Border),
            AccentBrush = BrushOf(main.Accent),
            AccentTextBrush = BrushOf(main.AccentText),
            SurfaceBrush = BrushOf(main.Surface),
            AltBgBrush = BrushOf(alt.Bg),
            AltChromeBrush = BrushOf(alt.Toolbar),
            AltStatusBrush = BrushOf(alt.Status),
            AltFgBrush = BrushOf(alt.Fg),
            AltBorderBrush = BrushOf(alt.Border),
            AltAccentBrush = BrushOf(alt.Accent),
            AltAccentTextBrush = BrushOf(alt.AccentText),
            AltSurfaceBrush = BrushOf(alt.Surface),
        };
    }

    private static SolidColorBrush BrushOf(string paletteKey)
    {
        var brush = new SolidColorBrush(ParseColor(Palette.Get(paletteKey)));
        brush.Freeze();
        return brush;
    }

    private static Color ParseColor(string hex)
    {
        string text = hex.StartsWith('#') ? hex.Substring(1) : hex;
        if (text.Length == 6) text = "FF" + text;
        uint value = Convert.ToUInt32(text, 16);
        return Color.FromArgb(
            (byte)(value >> 24),
            (byte)(value >> 16),
            (byte)(value >> 8),
            (byte)value);
    }

    private static Color Mix(Color from, Color to, double amount)
    {
        amount = Math.Clamp(amount, 0.0, 1.0);
        return Color.FromArgb(
            255,
            (byte)Math.Round(from.R + (to.R - from.R) * amount),
            (byte)Math.Round(from.G + (to.G - from.G) * amount),
            (byte)Math.Round(from.B + (to.B - from.B) * amount));
    }

    /// <summary>进度条实体感渐变：凹槽（上暗下亮）、强调色填充柱（上亮下深）、上高光、下阴影。</summary>
    private static void ApplyProgressBrushes(ResourceDictionary resources, ThemeSpec spec, Color bg, Color accent, bool dark)
    {
        resources["Brush.ProgressTrackGradient"] = MakeVerticalGradient(new[]
        {
            (0.0, Mix(bg, Colors.Black, dark ? 0.35 : 0.10)),
            (0.35, Mix(bg, Colors.Black, dark ? 0.18 : 0.03)),
            (1.0, Mix(bg, Colors.White, dark ? 0.10 : 0.55)),
        });

        Color fillTop = Mix(accent, Colors.White, dark ? 0.28 : 0.38);
        Color fillUpper = Mix(accent, Colors.White, dark ? 0.10 : 0.18);
        Color fillBottom = Mix(accent, Colors.Black, dark ? 0.28 : 0.30);
        resources["Brush.ProgressFillGradient"] = MakeVerticalGradient(new[]
        {
            (0.0, fillTop),
            (0.42, fillUpper),
            (0.55, accent),
            (1.0, fillBottom),
        });

        Color glossTop = dark ? Color.FromArgb(0x66, 255, 255, 255) : Color.FromArgb(0xA6, 255, 255, 255);
        Color glossMid = dark ? Color.FromArgb(0x14, 255, 255, 255) : Color.FromArgb(0x22, 255, 255, 255);
        Color glossBottom = Color.FromArgb(0x00, 255, 255, 255);
        resources["Brush.ProgressGlossGradient"] = MakeVerticalGradient(new[]
        {
            (0.0, glossTop),
            (0.55, glossMid),
            (1.0, glossBottom),
        });

        Color shadeBottom = dark ? Color.FromArgb(0x55, 0, 0, 0) : Color.FromArgb(0x33, 0, 0, 0);
        resources["Brush.ProgressShadeGradient"] = MakeVerticalGradient(new[]
        {
            (0.0, Color.FromArgb(0x00, 0, 0, 0)),
            (1.0, shadeBottom),
        });
    }

    private static LinearGradientBrush MakeVerticalGradient((double Offset, Color Color)[] stops)
    {
        var brush = new LinearGradientBrush
        {
            StartPoint = new Point(0, 0),
            EndPoint = new Point(0, 1),
        };
        foreach (var (offset, color) in stops)
        {
            brush.GradientStops.Add(new GradientStop(color, offset));
        }
        brush.Freeze();
        return brush;
    }

    public static void ApplyTitleBar(Window window, bool dark)
    {
        IntPtr hwnd = new WindowInteropHelper(window).Handle;
        if (hwnd == IntPtr.Zero) return;
        int value = dark ? 1 : 0;
        try
        {
            if (DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkMode, ref value, sizeof(int)) != 0)
            {
                DwmSetWindowAttribute(hwnd, DwmwaUseImmersiveDarkModeBefore20H1, ref value, sizeof(int));
            }
        }
        catch { }
    }
}

/// <summary>设置页主题窗口预览卡片的数据项（第三层只绑定这里给出的画刷）。</summary>
public sealed class ThemeCardItem
{
    public string Key { get; init; } = "";
    public string Label { get; init; } = "";
    public bool IsFollow { get; init; }
    public bool IsDark { get; init; }
    public Brush BgBrush { get; init; } = Brushes.Transparent;
    public Brush ChromeBrush { get; init; } = Brushes.Transparent;
    public Brush StatusBrush { get; init; } = Brushes.Transparent;
    public Brush FgBrush { get; init; } = Brushes.Transparent;
    public Brush BorderBrush { get; init; } = Brushes.Transparent;
    public Brush AccentBrush { get; init; } = Brushes.Transparent;
    public Brush AccentTextBrush { get; init; } = Brushes.Transparent;
    public Brush SurfaceBrush { get; init; } = Brushes.Transparent;
    public Brush AltBgBrush { get; init; } = Brushes.Transparent;
    public Brush AltChromeBrush { get; init; } = Brushes.Transparent;
    public Brush AltStatusBrush { get; init; } = Brushes.Transparent;
    public Brush AltFgBrush { get; init; } = Brushes.Transparent;
    public Brush AltBorderBrush { get; init; } = Brushes.Transparent;
    public Brush AltAccentBrush { get; init; } = Brushes.Transparent;
    public Brush AltAccentTextBrush { get; init; } = Brushes.Transparent;
    public Brush AltSurfaceBrush { get; init; } = Brushes.Transparent;
}