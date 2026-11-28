using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Principal;
using System.Text.Json;
using CodexUpdateManager.Core.Models;
using CodexUpdateManager.Core.Services;

namespace CodexUpdateManager.Services;

public interface IUpdateInstallLauncher
{
    Task<ElevatedInstallResult> InstallAsync(string targetPackageFullName, bool relaunch, string operationId, bool closeRunningCodexConfirmed, string currentPackageFullName,
        Action<string>? progress = null, CancellationToken cancellationToken = default);
}

public sealed class SelfElevatingInstallLauncher(UpdateDiagnosticLog? diagnosticLog = null) : IUpdateInstallLauncher
{
    private readonly UpdateDiagnosticLog log = diagnosticLog ?? new();
    public Func<CancellationToken, Task<IDisposable>>? AcquireHostOperation { get; init; }
    public async Task<ElevatedInstallResult> InstallAsync(string targetPackageFullName, bool relaunch, string operationId, bool closeRunningCodexConfirmed, string currentPackageFullName,
        Action<string>? progress = null, CancellationToken cancellationToken = default)
    {
        log.Write(operationId, "gate-wait", "等待共享账户事务锁。");
        progress?.Invoke("正在等待账号操作结束");
        using var lease = AcquireHostOperation is null ? null : await AcquireHostOperation(cancellationToken);
        log.Write(operationId, "gate-acquired", "共享账户事务锁已获得。");
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("无法确定当前程序路径。");
        var sid = WindowsIdentity.GetCurrent().User?.Value ?? throw new InvalidOperationException("无法读取当前 Windows 用户 SID。");
        var ipcDirectory = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexUpdateManager", "ipc");
        Directory.CreateDirectory(ipcDirectory);
        var resultPath = Path.Combine(ipcDirectory, operationId + ".json");
        if (File.Exists(resultPath)) throw new InvalidOperationException("本次更新结果路径已存在，已停止重复执行。");
        var startInfo = new ProcessStartInfo(executable)
        {
            UseShellExecute = true, Verb = "runas", WorkingDirectory = AppContext.BaseDirectory
        };
        foreach (var argument in new[] { "--elevated-install", targetPackageFullName, "--caller-sid", sid,
                     "--result", resultPath, "--relaunch", relaunch ? "1" : "0", "--close-confirmed", closeRunningCodexConfirmed ? "1" : "0",
                     "--confirmed-current", currentPackageFullName }) startInfo.ArgumentList.Add(argument);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            progress?.Invoke("正在请求管理员权限");
            log.Write(operationId, "uac-request", "启动管理员安装进程；target=" + targetPackageFullName);
            using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动管理员安装进程。");
            progress?.Invoke("正在执行 Codex 更新");
            log.Write(operationId, "installer-started", "pid=" + process.Id);
            // After launch, retain the transaction lease until the installer exits. UI
            // cancellation must not release the gate while an AppX operation is still running.
            await process.WaitForExitAsync(CancellationToken.None);
            log.Write(operationId, "installer-exited", "exitCode=" + process.ExitCode);
            if (!File.Exists(resultPath))
                return new ElevatedInstallResult(false, "安装进程结束但没有返回结果，安装状态未知。请先重新检查实际版本，勿重复更新。", OutcomeUnknown: true);
            try
            {
                var json = await File.ReadAllTextAsync(resultPath);
                log.Write(operationId, "installer-result", json);
                return InterpretResult(json, process.ExitCode, operationId, targetPackageFullName);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
            {
                log.Write(operationId, "result-unreadable", ex.Message);
                return new ElevatedInstallResult(false, "安装结果无法读取，请先重新检查实际版本：" + ex.Message, OutcomeUnknown: true);
            }
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223)
        {
            log.Write(operationId, "uac-cancelled", "用户取消管理员权限请求。");
            return new ElevatedInstallResult(false, "已取消管理员权限请求，未执行安装。", Cancelled: true);
        }
        // Keep the per-operation IPC result and phase log for diagnosis.
    }

    public static ElevatedInstallResult InterpretResult(string json, int exitCode, string operationId, string targetPackageFullName)
    {
        try
        {
            var result = JsonSerializer.Deserialize<ElevatedInstallResult>(json);
            if (result is null || result.OperationId != operationId || result.TargetPackageFullName != targetPackageFullName ||
                exitCode != (result.Success ? 0 : 1))
                return new(false, "安装结果与本次操作或进程退出码不一致，状态未知。请重新检查实际版本。", OutcomeUnknown: true);
            return result;
        }
        catch (JsonException)
        {
            return new(false, "安装结果格式无效，状态未知。请重新检查实际版本。", OutcomeUnknown: true);
        }
    }
}
