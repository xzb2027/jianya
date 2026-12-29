using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;

namespace JianYa.Core.Services;

/// <summary>压缩完成后可选的哈希算法。</summary>
public enum HashAlgorithmKind
{
    Sha256,
    Sha512,
    Sha1,
    Md5,
}

/// <summary>单个最终输出文件（或分卷）的哈希结果；HashHex 为小写十六进制。</summary>
public sealed record FileHashResult(string FilePath, HashAlgorithmKind Algorithm, string HashHex)
{
    public string FileName => Path.GetFileName(FilePath);
    public string AlgorithmName => FileHashService.DisplayName(Algorithm);
}

/// <summary>
/// 文件哈希计算（流式读取、不把大文件整块读入内存、支持取消）。
/// 同时供「压缩完成后显示哈希」和分卷完整性复验使用。
/// </summary>
public static class FileHashService
{
    public const string DefaultKey = "SHA256";
    private const int BufferSize = 1 << 20;

    public static readonly HashAlgorithmKind[] All =
    {
        HashAlgorithmKind.Sha256,
        HashAlgorithmKind.Sha512,
        HashAlgorithmKind.Sha1,
        HashAlgorithmKind.Md5,
    };

    public static string Key(HashAlgorithmKind algorithm) => algorithm switch
    {
        HashAlgorithmKind.Sha256 => "SHA256",
        HashAlgorithmKind.Sha512 => "SHA512",
        HashAlgorithmKind.Sha1 => "SHA1",
        HashAlgorithmKind.Md5 => "MD5",
        _ => "SHA256",
    };

    public static string DisplayName(HashAlgorithmKind algorithm) => algorithm switch
    {
        HashAlgorithmKind.Sha256 => "SHA-256",
        HashAlgorithmKind.Sha512 => "SHA-512",
        HashAlgorithmKind.Sha1 => "SHA-1",
        HashAlgorithmKind.Md5 => "MD5",
        _ => "SHA-256",
    };

    /// <summary>给下拉框/提示用的简短说明。</summary>
    public static string Hint(HashAlgorithmKind algorithm) => algorithm switch
    {
        HashAlgorithmKind.Sha1 => "兼容旧校验，不推荐用于安全用途",
        HashAlgorithmKind.Md5 => "兼容旧校验，不推荐用于安全用途",
        _ => "推荐",
    };

    public static bool TryParse(string? key, out HashAlgorithmKind algorithm)
    {
        string normalized = (key ?? string.Empty).Trim().Replace("-", string.Empty).Replace("_", string.Empty).ToUpperInvariant();
        switch (normalized)
        {
            case "SHA256": algorithm = HashAlgorithmKind.Sha256; return true;
            case "SHA512": algorithm = HashAlgorithmKind.Sha512; return true;
            case "SHA1": algorithm = HashAlgorithmKind.Sha1; return true;
            case "MD5": algorithm = HashAlgorithmKind.Md5; return true;
            default: algorithm = HashAlgorithmKind.Sha256; return false;
        }
    }

    public static string? NormalizeKey(string? key)
    {
        if (string.IsNullOrWhiteSpace(key)) return DefaultKey;
        return TryParse(key, out HashAlgorithmKind parsed) ? Key(parsed) : null;
    }

    /// <summary>计算单个文件的哈希。</summary>
    public static FileHashResult Compute(string filePath, HashAlgorithmKind algorithm, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath)) throw new ArgumentException("文件路径不能为空。", nameof(filePath));
        return new FileHashResult(filePath, algorithm, ComputeHashHex(new[] { filePath }, algorithm, cancellationToken));
    }

    /// <summary>按顺序逐个文件计算哈希（分卷用于逐卷显示）。</summary>
    public static IReadOnlyList<FileHashResult> ComputeMany(IEnumerable<string> filePaths, HashAlgorithmKind algorithm,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        var results = new List<FileHashResult>();
        foreach (string path in filePaths)
        {
            results.Add(Compute(path, algorithm, cancellationToken));
        }
        return results;
    }

    /// <summary>
    /// 把多个文件按顺序拼接成一个流后计算哈希（分卷复验用：分卷顺序拼接应等于切分前整包）。
    /// 不创建临时文件，只读一遍。
    /// </summary>
    public static string ComputeHashHex(IReadOnlyList<string> filePaths, HashAlgorithmKind algorithm,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(filePaths);
        using IncrementalHash hasher = IncrementalHash.CreateHash(AlgorithmName(algorithm));
        byte[] buffer = new byte[BufferSize];
        foreach (string path in filePaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read,
                BufferSize, FileOptions.SequentialScan);
            int read;
            while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                hasher.AppendData(buffer, 0, read);
            }
        }
        return Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();
    }

    public static string ComputeSha256Hex(string filePath, CancellationToken cancellationToken = default)
        => ComputeHashHex(new[] { filePath }, HashAlgorithmKind.Sha256, cancellationToken);

    private static HashAlgorithmName AlgorithmName(HashAlgorithmKind algorithm) => algorithm switch
    {
        HashAlgorithmKind.Sha256 => HashAlgorithmName.SHA256,
        HashAlgorithmKind.Sha512 => HashAlgorithmName.SHA512,
        HashAlgorithmKind.Sha1 => HashAlgorithmName.SHA1,
        HashAlgorithmKind.Md5 => HashAlgorithmName.MD5,
        _ => HashAlgorithmName.SHA256,
    };
}