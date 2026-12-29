using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;

namespace JianYa.Core.Services;

/// <summary>分卷读取句柄：Path 是真正喂给 7z.dll 的路径；TempFile 非空时在 Dispose 删除。</summary>
public sealed class VolumeReadHandle : IDisposable
{
    public VolumeReadHandle(string path, string? tempFile)
    {
        Path = path;
        TempFile = tempFile;
    }

    public string Path { get; }
    public string? TempFile { get; }

    public void Dispose()
    {
        if (TempFile != null)
        {
            try { if (File.Exists(TempFile)) File.Delete(TempFile); } catch { /* 临时文件清理失败不打断主流程 */ }
        }
    }
}

/// <summary>
/// 分卷处理。7-Zip 的分卷由客户端负责：7z.dll 单个处理器不直接读 .001/.002…，
/// 所以读取前把连续分卷合并到同目录临时文件；压缩成功后把成品按字节切成 .001/.002…。
/// 全程只在压缩包所在目录写文件，不碰 C 盘临时目录。
/// </summary>
public static class VolumeService
{
    public const string FirstVolumeSuffix = ".001";

    public static bool IsFirstVolume(string path) =>
        path.EndsWith(FirstVolumeSuffix, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// 返回压缩包对应的全部分卷路径：普通文件返回自身；.001 分卷返回连续存在的 .001/.002/…；
    /// 用于「解压并删除」时一次性回收整组分卷，避免只删掉 .001 留下无法使用的 .002+。
    /// </summary>
    public static IReadOnlyList<string> GetVolumeParts(string archivePath)
    {
        var parts = new List<string>();
        if (string.IsNullOrWhiteSpace(archivePath)) return parts;
        string full = Path.GetFullPath(archivePath);
        if (!IsFirstVolume(full))
        {
            if (File.Exists(full)) parts.Add(full);
            return parts;
        }
        if (!File.Exists(full)) return parts;
        parts.Add(full);
        string basePath = full.Substring(0, full.Length - FirstVolumeSuffix.Length);
        for (int index = 2; ; index++)
        {
            string part = basePath + "." + index.ToString("000");
            if (!File.Exists(part)) break;
            parts.Add(part);
        }
        return parts;
    }

    public static VolumeReadHandle PrepareForRead(string archivePath)
    {
        if (!IsFirstVolume(archivePath) || !File.Exists(archivePath))
            return new VolumeReadHandle(archivePath, null);

        string basePath = archivePath.Substring(0, archivePath.Length - FirstVolumeSuffix.Length);
        string temp = basePath + ".jyvol-" + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
        try
        {
            int index = 1;
            using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 16))
            {
                for (; ; index++)
                {
                    string part = basePath + "." + index.ToString("000");
                    if (!File.Exists(part)) break;
                    using var input = new FileStream(part, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 16);
                    input.CopyTo(output, 1 << 16);
                }
            }
            if (index == 1)
            {
                TryDelete(temp);
                throw new FileNotFoundException("找不到分卷文件：" + archivePath, archivePath);
            }
            return new VolumeReadHandle(temp, temp);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    /// <summary>
    /// 把已生成的完整压缩包切成 archivePath.001、.002…，成功后删除原文件。
    /// volumeBytes ≤ 0 时不做任何事。返回切出的分卷路径列表。
    /// 取消/失败时清理已切出的分卷，并把改名让位过的整包移回原路径，不留下半套分卷。
    /// </summary>
    public static IReadOnlyList<string> Split(string archivePath, long volumeBytes, CancellationToken cancellationToken = default)
    {
        var parts = new List<string>();
        if (volumeBytes <= 0) return parts;

        string originalFull = Path.GetFullPath(archivePath);
        string full = originalFull;
        // 目标已存在 .001 时不要整任务失败：把这次的分卷放到 "名字 (2).7z.001…" 去。
        string volumeBase = PickFreeVolumeBase(full);
        bool renamed = !string.Equals(volumeBase, full, StringComparison.OrdinalIgnoreCase);
        if (renamed)
        {
            File.Move(full, volumeBase);
            full = volumeBase;
        }
        string? currentPartPath = null;
        try
        {
            using (var input = new FileStream(full, FileMode.Open, FileAccess.Read, FileShare.Read, 1 << 20))
            {
                var buffer = new byte[1 << 20];
                int index = 1;
                long remaining = input.Length;
                while (remaining > 0 || index == 1)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string partPath = full + "." + index.ToString("000");
                    currentPartPath = partPath;
                    using (var output = new FileStream(partPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1 << 20))
                    {
                        long toWrite = Math.Min(volumeBytes, remaining);
                        while (toWrite > 0)
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            int want = (int)Math.Min(buffer.Length, toWrite);
                            int got = input.Read(buffer, 0, want);
                            if (got <= 0)
                                throw new EndOfStreamException("读取待切分压缩包失败：文件提前结束。");
                            output.Write(buffer, 0, got);
                            toWrite -= got;
                            remaining -= got;
                        }
                    }
                    parts.Add(partPath);
                    currentPartPath = null;
                    index++;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Delete(full);
            return parts;
        }
        catch
        {
            // 失败/取消时清掉已切出的分卷和写到一半的当前分卷；原压缩包保留（若已因重名让位改过名，尝试移回原路径）。
            foreach (var p in parts)
            {
                TryDelete(p);
            }
            if (currentPartPath != null)
            {
                TryDelete(currentPartPath);
            }
            if (renamed && File.Exists(full) && !File.Exists(originalFull))
            {
                try { File.Move(full, originalFull); } catch { /* 恢复旧名失败时保留让位后的整包，不丢数据 */ }
            }
            throw;
        }
    }

    /// <summary>
    /// 分卷完整性复验：按顺序读取全部分卷并计算 SHA-256，与切分前整包的 SHA-256 对比。
    /// 只读一遍分卷、不创建临时合并文件；不一致说明切分写出损坏，抛异常阻止后续删源。
    /// </summary>
    public static void VerifyVolumes(IReadOnlyList<string> parts, string expectedSha256Hex, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(parts);
        if (parts.Count == 0)
            throw new InvalidDataException("分卷切分结果为空。");
        foreach (string part in parts)
        {
            if (!File.Exists(part))
                throw new FileNotFoundException("找不到分卷文件：" + part, part);
        }
        string actual = FileHashService.ComputeHashHex(parts, HashAlgorithmKind.Sha256, cancellationToken);
        if (!string.Equals(actual, expectedSha256Hex, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("分卷完整性校验未通过：切分后的分卷拼接内容与压缩包原文件不一致。");
    }

    public static void TryDelete(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    /// <summary>找一个还没有 .001 分卷占用的基名：name.7z → name (2).7z → name (3).7z …</summary>
    private static string PickFreeVolumeBase(string archiveFull)
    {
        string candidate = archiveFull;
        string dir = Path.GetDirectoryName(archiveFull) ?? string.Empty;
        string stem = Path.GetFileNameWithoutExtension(archiveFull);
        string ext = Path.GetExtension(archiveFull);
        for (int n = 2; File.Exists(candidate + FirstVolumeSuffix) && n < 1000; n++)
        {
            candidate = Path.Combine(dir, stem + " (" + n + ")" + ext);
        }
        return candidate;
    }
}