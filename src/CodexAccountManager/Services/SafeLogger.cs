using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CodexAccountManager.Services;

public sealed class SafeLogger : IDisposable
{
    private static readonly Regex JwtRegex = new(
        @"(?<![A-Za-z0-9_-])[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{20,}\.[A-Za-z0-9_-]{10,}(?![A-Za-z0-9_-])",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex SensitiveFieldRegex = new(
        @"(?i)(access_token|refresh_token|id_token|authorization|auth\.json)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    private static readonly Regex EmailRegex = new(
        @"[A-Z0-9._%+\-]+@[A-Z0-9\-]+(?:\.[A-Z0-9\-]+)+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private readonly object _sync = new();
    private readonly string _logPath;
    private readonly StreamWriter _writer;
    private bool _disposed;

    public SafeLogger(AppPaths paths)
    {
        Directory.CreateDirectory(paths.LogsDirectory);
        _logPath = Path.Combine(paths.LogsDirectory, $"app-{DateTime.Now:yyyyMMdd}.log");
        _writer = new StreamWriter(
            new FileStream(_logPath, FileMode.Append, FileAccess.Write, FileShare.Read, 16 * 1024, FileOptions.SequentialScan),
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false))
        {
            AutoFlush = true,
        };
    }

    public string LogPath => _logPath;

    public void Info(string message) => Write("INFO", message);

    public void Warn(string message) => Write("WARN", message);

    public void Error(string operation, Exception exception) =>
        Write("ERROR", $"{operation}: {exception.GetType().Name}: {exception.Message}");

    public void Error(string message) => Write("ERROR", message);

    private void Write(string level, string message)
    {
        var safeMessage = Redact(message);
        lock (_sync)
        {
            if (_disposed) return;
            _writer.WriteLine($"{DateTimeOffset.Now:O} [{level}] {safeMessage}");
        }
    }

    public static string Redact(string value)
    {
        if (string.IsNullOrEmpty(value)) return value;
        var result = JwtRegex.Replace(value, "[redacted]");
        result = SensitiveFieldRegex.Replace(result, "[credential-field]");
        result = EmailRegex.Replace(result, match => $"email#{EmailFingerprint(match.Value)}");
        // Avoid accidentally persisting a long opaque value even if it is not a JWT.
        result = Regex.Replace(result, @"(?<![A-Za-z0-9])[A-Za-z0-9+/=_-]{80,}(?![A-Za-z0-9])", "[redacted]", RegexOptions.CultureInvariant);
        return result;
    }

    private static string EmailFingerprint(string email)
    {
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes(email.Trim().ToLowerInvariant()));
        return Convert.ToHexString(digest)[..10].ToLowerInvariant();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            _writer.Dispose();
        }
    }
}
