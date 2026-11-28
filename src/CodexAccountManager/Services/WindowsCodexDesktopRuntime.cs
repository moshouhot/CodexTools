using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Security.Principal;
using System.Xml.Linq;
using Microsoft.Win32.SafeHandles;

namespace CodexAccountManager.Services;

internal sealed record CodexDesktopInstallation(string PackageFullName, string PackageFamilyName, string InstallLocation, string ExecutablePath, string Aumid);
internal sealed record CodexDesktopProcess(int Id, long StartedTicks, string Path, nint Window, bool HasVisibleWindow);
internal sealed record CodexDesktopScan(IReadOnlyList<CodexDesktopProcess> Processes, IReadOnlyList<string> Errors);
internal sealed record CodexDesktopActivation(int ProcessId, int HResult);

internal interface ICodexDesktopRuntime
{
    long ElapsedMilliseconds { get; }
    long UtcTicks { get; }
    CodexDesktopInstallation? FindInstallation(CancellationToken token);
    CodexDesktopScan Scan(CodexDesktopInstallation app);
    void RequestClose(CodexDesktopInstallation app, CodexDesktopProcess process);
    void Kill(CodexDesktopInstallation app, CodexDesktopProcess process);
    CodexDesktopActivation Activate(CodexDesktopInstallation app);
    void Delay(CancellationToken token);
}

internal sealed class WindowsCodexDesktopRuntime : ICodexDesktopRuntime
{
    internal const string Family = "OpenAI.Codex_2p2nqsd0c76g0";
    public long ElapsedMilliseconds => Environment.TickCount64;
    public long UtcTicks => DateTime.UtcNow.Ticks;
    private const string DiscoveryScript = """
        $ErrorActionPreference='Stop'
        [Console]::OutputEncoding=[Text.UTF8Encoding]::new($false)
        $packages=@(Get-AppxPackage -Name OpenAI.Codex)
        if ($packages.Count -eq 0) { [Console]::Write('null'); exit 0 }
        if ($packages.Count -ne 1) { throw '当前用户的 Codex 注册包不唯一。' }
        $p=$packages[0]
        [pscustomobject]@{Name=$p.Name;PackageFullName=$p.PackageFullName;PackageFamilyName=$p.PackageFamilyName;
            InstallLocation=$p.InstallLocation;Status=$p.Status.ToString();SignatureKind=$p.SignatureKind.ToString()} | ConvertTo-Json -Compress
        """;

    public CodexDesktopInstallation? FindInstallation(CancellationToken token) => ParseInstallation(QueryInstallation(token));

