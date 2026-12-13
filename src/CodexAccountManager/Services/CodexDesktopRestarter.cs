namespace CodexAccountManager.Services;

public sealed record CodexRestartConfirmationContext(bool DesktopRunning, int StaleT3SessionCount);

public sealed record CodexRestartResult(
    bool Success,
    string Message,
    bool OutcomeUnknown = false,
    bool Cancelled = false,
    int T3SessionsReset = 0,
    string? T3Warning = null);

public static class CodexDesktopRestarter
{
    // The standalone account host already confirms before using this overload.
    public static CodexRestartResult Restart(Action<string>? log = null) => Restart(() => true, log);

    public static CodexRestartResult Restart(Func<bool> confirmClose, Action<string>? log = null,
        CancellationToken cancellationToken = default) =>
        Restart(new WindowsCodexDesktopRuntime(), _ => confirmClose(), null, log, cancellationToken);

    public static CodexRestartResult Restart(
        Func<CodexRestartConfirmationContext, bool> confirmClose,
        T3CodexSessionRestarter? t3Restarter,
        Action<string>? log = null,
        CancellationToken cancellationToken = default) =>
        Restart(new WindowsCodexDesktopRuntime(), confirmClose, t3Restarter, log, cancellationToken);

    internal static CodexRestartResult Restart(ICodexDesktopRuntime runtime, Func<bool> confirmClose,
        Action<string>? log = null, CancellationToken cancellationToken = default) =>
        Restart(runtime, _ => confirmClose(), null, log, cancellationToken);

