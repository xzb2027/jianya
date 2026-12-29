using System;
using System.Collections.Generic;
using System.IO;
using System.Windows.Media.Imaging;

namespace JianYa.App.Services;

/// <summary>从程序目录 icons\ 加载图标（22 种格式独立彩色图标；应用主图标为白底双块「简」）。</summary>
internal static class AppIcons
{
    private static readonly Dictionary<string, BitmapSource?> Cache = new();

    public static BitmapSource? Load(string id, int size)
    {
        string key = id + "-" + size;
        if (Cache.TryGetValue(key, out var cached)) return cached;

        string path = Path.Combine(AppContext.BaseDirectory, "icons", id + "-" + size + ".png");
        BitmapSource? image = null;
        try
        {
            if (File.Exists(path))
            {
                var bmp = new BitmapImage();
                bmp.BeginInit();
                bmp.UriSource = new Uri(path, UriKind.Absolute);
                bmp.CacheOption = BitmapCacheOption.OnLoad;
                bmp.DecodePixelWidth = size;
                bmp.EndInit();
                bmp.Freeze();
                image = bmp;
            }
        }
        catch
        {
            image = null;
        }
        Cache[key] = image;
        return image;
    }

    public static string MainIconPath => Path.Combine(AppContext.BaseDirectory, "icons", "main.ico");
}