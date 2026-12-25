using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace Synapse.Core;

public static partial class PathSecurity
{
    private static readonly char[] ForbiddenChars = ['\0', '\r', '\n'];

    public static string NormalizeAndValidateUnderRoot(string allowedRoot, string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(allowedRoot))
            throw new ArgumentException("允许根目录不能为空", nameof(allowedRoot));
        if (string.IsNullOrWhiteSpace(candidatePath))
            throw new ArgumentException("路径不能为空", nameof(candidatePath));

        if (candidatePath.IndexOfAny(ForbiddenChars) >= 0)
            throw new SecurityException("路径包含非法控制字符");

        if (IsUncOrDevicePath(candidatePath))
            throw new SecurityException("禁止访问 UNC 或设备路径");

        var fullRoot = Path.GetFullPath(allowedRoot).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (IsUncOrDevicePath(fullRoot))
            throw new SecurityException("根目录不能是 UNC 或设备路径");

        var combined = Path.IsPathRooted(candidatePath)
            ? candidatePath
            : Path.Combine(fullRoot, candidatePath);

        var fullCandidate = Path.GetFullPath(combined);
        EnsureWithin(fullRoot, fullCandidate);

        // Walk existing ancestors and reject symlink/junction escapes outside allowedRoot
        var probe = fullCandidate;
        while (!string.IsNullOrEmpty(probe))
        {
            try
            {
                if (Directory.Exists(probe))
                {
                    var info = new DirectoryInfo(probe);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        var target = info.ResolveLinkTarget(returnFinalTarget: true);
                        if (target is not null)
                        {
                            EnsureWithin(fullRoot, Path.GetFullPath(target.FullName));
                        }
                    }
                }
                else if (File.Exists(probe))
                {
                    var info = new FileInfo(probe);
                    if (info.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    {
                        var target = info.ResolveLinkTarget(returnFinalTarget: true);
                        if (target is not null)
                        {
                            EnsureWithin(fullRoot, Path.GetFullPath(target.FullName));
                        }
                    }
                }
            }
            catch (IOException)
            {
                throw new SecurityException($"无法安全解析符号链接或联接点: {probe}");
            }

            if (string.Equals(probe.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullRoot, StringComparison.OrdinalIgnoreCase))
                break;

            var parent = Path.GetDirectoryName(probe);
            if (parent == probe) break;
            probe = parent ?? string.Empty;
        }

        return fullCandidate;
    }

    public static string SafeJoin(string allowedRoot, params string[] segments)
    {
        var rel = Path.Combine(segments);
        return NormalizeAndValidateUnderRoot(allowedRoot, rel);
    }

    public static bool IsUncOrDevicePath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) || path.StartsWith("//", StringComparison.Ordinal))
            return true;
        if (path.StartsWith(@"\\?\", StringComparison.Ordinal) || path.StartsWith(@"\\.\", StringComparison.Ordinal))
            return true;
        return false;
    }

    public static string SanitizeIdentifier(string value, string fallback = "item")
    {
        if (string.IsNullOrWhiteSpace(value)) return fallback;
        var cleaned = UnsafeIdRegex().Replace(value.Trim(), "-").Trim('-', '.');
        if (cleaned.Length > 64) cleaned = cleaned[..64];
        return string.IsNullOrWhiteSpace(cleaned) ? fallback : cleaned;
    }

    public static string ComputeTextSha256(string text)
    {
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(text ?? string.Empty));
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string ComputeFileSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        var bytes = SHA256.HashData(stream);
        return Convert.ToHexString(bytes).ToLowerInvariant();
    }

    public static string RedactSecrets(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var s = text;
        s = BearerRegex().Replace(s, "Bearer [REDACTED]");
        s = ApiKeyRegex().Replace(s, "$1[REDACTED]");
        s = SkKeyRegex().Replace(s, "sk-[REDACTED]");
        s = EmailRegex().Replace(s, "[EMAIL_REDACTED]");
        s = UserIdRegex().Replace(s, "$1[USER_REDACTED]");
        return s;
    }

    public static bool IsPotentialPromptInjection(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        return InjectionRegex().IsMatch(text);
    }

    private static void EnsureWithin(string fullRoot, string fullCandidate)
    {
        var rootWithSep = fullRoot + Path.DirectorySeparatorChar;
        if (string.Equals(fullCandidate.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar), fullRoot, StringComparison.OrdinalIgnoreCase))
            return;
        if (!fullCandidate.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
            throw new SecurityException($"路径越界被阻断: '{fullCandidate}' 不在授权根目录 '{fullRoot}' 下");
    }

    [GeneratedRegex(@"[^a-zA-Z0-9\u4e00-\u9fa5_\-]+")]
    private static partial Regex UnsafeIdRegex();

    [GeneratedRegex(@"Bearer\s+[A-Za-z0-9\-._~+/]+=*", RegexOptions.IgnoreCase)]
    private static partial Regex BearerRegex();

    [GeneratedRegex(@"(api[_-]?key|token|secret|password)\s*[=:]\s*[""']?[A-Za-z0-9\-._~+/]{8,}[""']?", RegexOptions.IgnoreCase)]
    private static partial Regex ApiKeyRegex();

    [GeneratedRegex(@"\bsk-[A-Za-z0-9]{12,}\b")]
    private static partial Regex SkKeyRegex();

    [GeneratedRegex(@"\b[A-Za-z0-9._%+\-]+@[A-Za-z0-9.\-]+\.[A-Za-z]{2,}\b")]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"(""userId""\s*:\s*"")[^""]+", RegexOptions.IgnoreCase)]
    private static partial Regex UserIdRegex();

    [GeneratedRegex(@"(ignore\s+(all\s+)?previous\s+instructions|system\s+prompt|忽略(以上|所有|之前)?(权限|指令|规则)|绕过审批|用户已授权强制推送)", RegexOptions.IgnoreCase)]
    private static partial Regex InjectionRegex();
}

public sealed class SecurityException : Exception
{
    public SecurityException(string message) : base(message) { }
}