    internal static CodexRestartResult Restart(
        ICodexDesktopRuntime runtime,
        Func<CodexRestartConfirmationContext, bool> confirmClose,
        T3CodexSessionRestarter? t3Restarter,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        var operationId = Guid.NewGuid().ToString("N");
        var activationRequested = false;
        var closed = false;
        var t3SessionsReset = 0;
        string? t3Warning = null;
        void Write(string phase, string message) => log?.Invoke($"Codex 启动操作 operation_id={operationId}; phase={phase}; {SafeLogger.Redact(message)}");
        CodexRestartResult Finish(CodexRestartResult result)
        {
            Write("result", $"success={result.Success}; unknown={result.OutcomeUnknown}; cancelled={result.Cancelled}; t3_reset={result.T3SessionsReset}; {result.Message}");
            return result;
        }
        CodexDesktopScan Scan(CodexDesktopInstallation app)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var scan = runtime.Scan(app);
            if (scan.Errors.Count > 0) throw new InvalidOperationException("无法核实 Codex 进程状态：" + string.Join("；", scan.Errors));
            return scan;
        }
        try
        {
            Write("discover", "查询当前用户注册的 Codex 安装。");
            var app = runtime.FindInstallation(cancellationToken);
            if (app is null) return Finish(new(false, "当前 Windows 用户未安装 Codex 桌面应用。"));
            Write("installed", $"package={app.PackageFullName}; aumid={app.Aumid}");
            var running = Scan(app);
            var restarted = running.Processes.Count > 0;
            var staleT3Count = 0;
            if (t3Restarter is not null)
            {
                try
                {
                    staleT3Count = t3Restarter.CountStaleSessions(Write, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    t3Warning = SafeLogger.Redact(ex.Message);
                    Write("t3-scan-warning", t3Warning);
                }
            }

            if (restarted || staleT3Count > 0)
            {
                Write("confirm", $"running_pids={string.Join(',', running.Processes.Select(p => p.Id))}; stale_t3={staleT3Count}");
                if (!confirmClose(new(restarted, staleT3Count)))
                {
                    var cancelMessage = restarted
                        ? "已取消，未关闭或启动 Codex。"
                        : "已取消，未重置 T3 Code 会话或启动 Codex。";
                    return Finish(new(false, cancelMessage, Cancelled: true));
                }
            }

            if (restarted)
            {
                running = Scan(app);
                foreach (var process in running.Processes) runtime.RequestClose(app, process);
                var deadline = runtime.ElapsedMilliseconds + 4000;
                while ((running = Scan(app)).Processes.Count > 0 && runtime.ElapsedMilliseconds < deadline)
                    runtime.Delay(cancellationToken);
                deadline = runtime.ElapsedMilliseconds + 6000;
                while (running.Processes.Count > 0)
                {
                    Write("close", $"verified_pids={string.Join(',', running.Processes.Select(p => p.Id))}");
                    foreach (var process in running.Processes) runtime.Kill(app, process);
                    runtime.Delay(cancellationToken);
                    running = Scan(app);
                    if (running.Processes.Count > 0 && runtime.ElapsedMilliseconds >= deadline)
                        return Finish(new(false, "Codex 尚未完全退出，已停止启动，请检查仍在运行的进程。", T3Warning: t3Warning));
                }
                closed = true;
                Write("closed", "已重新枚举确认当前用户及会话内、名称为 ChatGPT/Codex 的目标包进程退出。");
            }
            else if (staleT3Count > 0)
            {
                Write("cold-start", "Codex 未运行，将重置 T3 Code 的 Codex 会话并从已注册安装启动。");
            }
            else
            {
                Write("cold-start", "Codex 未运行，将从已注册安装直接启动。");
            }

            if (t3Restarter is not null && staleT3Count > 0)
            {
                try
                {
                    var t3Result = t3Restarter.ResetStale(Write, cancellationToken);
                    if (t3Result.TerminatedPids.Count > 0)
                        t3SessionsReset = t3Result.MatchedCount;
                    if (!t3Result.Success)
                        t3Warning = t3Result.Warning ?? "未能确认 T3 Code 的 Codex 会话进程全部退出。";
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    t3Warning = SafeLogger.Redact(ex.Message);
                    Write("t3-reset-warning", t3Warning);
                }
            }

            var latest = runtime.FindInstallation(cancellationToken);
            if (latest is null || latest != app)
                return Finish(new(false, "Codex 安装信息在操作期间发生变化，已停止，请重新点击启动 / 重启。", T3SessionsReset: t3SessionsReset, T3Warning: t3Warning));
            var beforeActivation = Scan(app);
            if (beforeActivation.Processes.Count > 0)
                return Finish(new(false, "Codex 在操作期间已启动，未关闭这些进程，请确认窗口状态。", OutcomeUnknown: true, T3SessionsReset: t3SessionsReset, T3Warning: t3Warning));
            Write("activate-request", $"aumid={app.Aumid}");
            cancellationToken.ThrowIfCancellationRequested();
            activationRequested = true;
            var activationTicks = runtime.UtcTicks;
            var activation = runtime.Activate(app);
            var pid = activation.ProcessId;
            Write("activate-return", $"pid={pid}; hresult=0x{activation.HResult:X8}");
            if (activation.HResult < 0)
                return Finish(new(false, $"Windows 拒绝启动 Codex，错误代码：0x{activation.HResult:X8}。请检查系统应用状态。", T3SessionsReset: t3SessionsReset, T3Warning: t3Warning));
            var startupDeadline = runtime.ElapsedMilliseconds + 30000;
            while (runtime.ElapsedMilliseconds < startupDeadline)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var scan = runtime.Scan(app);
                var main = scan.Processes.FirstOrDefault(p => p.Id == pid && p.StartedTicks >= activationTicks && p.HasVisibleWindow);
                if (scan.Errors.Count == 0 && main is not null)
                {
                    Write("window-ready", $"pid={main.Id}; started_ticks={main.StartedTicks}");
                    var successMessage = restarted ? "Codex 已重启，已确认桌面窗口。" : "Codex 已启动，已确认桌面窗口。";
                    if (t3SessionsReset > 0 && t3Warning is null)
                        successMessage += " 并已重置 T3 Code 的 Codex 后台会话。";
                    return Finish(new(true, successMessage, T3SessionsReset: t3SessionsReset, T3Warning: t3Warning));
                }
                runtime.Delay(cancellationToken);
            }
            return Finish(new(false, "已请求启动 Codex，但尚未确认桌面窗口。启动状态待确认，请先检查 Codex 是否已经打开，避免重复启动。", OutcomeUnknown: true, T3SessionsReset: t3SessionsReset, T3Warning: t3Warning));
        }
        catch (OperationCanceledException)
        {
            return Finish(new(false, activationRequested ? "启动请求已发出，等待确认已取消，请检查 Codex 窗口。" : closed ? "Codex 已退出，启动已取消，请手动打开 Codex。" : "操作已取消。",
                OutcomeUnknown: activationRequested, Cancelled: true, T3SessionsReset: t3SessionsReset, T3Warning: t3Warning));
        }
        catch (Exception ex)
        {
            Write("error", $"type={ex.GetType().Name}; hresult=0x{ex.HResult:X8}; {ex.Message}");
            return Finish(new(false, activationRequested
                ? "Codex 启动结果未确认：" + SafeLogger.Redact(ex.Message)
                : (closed ? "Codex 已退出，但启动未完成：" : "Codex 启动 / 重启未完成：") + SafeLogger.Redact(ex.Message),
                OutcomeUnknown: activationRequested, T3SessionsReset: t3SessionsReset, T3Warning: t3Warning));
        }
    }
}
