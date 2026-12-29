using System;
using System.Collections.Generic;
using System.Linq;

namespace JianYa.Core.Services;

/// <summary>密码强度等级：0 未设置 / 1 弱 / 2 中 / 3 强 / 4 很强。</summary>
public enum PasswordStrengthLevel
{
    None = 0,
    Weak = 1,
    Medium = 2,
    Strong = 3,
    VeryStrong = 4,
}

/// <summary>一次密码强度评估结果（供高级压缩页的强度条与提示文案使用）。</summary>
public sealed record PasswordStrengthResult(
    PasswordStrengthLevel Level,
    string Label,
    string Hint)
{
    /// <summary>四段强度条应点亮的段数（0..4）。</summary>
    public int FilledSegments => (int)Level;
}

/// <summary>
/// 密码强度评估（纯函数、无依赖）：按长度、字符种类给分，再对常见弱密码、
/// 纯数字、单字符重复、连续序列做降级，输出 4 档中文提示。
/// 仅用于界面提示，不限制用户使用弱密码。
/// </summary>
public static class PasswordStrength
{
    private static readonly string[] CommonFragments =
    {
        "123456", "12345678", "123456789", "1234567890", "111111", "000000", "888888", "666666",
        "password", "passwd", "qwerty", "abc123", "admin", "letmein", "iloveyou", "welcome",
        "woaini", "5201314", "112233", "654321", "asdfgh", "zxcvbn",
    };

    public static PasswordStrengthResult Evaluate(string? password)
    {
        if (string.IsNullOrEmpty(password))
        {
            return new PasswordStrengthResult(PasswordStrengthLevel.None, "未设置",
                "未设置密码（不会加密）；输入密码后显示强度提示。");
        }

        int length = password.Length;
        bool hasLower = password.Any(c => c >= 'a' && c <= 'z');
        bool hasUpper = password.Any(c => c >= 'A' && c <= 'Z');
        bool hasDigit = password.Any(c => c >= '0' && c <= '9');
        bool hasSymbol = password.Any(c => !char.IsLetterOrDigit(c));
        int classes = (hasLower ? 1 : 0) + (hasUpper ? 1 : 0) + (hasDigit ? 1 : 0) + (hasSymbol ? 1 : 0);
        bool onlyDigits = hasDigit && classes == 1;
        bool onlyLetters = (hasLower || hasUpper) && !hasDigit && !hasSymbol;

        int score = 0;
        if (length >= 6) score++;
        if (length >= 10) score++;
        if (length >= 14) score++;
        score += Math.Min(2, Math.Max(0, classes - 1));

        string lower = password.ToLowerInvariant();
        bool common = CommonFragments.Any(f => lower.Contains(f, StringComparison.Ordinal));
        bool repeated = IsSingleRepeatedChar(password);
        bool sequence = HasSequentialRun(lower, 4);

        if (length < 6) score = 1;
        if (common) score -= 2;
        if (repeated) score -= 2;
        if (sequence) score -= 1;
        if (onlyDigits) score = Math.Min(score, length >= 10 ? 2 : 1);
        if (onlyLetters) score = Math.Min(score, length >= 12 ? 2 : 1);
        if (classes == 2 && length < 10) score = Math.Min(score, 2);

        score = Math.Clamp(score, 1, 4);
        PasswordStrengthLevel level = (PasswordStrengthLevel)score;
        return new PasswordStrengthResult(level, LabelFor(level), HintFor(level));
    }

    private static string LabelFor(PasswordStrengthLevel level) => level switch
    {
        PasswordStrengthLevel.Weak => "弱",
        PasswordStrengthLevel.Medium => "中",
        PasswordStrengthLevel.Strong => "强",
        PasswordStrengthLevel.VeryStrong => "很强",
        _ => "未设置",
    };

    private static string HintFor(PasswordStrengthLevel level) => level switch
    {
        PasswordStrengthLevel.Weak => "太容易被猜中：建议 8 位以上，混合大小写字母、数字和符号，避免常见词。",
        PasswordStrengthLevel.Medium => "还可以：加长到 10 位以上并加入大写字母、数字或符号会更安全。",
        PasswordStrengthLevel.Strong => "强度不错，适合普通用途；重要文件建议 12 位以上混合四类字符。",
        PasswordStrengthLevel.VeryStrong => "强度很高，适合加密重要文件；请妥善保管，忘记密码无法恢复。",
        _ => "未设置密码（不会加密）；输入密码后显示强度提示。",
    };

    private static bool IsSingleRepeatedChar(string s)
    {
        char first = s[0];
        for (int i = 1; i < s.Length; i++)
        {
            if (s[i] != first) return false;
        }
        return true;
    }

    /// <summary>是否含长度至少为 runLength 的升序/降序连续字符（如 abcd、4321）。</summary>
    private static bool HasSequentialRun(string s, int runLength)
    {
        if (s.Length < runLength) return false;
        int asc = 1, desc = 1;
        for (int i = 1; i < s.Length; i++)
        {
            int delta = s[i] - s[i - 1];
            if (delta == 1)
            {
                asc++;
                desc = 1;
            }
            else if (delta == -1)
            {
                desc++;
                asc = 1;
            }
            else
            {
                asc = 1;
                desc = 1;
            }
            if (asc >= runLength || desc >= runLength) return true;
        }
        return false;
    }
}