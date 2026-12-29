using System;
using System.Runtime.InteropServices;

namespace JianYa.Core.Interop;

/// <summary>
/// JianYa.Native.dll 的 P/Invoke 声明。
/// 结构体布局、常量、回调签名必须与 native/include/jianya_bridge.h 一致；
/// 修改任一侧都要同步另一侧并递增 ABI 版本号。
/// </summary>
internal static class Native
{
    private const string DllName = "JianYa.Native.dll";

    /// <summary>与 jianya_bridge.h 的 JY_ABI_VERSION 对应。</summary>
    public const int AbiVersion = 2;

    // 返回码（JY_OK / JY_CANCELLED / JY_PARTIAL / JY_ERR_*）
    public const int JY_OK = 0;
    public const int JY_CANCELLED = 1;
    public const int JY_PARTIAL = 2;
    public const int JY_ERR_INVALID_ARG = -1;
    public const int JY_ERR_NOT_INITIALIZED = -2;
    public const int JY_ERR_LOAD_LIBRARY = -3;
    public const int JY_ERR_IO = -4;
    public const int JY_ERR_OPEN = -5;
    public const int JY_ERR_PASSWORD_REQUIRED = -6;
    public const int JY_ERR_WRONG_PASSWORD = -7;
    public const int JY_ERR_OPERATION = -8;
    public const int JY_ERR_INTERNAL = -9;

    /// <summary>对应 C 的 JYEntry。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct Entry
    {
        public uint Index;
        public int IsDirectory;
        public int IsEncrypted;
        public int IsAnti;
        public int HasCrc;
        public uint Crc;
        public ulong Size;
        public ulong PackedSize;
        public ulong ModifiedFileTime;
        public uint Attributes;
        public IntPtr Path;
        public IntPtr Method;
    }

    /// <summary>对应 C 的 JYArchiveInfo。</summary>
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct ArchiveInfo
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string Format;
        public ulong PhysicalSize;
        public ulong HeadersSize;
        public ulong TotalSize;
        public uint ItemCount;
        public int IsSolid;
        public int IsEncrypted;
        public int Reserved;
    }

    /// <summary>对应 C 的 JYCreateItem（字符串由调用方手动分配非托管内存）。</summary>
    [StructLayout(LayoutKind.Sequential)]
    public struct CreateItem
    {
        public IntPtr DiskPath;
        public IntPtr ArcPath;
        public int IsDir;
    }

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void EntryCallback(IntPtr user, IntPtr entry);

    /// <summary>返回非 0 继续，返回 0 取消。</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int ProgressCallback(IntPtr user, ulong completed, ulong total, IntPtr currentPath);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate void ItemResultCallback(IntPtr user, uint index, IntPtr path, int result);

    /// <summary>覆盖冲突询问（JY_OVERWRITE_ASK）：返回 0 覆盖 / 1 跳过 / 2 重命名 / 3 取消。</summary>
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    public delegate int ConflictCallback(IntPtr user, IntPtr targetPath, ulong existingSize, ulong existingMtime,
        ulong entrySize, ulong entryMtime);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true)]
    public static extern int jy_abi_version();

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int jy_init(
        [MarshalAs(UnmanagedType.LPWStr)] string sevenZipDllPath,
        [Out] char[] error,
        int errorCapacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int jy_list(
        [MarshalAs(UnmanagedType.LPWStr)] string archivePath,
        [MarshalAs(UnmanagedType.LPWStr)] string? password,
        out ArchiveInfo info,
        EntryCallback? onEntry,
        IntPtr user,
        [Out] char[] error,
        int errorCapacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int jy_extract2(
        [MarshalAs(UnmanagedType.LPWStr)] string archivePath,
        [In] uint[]? indices,
        uint count,
        [MarshalAs(UnmanagedType.LPWStr)] string outDirectory,
        [MarshalAs(UnmanagedType.LPWStr)] string? password,
        int overwriteMode,
        int keepDirectoryStructure,
        int safeWrite,
        ProgressCallback? onProgress,
        ItemResultCallback? onItemResult,
        IntPtr user,
        [Out] char[] error,
        int errorCapacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int jy_extract3(
        [MarshalAs(UnmanagedType.LPWStr)] string archivePath,
        [In] uint[]? indices,
        uint count,
        [MarshalAs(UnmanagedType.LPWStr)] string outDirectory,
        [MarshalAs(UnmanagedType.LPWStr)] string? password,
        int overwriteMode,
        int keepDirectoryStructure,
        int safeWrite,
        ProgressCallback? onProgress,
        ItemResultCallback? onItemResult,
        ConflictCallback? onConflict,
        IntPtr user,
        [Out] char[] error,
        int errorCapacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int jy_test(
        [MarshalAs(UnmanagedType.LPWStr)] string archivePath,
        [In] uint[]? indices,
        uint count,
        [MarshalAs(UnmanagedType.LPWStr)] string? password,
        ProgressCallback? onProgress,
        ItemResultCallback? onItemResult,
        IntPtr user,
        [Out] char[] error,
        int errorCapacity);

    [DllImport(DllName, CallingConvention = CallingConvention.Cdecl, ExactSpelling = true, CharSet = CharSet.Unicode)]
    public static extern int jy_create(
        [MarshalAs(UnmanagedType.LPWStr)] string outPath,
        [MarshalAs(UnmanagedType.LPWStr)] string format,
        int level,
        [MarshalAs(UnmanagedType.LPWStr)] string? password,
        int encryptNames,
        [In] CreateItem[] items,
        uint itemCount,
        ProgressCallback? onProgress,
        ItemResultCallback? onItemResult,
        IntPtr user,
        [Out] char[] error,
        int errorCapacity);

    /// <summary>把原生 UTF-16 错误缓冲区转成字符串（遇到 NUL 截止）。</summary>
    public static string ReadError(char[] buffer)
    {
        int length = Array.IndexOf(buffer, '\0');
        if (length < 0) length = buffer.Length;
        return length == 0 ? string.Empty : new string(buffer, 0, length);
    }
}