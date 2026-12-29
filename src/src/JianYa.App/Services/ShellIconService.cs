using System;
using System.Collections.Generic;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace JianYa.App.Services;

/// <summary>
/// 通过 Windows Shell 取图标：和资源管理器一致，包内文件图标由系统按扩展名关联决定
/// （txt 显示记事本、exe 显示程序图标……），目录使用系统文件夹图标。
/// 支持 16 / 32 / 48 / 256 多种尺寸，供资源管理器风格的 8 种视图使用。
/// </summary>
internal static class ShellIconService
{
    private const uint SHGFI_ICON = 0x000000100;
    private const uint SHGFI_LARGEICON = 0x000000000;
    private const uint SHGFI_SMALLICON = 0x000000001;
    private const uint SHGFI_USEFILEATTRIBUTES = 0x000000010;
    private const uint SHGFI_SYSICONINDEX = 0x000004000;
    private const uint FILE_ATTRIBUTE_DIRECTORY = 0x00000010;
    private const uint FILE_ATTRIBUTE_NORMAL = 0x00000080;
    private const int SHIL_EXTRALARGE = 2;   // 48x48
    private const int SHIL_JUMBO = 4;        // 256x256 (Vista+)
    private const uint ILD_TRANSPARENT = 0x00000001;

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public IntPtr hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)]
        public string szTypeName;
    }

    [ComImport]
    [Guid("46EB5926-582E-4017-9FDF-E8998DAA0950")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IImageList
    {
        [PreserveSig] int Add(IntPtr hbmImage, IntPtr hbmMask, ref int pi);
        [PreserveSig] int ReplaceIcon(int i, IntPtr hicon, ref int pi);
        [PreserveSig] int SetOverlayImage(int iImage, int iOverlay);
        [PreserveSig] int Replace(int i, IntPtr hbmImage, IntPtr hbmMask);
        [PreserveSig] int AddMasked(IntPtr hbmImage, int crMask, ref int pi);
        [PreserveSig] int Draw(IntPtr pimldp);
        [PreserveSig] int Remove(int i);
        [PreserveSig] int GetIcon(int i, uint flags, out IntPtr picon);
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SHGetFileInfo(
        string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("shell32.dll")]
    private static extern int SHGetImageList(int iImageList, ref Guid riid, out IImageList? ppv);

    [DllImport("user32.dll")]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private static readonly Dictionary<string, ImageSource?> Cache = new(StringComparer.Ordinal);

    /// <summary>系统关联变化后清空缓存，下次取图标时重新向 Shell 查询。</summary>
    public static void ClearCache() => Cache.Clear();

    /// <summary>取条目的系统图标；size 支持 16 / 32 / 48 / 256（其他值按最近档位取）。失败返回 null。</summary>
    public static ImageSource? Get(bool isDirectory, string entryPath, int size)
    {
        string ext = isDirectory ? string.Empty : ExtensionKey(entryPath);
        string bucket = size <= 16 ? "s16" : size <= 32 ? "l32" : size <= 48 ? "xl48" : "j256";
        string key = (isDirectory ? "D|" : "F|") + ext + "|" + bucket;
        if (Cache.TryGetValue(key, out ImageSource? cached)) return cached;

        ImageSource? image = null;
        try
        {
            string probe = isDirectory ? "folder" : "file" + ext;
            uint attributes = isDirectory ? FILE_ATTRIBUTE_DIRECTORY : FILE_ATTRIBUTE_NORMAL;

            if (size <= 16)
            {
                image = LoadShellIcon(probe, attributes, small: true);
            }
            else if (size <= 32)
            {
                image = LoadShellIcon(probe, attributes, small: false);
            }
            else
            {
                image = LoadImageListIcon(probe, attributes, size <= 48 ? SHIL_EXTRALARGE : SHIL_JUMBO);
                if (image == null && size <= 48)
                {
                    image = LoadImageListIcon(probe, attributes, SHIL_JUMBO);
                }
                // 系统不支持大图标列表时回退到 32px 大图标
                image ??= LoadShellIcon(probe, attributes, small: false);
            }
        }
        catch
        {
            image = null;
        }

        Cache[key] = image;
        return image;
    }

    private static ImageSource? LoadShellIcon(string probe, uint attributes, bool small)
    {
        uint flags = SHGFI_ICON | SHGFI_USEFILEATTRIBUTES | (small ? SHGFI_SMALLICON : SHGFI_LARGEICON);
        var info = new SHFILEINFO();
        IntPtr result = SHGetFileInfo(probe, attributes, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(), flags);
        if (result == IntPtr.Zero || info.hIcon == IntPtr.Zero) return null;
        try
        {
            return ConvertIcon(info.hIcon);
        }
        finally
        {
            DestroyIcon(info.hIcon);
        }
    }

    private static ImageSource? LoadImageListIcon(string probe, uint attributes, int shil)
    {
        var info = new SHFILEINFO();
        IntPtr result = SHGetFileInfo(probe, attributes, ref info, (uint)Marshal.SizeOf<SHFILEINFO>(),
            SHGFI_SYSICONINDEX | SHGFI_USEFILEATTRIBUTES);
        if (result == IntPtr.Zero) return null;

        Guid iid = typeof(IImageList).GUID;
        IImageList? list = null;
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            int hr = SHGetImageList(shil, ref iid, out list);
            if (hr != 0 || list == null) return null;
            hr = list.GetIcon(info.iIcon, ILD_TRANSPARENT, out hIcon);
            if (hr != 0 || hIcon == IntPtr.Zero) return null;
            return ConvertIcon(hIcon);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hIcon != IntPtr.Zero) DestroyIcon(hIcon);
            if (list != null)
            {
                try { Marshal.ReleaseComObject(list); } catch { }
            }
        }
    }

    private static ImageSource ConvertIcon(IntPtr hIcon)
    {
        BitmapSource bmp = Imaging.CreateBitmapSourceFromHIcon(
            hIcon, Int32Rect.Empty, BitmapSizeOptions.FromEmptyOptions());
        bmp.Freeze();
        return bmp;
    }

    /// <summary>提取扩展名（含点，小写）；无扩展名返回空串，让系统给通用文件图标。</summary>
    private static string ExtensionKey(string entryPath)
    {
        string path = entryPath.TrimEnd('\\', '/');
        int slash = path.LastIndexOfAny(new[] { '\\', '/' });
        string name = slash >= 0 ? path.Substring(slash + 1) : path;
        int dot = name.LastIndexOf('.');
        if (dot <= 0 || dot == name.Length - 1) return string.Empty;
        return name.Substring(dot).ToLowerInvariant();
    }
}