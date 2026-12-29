using System;
using System.Collections.Generic;

namespace JianYa.App.Services;

/// <summary>
/// 第一层：色值池（老版简记 7 套原色，只放原始色号，不直接被控件或主题表以外的代码使用）。
/// 第二层见 <see cref="ThemeManager"/> 的 ThemeSpec：只引用这里的色号键，不写死颜色。
/// 第三层是控件样式：通过 DynamicResource 读取主题表映射出的语义画刷。
/// </summary>
public static class Palette
{
    private static readonly Dictionary<string, string> Raw = new(StringComparer.OrdinalIgnoreCase)
    {
        // 纯净素白
        ["white.ui-bg"] = "#ffffff",
        ["white.ui-fg"] = "#1f2430",
        ["white.ui-border"] = "#d8dfe8",
        ["white.ui-btn-bg"] = "#ffffff",
        ["white.ui-btn-hover"] = "#eef4fb",
        ["white.outline-active"] = "#d9e7f5",
        ["white.toolbar-bg"] = "#f4f8fc",
        ["white.statusbar-bg"] = "#eef3f9",
        ["white.accent"] = "#2f699e",
        ["white.btn-pri-fg"] = "#ffffff",
        ["white.btn-bd"] = "#b8c6d8",
        // 护眼米黄
        ["yellow.ui-bg"] = "#f6f2e7",
        ["yellow.ui-fg"] = "#2b2a26",
        ["yellow.ui-border"] = "#d5ccb6",
        ["yellow.ui-btn-bg"] = "#fcfaf4",
        ["yellow.ui-btn-hover"] = "#e9e2cf",
        ["yellow.outline-active"] = "#dfd5bc",
        ["yellow.toolbar-bg"] = "#f0ebdc",
        ["yellow.statusbar-bg"] = "#ece5d4",
        ["yellow.accent"] = "#7a3f24",
        ["yellow.btn-pri-fg"] = "#ffffff",
        ["yellow.btn-bd"] = "#c9c1aa",
        // 淡豆沙绿
        ["green.ui-bg"] = "#eaf1e6",
        ["green.ui-fg"] = "#2a3a2c",
        ["green.ui-border"] = "#c4d6bf",
        ["green.ui-btn-bg"] = "#f3f8f0",
        ["green.ui-btn-hover"] = "#dcead6",
        ["green.outline-active"] = "#cfe3c7",
        ["green.toolbar-bg"] = "#e2ecdc",
        ["green.statusbar-bg"] = "#dbe7d4",
        ["green.accent"] = "#9c3d2b",
        ["green.btn-pri-fg"] = "#ffffff",
        ["green.btn-bd"] = "#b6cdae",
        // 淡中国红
        ["chinared.ui-bg"] = "#f7efea",
        ["chinared.ui-fg"] = "#3a2622",
        ["chinared.ui-border"] = "#dcc7bd",
        ["chinared.ui-btn-bg"] = "#fdf7f3",
        ["chinared.ui-btn-hover"] = "#f0ded3",
        ["chinared.outline-active"] = "#e9cfc1",
        ["chinared.toolbar-bg"] = "#f2e2d9",
        ["chinared.statusbar-bg"] = "#ecd9cd",
        ["chinared.accent"] = "#a63a2e",
        ["chinared.btn-pri-fg"] = "#ffffff",
        ["chinared.btn-bd"] = "#d3b3a2",
        // 沉敛暗紫
        ["purple.ui-bg"] = "#262230",
        ["purple.ui-fg"] = "#e0dae8",
        ["purple.ui-border"] = "#3d3649",
        ["purple.ui-btn-bg"] = "#322c3e",
        ["purple.ui-btn-hover"] = "#413a50",
        ["purple.outline-active"] = "#39314a",
        ["purple.toolbar-bg"] = "#2b2636",
        ["purple.statusbar-bg"] = "#241f2e",
        ["purple.accent"] = "#a98cc9",
        ["purple.btn-pri-fg"] = "#1d1925",
        ["purple.btn-bd"] = "#4d435c",
        // 深邃暗黑
        ["black.ui-bg"] = "#16161a",
        ["black.ui-fg"] = "#e4e4ea",
        ["black.ui-border"] = "#2b2b34",
        ["black.ui-btn-bg"] = "#202027",
        ["black.ui-btn-hover"] = "#2a2a33",
        ["black.outline-active"] = "#1f1f26",
        ["black.toolbar-bg"] = "#1b1b20",
        ["black.statusbar-bg"] = "#131317",
        ["black.accent"] = "#5e6ad2",
        ["black.btn-pri-fg"] = "#ffffff",
        ["black.btn-bd"] = "#34343e",
        // 墨绿护眼
        ["inkgreen.ui-bg"] = "#1a2620",
        ["inkgreen.ui-fg"] = "#d4e4d8",
        ["inkgreen.ui-border"] = "#31473b",
        ["inkgreen.ui-btn-bg"] = "#24342b",
        ["inkgreen.ui-btn-hover"] = "#30453a",
        ["inkgreen.outline-active"] = "#2c4035",
        ["inkgreen.toolbar-bg"] = "#22312a",
        ["inkgreen.statusbar-bg"] = "#1c2a23",
        ["inkgreen.accent"] = "#7fc49a",
        ["inkgreen.btn-pri-fg"] = "#0f1a13",
        ["inkgreen.btn-bd"] = "#3d5548",
        // 密码强度 / 通用语义色
        ["shared.pass-weak.light"] = "#c42b1c", ["shared.pass-weak.dark"] = "#ff6b6b",
        ["shared.pass-medium.light"] = "#b86e00", ["shared.pass-medium.dark"] = "#ffb64d",
        ["shared.pass-strong.light"] = "#2da44e", ["shared.pass-strong.dark"] = "#5fd77a",
        ["shared.pass-very-strong.light"] = "#107c10", ["shared.pass-very-strong.dark"] = "#35c759",
    };

    public static string Get(string key) => Raw.TryGetValue(key, out string? value) ? value : "#000000";
}