    internal static string QueryInstallation(CancellationToken token, string? script = null, TimeSpan? timeout = null)
    {
        var system = !Environment.Is64BitProcess && Environment.Is64BitOperatingSystem
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "Sysnative") : Environment.SystemDirectory;
        using var process = new Process { StartInfo = new ProcessStartInfo(Path.Combine(system, "WindowsPowerShell", "v1.0", "powershell.exe"))
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8,
        }};
        process.StartInfo.ArgumentList.Add("-NoProfile");
        process.StartInfo.ArgumentList.Add("-NonInteractive");
        process.StartInfo.ArgumentList.Add("-EncodedCommand");
        process.StartInfo.ArgumentList.Add(Convert.ToBase64String(Encoding.Unicode.GetBytes(script ?? DiscoveryScript)));
        token.ThrowIfCancellationRequested();
        if (!process.Start()) throw new IOException("无法启动 Codex 安装查询。");
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
        deadline.CancelAfter(timeout ?? TimeSpan.FromSeconds(10));
        try
        {
            process.WaitForExitAsync(deadline.Token).GetAwaiter().GetResult();
            var text = output.WaitAsync(deadline.Token).GetAwaiter().GetResult();
            var errors = error.WaitAsync(deadline.Token).GetAwaiter().GetResult();
            if (process.ExitCode != 0) throw new IOException("查询系统 Codex 安装失败：" + SafeLogger.Redact(errors.Trim()));
            return text.Trim();
        }
        catch
        {
            try { if (!process.HasExited) { process.Kill(entireProcessTree: true); process.WaitForExit(3000); } } catch { }
            if (token.IsCancellationRequested) throw new OperationCanceledException(token);
            if (deadline.IsCancellationRequested) throw new TimeoutException("查询系统 Codex 安装超时，无法核实安装状态。");
            throw;
        }
    }

    internal static CodexDesktopInstallation? ParseInstallation(string json)
    {
        using var document = JsonDocument.Parse(json);
        var p = document.RootElement;
        if (p.ValueKind == JsonValueKind.Null) return null;
        string Read(string name) => p.GetProperty(name).GetString() ?? "";
        if (Read("Name") != "OpenAI.Codex" || Read("PackageFamilyName") != Family || Read("SignatureKind") != "Store")
            throw new InvalidOperationException("系统返回的 Codex 包身份不符合预期。");
        if (Read("Status") != "Ok") throw new InvalidOperationException("当前 Codex 安装状态需要核实：" + Read("Status"));
        var fullName = Read("PackageFullName");
        if (!fullName.StartsWith("OpenAI.Codex_", StringComparison.Ordinal) || !fullName.EndsWith("__2p2nqsd0c76g0", StringComparison.Ordinal))
            throw new InvalidOperationException("Codex 包名称不符合预期。");
        var rawLocation = Read("InstallLocation");
        if (!Path.IsPathFullyQualified(rawLocation)) throw new InvalidOperationException("Codex 安装目录无效。");
        var location = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rawLocation));
        var manifest = XDocument.Load(Path.Combine(location, "AppxManifest.xml"));
        var ns = manifest.Root?.Name.Namespace ?? throw new InvalidOperationException("Codex 清单为空。");
        if (manifest.Root?.Element(ns + "Identity")?.Attribute("Name")?.Value != "OpenAI.Codex")
            throw new InvalidOperationException("Codex 清单身份不符。");
        var applications = manifest.Root.Element(ns + "Applications")?.Elements(ns + "Application")
            .Where(a => (a.Attribute("Executable")?.Value ?? "").Replace('/', '\\').Equals("app\\ChatGPT.exe", StringComparison.OrdinalIgnoreCase)).ToArray() ?? [];
        if (applications.Length != 1) throw new InvalidOperationException("无法唯一确定 Codex 桌面启动入口。");
        var id = applications[0].Attribute("Id")?.Value;
        if (string.IsNullOrWhiteSpace(id) || id.Contains('!')) throw new InvalidOperationException("Codex 应用标识无效。");
        var executable = Path.Combine(location, "app", "ChatGPT.exe");
        if (!File.Exists(executable)) throw new FileNotFoundException("已注册 Codex 的桌面可执行文件不存在。", executable);
        return new(fullName, Family, location, executable, Family + "!" + id);
    }

    public CodexDesktopScan Scan(CodexDesktopInstallation app) =>
        ScanCandidates(app, new[] { "ChatGPT", "Codex" }.SelectMany(name => Process.GetProcessesByName(name)));

    internal CodexDesktopScan ScanCandidates(CodexDesktopInstallation app, IEnumerable<Process> candidates)
    {
        var matches = new List<CodexDesktopProcess>();
        var errors = new List<string>();
        using var current = Process.GetCurrentProcess();
        var session = current.SessionId;
        foreach (var process in candidates)
        {
            using (process)
            {
                try
                {
                    if (process.SessionId != session) continue;
                    using var handle = OpenProcess(0x1000, false, process.Id);
                    if (handle.IsInvalid)
                    {
                        var error = Marshal.GetLastWin32Error();
                        if (error == 87) continue;
                        throw new Win32Exception(error);
                    }
                    try
                    {
                        var snapshot = ReadSnapshot(handle, process.Id, app);
                        if (snapshot is null) continue;
                        var window = process.MainWindowHandle;
                        matches.Add(snapshot with { Window = window, HasVisibleWindow = window != 0 && IsWindowVisible(window) });
                    }
                    catch when (HasExited(handle)) { continue; }
                }
                catch (Exception ex)
                {
                    // A disappearing child must not abort discovery of the surviving main process.
                    if (HasExited(process)) continue;
                    errors.Add($"PID={process.Id}; {SafeLogger.Redact(ex.Message)}");
                }
            }
        }
        return new(matches, errors);
    }

    private static bool HasExited(Process process) { try { return process.HasExited; } catch { return false; } }
    private static bool HasExited(SafeProcessHandle handle) => GetExitCodeProcess(handle, out var code) && code != 259;
    internal static bool MatchesProcessScope(uint session, uint currentSession, SecurityIdentifier owner, SecurityIdentifier currentUser) =>
        session == currentSession && owner.Equals(currentUser);

    private static CodexDesktopProcess? ReadSnapshot(SafeProcessHandle handle, int pid, CodexDesktopInstallation app)
    {
        if (HasExited(handle)) return null;
        if (!ProcessIdToSessionId((uint)pid, out var session) || !ProcessIdToSessionId((uint)Environment.ProcessId, out var currentSession))
            throw new Win32Exception(Marshal.GetLastWin32Error());
        if (session != currentSession) return null;
        uint length = 0;
        var code = GetPackageFullName(handle, ref length, null);
        if (code == 15700) return null; // APPMODEL_ERROR_NO_PACKAGE: unrelated CLI / un-packaged ChatGPT.
        if (code != 122) throw new Win32Exception(code);
        var package = new StringBuilder((int)length);
        code = GetPackageFullName(handle, ref length, package);
        if (code != 0) throw new Win32Exception(code);
        var packageName = package.ToString();
        if (packageName != app.PackageFullName)
        {
            if (packageName.StartsWith("OpenAI.Codex_", StringComparison.Ordinal) && packageName.EndsWith("__2p2nqsd0c76g0", StringComparison.Ordinal))
                throw new InvalidOperationException("其他版本的 Codex 仍在运行，请先确认其退出状态。");
            return null;
        }
        if (!OpenProcessToken(handle, 8, out var token)) throw new Win32Exception(Marshal.GetLastWin32Error());
        using (token)
        using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
        using (var current = WindowsIdentity.GetCurrent())
        {
            if (owner.User is null || current.User is null) throw new InvalidOperationException("无法核实 Codex 进程所属用户。");
            if (!MatchesProcessScope(session, currentSession, owner.User, current.User)) return null;
        }
        var path = new StringBuilder(32768);
        uint size = (uint)path.Capacity;
        if (!QueryFullProcessImageName(handle, 0, path, ref size)) throw new Win32Exception(Marshal.GetLastWin32Error());
        if (!string.Equals(path.ToString(), app.ExecutablePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Codex 进程路径与注册入口不符。");
        if (!GetProcessTimes(handle, out var created, out _, out _, out _)) throw new Win32Exception(Marshal.GetLastWin32Error());
        return new(pid, DateTime.FromFileTimeUtc(created).Ticks, path.ToString(), 0, false);
    }

    private static void WithVerifiedHandle(CodexDesktopInstallation app, CodexDesktopProcess snapshot, bool terminate,
        Action<SafeProcessHandle> action)
    {
        using var handle = OpenProcess(0x1000u | (terminate ? 1u : 0u), false, snapshot.Id);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == 87) return;
            throw new Win32Exception(error);
        }
        if (HasExited(handle)) return;
        CodexDesktopProcess? live;
        try { live = ReadSnapshot(handle, snapshot.Id, app); }
        catch when (HasExited(handle)) { return; }
        if (live is null && HasExited(handle)) return;
        if (live is null || live.StartedTicks != snapshot.StartedTicks || !string.Equals(live.Path, snapshot.Path, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Codex 进程身份在关闭前发生变化，已停止。");
        action(handle);
    }

    public void RequestClose(CodexDesktopInstallation app, CodexDesktopProcess process) =>
        WithVerifiedHandle(app, process, false, _ =>
        {
            if (process.Window == 0) return;
            GetWindowThreadProcessId(process.Window, out var owner);
            if (owner != process.Id) return;
            if (!PostMessage(process.Window, 0x0010, 0, 0)) throw new Win32Exception(Marshal.GetLastWin32Error());
        });

    public void Kill(CodexDesktopInstallation app, CodexDesktopProcess process) =>
        WithVerifiedHandle(app, process, true, handle =>
        {
            if (!TerminateProcess(handle, 1))
            {
                var error = Marshal.GetLastWin32Error();
                if (!HasExited(handle)) throw new Win32Exception(error);
            }
        });

    public CodexDesktopActivation Activate(CodexDesktopInstallation app)
    {
        var type = Type.GetTypeFromCLSID(new Guid("45BA127D-10A8-46EA-8AB7-56EA9078943C"), throwOnError: true)!;
        var manager = (IApplicationActivationManager)Activator.CreateInstance(type)!;
        try
        {
            var hr = manager.ActivateApplication(app.Aumid, null, 2, out var pid); // AO_NOERRORUI.
            return new(checked((int)pid), hr);
        }
        finally { Marshal.FinalReleaseComObject(manager); }
    }

    public void Delay(CancellationToken token) { if (token.WaitHandle.WaitOne(200)) token.ThrowIfCancellationRequested(); }

    [ComImport, Guid("2E941141-7F97-4756-BA1D-9DECDE894A3D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IApplicationActivationManager
    {
        [PreserveSig] int ActivateApplication([MarshalAs(UnmanagedType.LPWStr)] string appUserModelId,
            [MarshalAs(UnmanagedType.LPWStr)] string? arguments, uint options, out uint processId);
        [PreserveSig] int ActivateForFile(nint appUserModelId, nint itemArray, nint verb, out uint processId);
        [PreserveSig] int ActivateForProtocol(nint appUserModelId, nint itemArray, out uint processId);
    }
    [DllImport("kernel32.dll", SetLastError = true)] private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)] private static extern int GetPackageFullName(SafeProcessHandle process, ref uint length, StringBuilder? name);
    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageName(SafeProcessHandle process, uint flags, StringBuilder name, ref uint size);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);
    [DllImport("advapi32.dll", SetLastError = true)] private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint window);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint window, out uint pid);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool PostMessage(nint window, uint message, nint wParam, nint lParam);
}
