using System.Diagnostics;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using CodexUpdateManager.Core.Models;
using CodexUpdateManager.Core.Services;
using CodexUpdateManager.Services;

namespace CodexUpdateManager.ViewModels;

public partial class MainViewModel(
    IUpdateCheckService updateCheckService,
    IUpdateInstallLauncher installLauncher,
    InstallConfirmationService confirmationService,
    UpdateDiagnosticLog? diagnosticLog = null,
    ICodexProcessProvider? processProvider = null,
    IT3CodexSessionResetter? t3Resetter = null) : ObservableObject
{
    private readonly UpdateDiagnosticLog log = diagnosticLog ?? new();
    private readonly ICodexProcessProvider processes = processProvider ?? new CodexProcessProvider();
    private string? stagedTargetPackageFullName;
    [ObservableProperty] private string currentVersion = "正在读取…";
    [ObservableProperty] private string currentAppVersion = "正在读取…";
    [ObservableProperty] private string targetVersion = "—";
    [ObservableProperty] private string targetAppVersion = "—";
    [ObservableProperty] private string targetState = "—";
    [ObservableProperty] private string statusTitle = "正在检查 Codex 更新";
    [ObservableProperty] private string statusDescription = "正在读取应用版本、Windows 包版本及暂存包实时状态。";
    [ObservableProperty] private string lastChecked = "尚未检查";
    [ObservableProperty] private bool hasUpdate;
    [ObservableProperty] private bool isUpdateReady;
    [ObservableProperty] private bool canAttemptUpdate;
    [ObservableProperty] private bool isBusy;
    [ObservableProperty] private bool autoRelaunch = true;
    [ObservableProperty] private string lastInstallMessage = "";
    [ObservableProperty] private string logPath = "";

    public bool CanInstall => HasUpdate && CanAttemptUpdate && !IsBusy;
    public bool CanRefresh => !IsBusy;
    public bool CanOpenLog => !string.IsNullOrWhiteSpace(LogPath) && File.Exists(LogPath);
    partial void OnHasUpdateChanged(bool value) => NotifyCommands();
    partial void OnCanAttemptUpdateChanged(bool value) => NotifyCommands();
    partial void OnIsBusyChanged(bool value) => NotifyCommands();
    partial void OnLogPathChanged(string value) => OpenLogCommand.NotifyCanExecuteChanged();
    private void NotifyCommands()
    {
        OnPropertyChanged(nameof(CanInstall)); OnPropertyChanged(nameof(CanRefresh));
        InstallCommand.NotifyCanExecuteChanged(); RefreshCommand.NotifyCanExecuteChanged();
    }

    private void ApplyCheck(UpdateCheckResult result)
    {
        CurrentVersion = result.Current.Version;
        CurrentAppVersion = result.Current.ApplicationVersion ?? "未读取";
        LastChecked = result.CheckedAt.ToString("yyyy-MM-dd HH:mm:ss");
        HasUpdate = result.HasStagedUpdate;
        IsUpdateReady = result.IsReady;
        CanAttemptUpdate = result.CanAttemptInstall;
        stagedTargetPackageFullName = result.StagedTargetPackageFullName;
        TargetVersion = result.StagedTargetVersion ?? "—";
        TargetAppVersion = result.HasStagedUpdate ? result.Target?.ApplicationVersion ?? "未读取" : "—";
        TargetState = result.TargetStatus;
        if (!result.HasStagedUpdate && result.RequiresElevation)
        {
            StatusTitle = "暂存状态无法完整核实";
            StatusDescription = "当前权限无法读取所有用户的程序包状态，历史记录中也未发现候选。请以管理员权限打开工具箱重新检查。";
        }
        else if (!result.HasStagedUpdate)
        {
            StatusTitle = "当前没有待安装的 Codex 更新";
            StatusDescription = "当前没有检测到更高版本的系统程序包。";
        }
        else if (result.IsReady)
        {
            StatusTitle = "Codex 新版本已准备好";
            StatusDescription = "已核实系统程序包状态，可确认更新。安装前仍会重新校验。";
        }
        else if (result.RequiresElevation)
        {
            StatusTitle = "发现暂存更新，状态待核实";
            StatusDescription = "当前权限无法读取暂存包实时状态。点击更新后会请求管理员权限；校验通过前不会关闭 Codex。";
        }
        else
        {
            StatusTitle = result.TargetStatus == "Servicing" ? "发现暂存更新，安装状态待核实" : "暂存更新尚不可安装";
            StatusDescription = result.TargetStatus == "Servicing"
                ? "点击立即更新后会核实更新包的部署状态。如 Codex 正在运行，确认后退出并安装；系统仍在部署时会等待，最多 30 秒。"
                : "这个待安装的更新包尚未就绪，请重新检查或等待系统处理完成。";
        }
    }

    [RelayCommand(CanExecute = nameof(CanRefresh))]
    private async Task RefreshAsync()
    {
        if (IsBusy) return;
        var id = log.NewOperation();
        IsBusy = true;
        StatusTitle = "正在检查 Codex 更新";
        StatusDescription = "这一步不会安装更新，也不会关闭 Codex。";
        log.Write(id, "check-start", "读取当前与暂存程序包实时信息。");
        if (string.IsNullOrEmpty(LastInstallMessage)) LogPath = log.GetPath(id);
        try
        {
            var result = await updateCheckService.CheckAsync();
            ApplyCheck(result);
            log.Write(id, "check-result", $"current={CurrentVersion}; app={CurrentAppVersion}; target={TargetVersion}; targetApp={TargetAppVersion}; state={TargetState}; ready={IsUpdateReady}; elevation={result.RequiresElevation}");
        }
        catch (Exception ex)
        {
            HasUpdate = false; IsUpdateReady = false; CanAttemptUpdate = false;
            stagedTargetPackageFullName = null; TargetVersion = TargetAppVersion = TargetState = "—";
            StatusTitle = "检查未完成"; StatusDescription = ex.Message;
            log.Write(id, "check-failed", ex.ToString());
        }
        finally { IsBusy = false; OpenLogCommand.NotifyCanExecuteChanged(); }
    }

    [RelayCommand(CanExecute = nameof(CanInstall))]
    private async Task InstallAsync()
    {
        if (!CanInstall) return;
        var selectedTarget = stagedTargetPackageFullName;
        var id = log.NewOperation();
        LogPath = log.GetPath(id);
        log.Write(id, "install-click", "target=" + selectedTarget);
        IsBusy = true;
        var reportedSuccess = false;
        try
        {
            if (string.IsNullOrWhiteSpace(selectedTarget)) throw new InvalidOperationException("没有可核实的目标包，请重新检查。");
            StatusTitle = "正在重新核实更新包";
            StatusDescription = "安装前重新读取系统状态；尚未关闭 Codex。";
            var check = await updateCheckService.CheckAsync();
            ApplyCheck(check);
            log.Write(id, "preflight", $"target={check.StagedTargetPackageFullName}; state={check.TargetStatus}; ready={check.IsReady}; elevation={check.RequiresElevation}");
            if (selectedTarget != check.StagedTargetPackageFullName)
            {
                LastInstallMessage = "目标更新包已变化，请核对当前版本后再次更新。";
                log.Write(id, "target-changed", LastInstallMessage); return;
            }
            if (!check.CanAttemptInstall)
            {
                LastInstallMessage = $"{StatusDescription}（暂存更新包状态：{check.TargetStatus}）";
                log.Write(id, "not-ready", LastInstallMessage); return;
            }
            var runtime = await processes.IsRunningAsync(check.Current);
            log.Write(id, "runtime-check", "当前包目录进程状态=" + runtime);
            if (runtime == CodexRuntimeState.Indeterminate) throw new InvalidOperationException("无法核实 Codex 进程路径，未关闭程序或执行更新。请以管理员权限打开工具箱后重试。");
            var running = runtime == CodexRuntimeState.Running;
            var staleT3Count = 0;
            if (t3Resetter is not null)
            {
                try
                {
                    staleT3Count = await t3Resetter.CountStaleSessionsAsync();
                    log.Write(id, "t3-preflight", $"stale_count={staleT3Count}");
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex) { log.Write(id, "t3-preflight-warning", ex.Message); }
            }
            if ((running || staleT3Count > 0) &&
                !confirmationService.Confirm(CurrentVersion, TargetVersion, CurrentAppVersion, TargetAppVersion, running, staleT3Count))
            {
                LastInstallMessage = running
                    ? "已取消更新，未请求管理员权限，未关闭 Codex。"
                    : "已取消更新，未请求管理员权限，未重置 T3 Code 会话。";
                log.Write(id, "cancelled", LastInstallMessage); return;
            }
            void Progress(string title) { StatusTitle = title; StatusDescription = "更新会校验目标程序包、关闭 Codex 并验证安装结果。"; }
            var result = await installLauncher.InstallAsync(selectedTarget, AutoRelaunch, id, running, check.Current.PackageFullName, Progress);
            if (!result.Success)
            {
                StatusTitle = result.OutcomeUnknown ? "更新结果待核对" : result.Cancelled ? "更新已取消" : "更新未完成";
                StatusDescription = LastInstallMessage = result.Message;
                if (!result.Cancelled) { CanAttemptUpdate = false; IsUpdateReady = false; }
                log.Write(id, result.OutcomeUnknown ? "outcome-unknown" : "install-failed", result.Message); return;
            }
            // Do not substitute the requested target for an unreadable actual version.
            reportedSuccess = true;
            var readback = await updateCheckService.CheckAsync();
            ApplyCheck(readback);
            if (!Version.TryParse(readback.Current.Version, out var actual) || actual < Version.Parse(check.StagedTargetVersion!))
                throw new InvalidOperationException("安装进程报告成功，但当前用户的实际包版本未达到目标，请重新检查。");
            if (readback.Current.Status != "Ok" || readback.Current.Name != check.Current.Name ||
                readback.Current.PackageFamilyName != check.Current.PackageFamilyName || readback.Current.Publisher != check.Current.Publisher ||
                !string.Equals(readback.Current.Architecture, check.Current.Architecture, StringComparison.OrdinalIgnoreCase) ||
                readback.Current.SignatureKind != "Store")
                throw new InvalidOperationException($"安装进程报告成功，但实际包状态或身份未通过校验（状态：{readback.Current.Status}），请重新检查。");
            T3SessionResetOutcome? t3Outcome = null;
            if (t3Resetter is not null && staleT3Count > 0)
            {
                try
                {
                    t3Outcome = await t3Resetter.ResetStaleSessionsAsync();
                    if (t3Outcome.Success)
                    {
                        log.Write(id, t3Outcome.ResetCount > 0 ? "t3-reset" : "t3-skip",
                            t3Outcome.ResetCount > 0
                                ? $"reset_count={t3Outcome.ResetCount}; killed_pids={string.Join(',', t3Outcome.TerminatedPids)}"
                                : $"reason={t3Outcome.SkipReason ?? "none"}");
                    }
                    else
                    {
                        log.Write(id, "t3-reset-warning",
                            $"reset_count={t3Outcome.ResetCount}; killed_pids={string.Join(',', t3Outcome.TerminatedPids)}; warning={t3Outcome.Warning}");
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    t3Outcome = new(false, 0, [], Warning: ex.Message);
                    log.Write(id, "t3-reset-warning", ex.Message);
                }
            }
            StatusTitle = result.RelaunchWarning is null ? "Codex 更新成功" : "Codex 已更新，请手动打开";
            var installMessage = result.RelaunchWarning is not null
                ? "已读回实际安装版本，但重新打开失败：" + result.RelaunchWarning
                : AutoRelaunch ? "已读回实际安装版本，并请求重新打开 Codex。" : "已读回实际安装版本。";
            if (t3Outcome is { Success: true, ResetCount: > 0 })
                installMessage += " 同时已重置 T3 Code 的 Codex 后台会话。";
            else if (t3Outcome is { Success: false })
                installMessage += " 但重置 T3 Code 的 Codex 后台会话未完成：" + (t3Outcome.Warning ?? "请检查相关进程。");
            StatusDescription = LastInstallMessage = installMessage;
            log.Write(id, "verified", $"installed={CurrentVersion}; app={CurrentAppVersion}; state={readback.Current.Status}");
            if (result.RelaunchWarning is not null) log.Write(id, "relaunch-warning", result.RelaunchWarning);
        }
        catch (Exception ex)
        {
            StatusTitle = reportedSuccess ? "更新结果待核对" : "更新未完成";
            StatusDescription = LastInstallMessage = ex.Message;
            CanAttemptUpdate = false; IsUpdateReady = false;
            log.Write(id, "install-exception", ex.ToString());
        }
        finally { IsBusy = false; OpenLogCommand.NotifyCanExecuteChanged(); }
    }

    [RelayCommand(CanExecute = nameof(CanOpenLog))]
    private void OpenLog()
    {
        try { Process.Start(new ProcessStartInfo(LogPath) { UseShellExecute = true }); }
        catch (Exception ex) { StatusTitle = "无法打开日志"; StatusDescription = ex.Message; }
    }
}
