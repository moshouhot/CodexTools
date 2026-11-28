using System.Security.Principal;
using System.Text.Json;
using CodexUpdateManager.Core.Models;
using CodexUpdateManager.Core.Services;

namespace CodexTools.Desktop;

public static class ElevatedMode
{
    public static bool IsResultPath(string path)
    {
        var root = Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexUpdateManager", "ipc"));
        var actual = Path.GetFullPath(path);
        return string.Equals(Path.GetDirectoryName(actual), root, StringComparison.OrdinalIgnoreCase) &&
            Path.GetExtension(actual) == ".json" && Guid.TryParseExact(Path.GetFileNameWithoutExtension(actual), "N", out _);
    }
    public static async Task<int> RunAsync(string[] arguments)
    {
        var target = arguments.Length > 1 ? arguments[1] : null; string? sid = null, path = null, confirmedCurrent = null; bool relaunch = true, closeConfirmed = false;
        for (int i = 2; i + 1 < arguments.Length; i += 2)
            switch (arguments[i]) { case "--caller-sid": sid = arguments[i + 1]; break; case "--result": path = arguments[i + 1]; break; case "--relaunch": relaunch = arguments[i + 1] != "0"; break; case "--close-confirmed": closeConfirmed = arguments[i + 1] == "1"; break; case "--confirmed-current": confirmedCurrent = arguments[i + 1]; break; }
        if (string.IsNullOrWhiteSpace(target) || string.IsNullOrWhiteSpace(sid) || string.IsNullOrWhiteSpace(path) || !IsResultPath(path)) return 2;
        var operationId = Path.GetFileNameWithoutExtension(path);
        var log = new UpdateDiagnosticLog();
        log.Write(operationId, "elevated-entry", "管理员安装入口；target=" + target);
        ElevatedInstallResult result;
        try
        {
            using var identity = WindowsIdentity.GetCurrent();
            if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator)) throw new InvalidOperationException("管理员权限未获得。");
            if (identity.User?.Value != sid) throw new InvalidOperationException("UAC 切换了 Windows 账号，已停止更新。");
            log.Write(operationId, "sid-verified", "管理员权限和原用户 SID 核对通过。");
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(5));
            bool ConfirmRunning(RunningCodexConfirmation request) => System.Windows.Application.Current.Dispatcher.Invoke(() =>
                new CodexUpdateManager.Services.InstallConfirmationService
                {
                    ConfirmOverride = (message, title) => CodexAccountManager.Views.StyledDialogWindow.Show(message, title,
                        System.Windows.MessageBoxButton.YesNo, System.Windows.MessageBoxImage.Warning, System.Windows.MessageBoxResult.No) == System.Windows.MessageBoxResult.Yes
                }.Confirm(request.CurrentVersion, request.TargetVersion, ApplicationVersionReader.Read(request.CurrentLocation), ApplicationVersionReader.Read(request.TargetLocation)));
            result = await new PrivilegedInstallService().InstallAsync(target, relaunch, timeout.Token, log, operationId, closeConfirmed, confirmedCurrent, ConfirmRunning);
        }
        catch (OperationCanceledException ex)
        {
            log.Write(operationId, "timeout-unknown", ex.ToString());
            result = new ElevatedInstallResult(false, "安装超时，实际注册状态未知。请重新检查实际版本，勿重复更新。", OutcomeUnknown: true);
        }
        catch (Exception ex) { log.Write(operationId, "elevated-failed", ex.ToString()); result = new ElevatedInstallResult(false, ex.Message); }
        result = result with { OperationId = operationId, TargetPackageFullName = target };
        try { Directory.CreateDirectory(Path.GetDirectoryName(path)!); await File.WriteAllTextAsync(path, JsonSerializer.Serialize(result)); }
        catch (Exception ex) { log.Write(operationId, "ipc-write-failed", ex.ToString()); return 2; }
        log.Write(operationId, "elevated-result", JsonSerializer.Serialize(result));
        return result.Success ? 0 : 1;
    }
}
