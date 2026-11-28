using System.Diagnostics;
using CodexUpdateManager.Core.Models;

namespace CodexUpdateManager.Core.Services;

public enum CodexRuntimeState { NotRunning, Running, Indeterminate }

public interface ICodexProcessProvider
{
    Task<CodexRuntimeState> IsRunningAsync(CodexPackageInfo package, CancellationToken cancellationToken = default);
}

public sealed class CodexProcessProvider : ICodexProcessProvider
{
    public static bool IsPackageProcess(string? executablePath, string installLocation) =>
        !string.IsNullOrWhiteSpace(executablePath) && !string.IsNullOrWhiteSpace(installLocation) &&
        executablePath.StartsWith(installLocation.TrimEnd('\\', '/') + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);

    public Task<CodexRuntimeState> IsRunningAsync(CodexPackageInfo package, CancellationToken cancellationToken = default) => Task.Run(() =>
    {
        var processes = Process.GetProcesses();
        var indeterminate = false;
        try
        {
            foreach (var process in processes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var name = process.ProcessName;
                    var path = process.MainModule?.FileName;
                    if (IsPackageProcess(path, package.InstallLocation)) return CodexRuntimeState.Running;
                    if (path is null && IsCodexName(name)) indeterminate = true;
                }
                catch (System.ComponentModel.Win32Exception)
                {
                    try { if (IsCodexName(process.ProcessName)) indeterminate = true; }
                    catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException) { }
                }
                catch (Exception ex) when (ex is InvalidOperationException or NotSupportedException) { }
            }
            return indeterminate ? CodexRuntimeState.Indeterminate : CodexRuntimeState.NotRunning;
        }
        finally { foreach (var process in processes) process.Dispose(); }
    }, cancellationToken);

    private static bool IsCodexName(string name) => name.Equals("ChatGPT", StringComparison.OrdinalIgnoreCase) ||
        name.Equals("Codex", StringComparison.OrdinalIgnoreCase);
}
