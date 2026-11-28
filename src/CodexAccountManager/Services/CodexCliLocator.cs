using System.Diagnostics;

namespace CodexAccountManager.Services;

public sealed record CodexCliInfo(string? Path, string? Version, string? Error)
{
    public bool IsAvailable => !string.IsNullOrWhiteSpace(Path);
}

public sealed class CodexCliLocator
{
    private readonly SafeLogger _logger;

    public CodexCliLocator(SafeLogger logger)
    {
        _logger = logger;
    }

    public CodexCliInfo Detect(string? configuredPath = null)
    {
        var candidates = new List<string>();
        if (!string.IsNullOrWhiteSpace(configuredPath)) candidates.Add(configuredPath);

        var pathValue = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        foreach (var directory in pathValue.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            candidates.Add(Path.Combine(directory, "codex.cmd"));
            candidates.Add(Path.Combine(directory, "codex.exe"));
            candidates.Add(Path.Combine(directory, "codex.bat"));
            candidates.Add(Path.Combine(directory, "codex"));
        }

        var path = candidates.FirstOrDefault(candidate =>
            !string.IsNullOrWhiteSpace(candidate) && File.Exists(candidate));

        if (path is null)
        {
            // `where.exe` also sees App Paths and shell aliases that are not in PATH.
            path = RunWhere().FirstOrDefault(candidate =>
                candidate.EndsWith(".cmd", StringComparison.OrdinalIgnoreCase) ||
                candidate.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ||
                candidate.EndsWith(".bat", StringComparison.OrdinalIgnoreCase));
        }

        if (path is null)
            return new(null, null, "未检测到 codex CLI。");

        var version = ReadVersion(path);
        return new(path, version, null);
    }

    public static ProcessStartInfo CreateAppServerStartInfo(string codexPath, string codexHome)
    {
        var commandShell = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
        var escapedPath = codexPath.Replace("\"", "\"\"");
        var command = $"\"{escapedPath}\" app-server --stdio";
        var info = new ProcessStartInfo
        {
            FileName = commandShell,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            WorkingDirectory = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        // Use the raw command line here. ArgumentList quotes the entire /c payload,
        // which makes cmd.exe strip the inner executable quotes on Windows.
        info.Arguments = $"/d /s /c \"{command}\"";
        info.Environment["CODEX_HOME"] = codexHome;
        return info;
    }

    private string? ReadVersion(string path)
    {
        try
        {
            using var process = new Process
            {
                StartInfo = CreateVersionStartInfo(path),
                EnableRaisingEvents = true,
            };
            process.Start();
            var outputTask = process.StandardOutput.ReadToEndAsync();
            var errorTask = process.StandardError.ReadToEndAsync();
            if (!process.WaitForExit(5000))
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                return null;
            }
            var output = outputTask.GetAwaiter().GetResult().Trim();
            _ = errorTask.GetAwaiter().GetResult();
            return output.Length > 160 ? output[..160] : output;
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            _logger.Warn($"检测 codex CLI 版本失败：{ex.Message}");
            return null;
        }
    }

    private static ProcessStartInfo CreateVersionStartInfo(string path)
    {
        var commandShell = Environment.GetEnvironmentVariable("COMSPEC") ?? "cmd.exe";
        var command = $"\"{path.Replace("\"", "\"\"")}\" --version";
        var info = new ProcessStartInfo
        {
            FileName = commandShell,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8,
        };
        info.Arguments = $"/d /s /c \"{command}\"";
        return info;
    }

    private static IEnumerable<string> RunWhere()
    {
        try
        {
            using var process = Process.Start(new ProcessStartInfo
            {
                FileName = "where.exe",
                Arguments = "codex",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            });
            if (process is null) return [];
            var output = process.StandardOutput.ReadToEnd();
            process.WaitForExit(3000);
            return output.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(File.Exists)
                .ToList();
        }
        catch
        {
            return [];
        }
    }
}
