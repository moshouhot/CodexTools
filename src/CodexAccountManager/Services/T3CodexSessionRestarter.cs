using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32.SafeHandles;

namespace CodexAccountManager.Services;

public sealed record T3CodexProcess(
    int Id,
    int ParentId,
    long StartedTicks,
    string Name,
    string Path,
    string CommandLine);

public sealed record T3CodexScan(
    IReadOnlyList<T3CodexProcess> Processes,
    IReadOnlyList<int> SkippedInaccessiblePids,
    IReadOnlyList<string> Errors);

public sealed record T3CodexResetResult(
    bool Success,
    int MatchedCount,
    IReadOnlyList<int> TerminatedPids,
    string? Warning = null,
    string? SkipReason = null);

internal interface IT3CodexSessionRuntime
{
    long ElapsedMilliseconds { get; }
    T3CodexScan Scan();
    IReadOnlyList<int> KillTree(T3CodexProcess root);
    void Delay(CancellationToken token);
}

public sealed class T3CodexSessionRestarter
{
    private const int ShutdownTimeoutMs = 4000;
    private static readonly Regex AppServerTokenRegex = new(@"(?:^|[\s""'])app-server(?:$|[\s""'])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex UnloadDelayTokenRegex = new(@"(?:^|[\s""'=])thread_unload_delay_secs=0(?:$|[\s""'])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex CodexJsTokenRegex = new(@"(?:^|[\s""'\\/])codex\.js(?:$|[\s""'])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private readonly IT3CodexSessionRuntime _runtime;
    private readonly Func<long> _getAuthChangedUtcTicks;

    public T3CodexSessionRestarter(Func<long> getAuthChangedUtcTicks)
        : this(new WindowsT3CodexSessionRuntime(), getAuthChangedUtcTicks)
    {
    }

    internal T3CodexSessionRestarter(IT3CodexSessionRuntime runtime, Func<long> getAuthChangedUtcTicks)
    {
        _runtime = runtime;
        _getAuthChangedUtcTicks = getAuthChangedUtcTicks;
    }

    internal static bool IsT3CodexAppServer(string? processName, string? executablePath, string? commandLine)
    {
        if (string.IsNullOrWhiteSpace(commandLine)) return false;

        var imageName = !string.IsNullOrWhiteSpace(executablePath)
            ? Path.GetFileName(executablePath)
            : processName ?? string.Empty;
        if (string.IsNullOrWhiteSpace(imageName)) return false;

        var isNode = imageName.Equals("node.exe", StringComparison.OrdinalIgnoreCase) ||
                     imageName.Equals("node", StringComparison.OrdinalIgnoreCase);
        var isCodex = imageName.Equals("codex.exe", StringComparison.OrdinalIgnoreCase) ||
                      imageName.Equals("codex", StringComparison.OrdinalIgnoreCase);
        if (!isNode && !isCodex) return false;

        if (!AppServerTokenRegex.IsMatch(commandLine) || !UnloadDelayTokenRegex.IsMatch(commandLine))
            return false;

        if (isNode && !CodexJsTokenRegex.IsMatch(commandLine))
            return false;

        return true;
    }

    internal static IReadOnlyList<T3CodexProcess> SelectStaleRoots(
        IReadOnlyList<T3CodexProcess> processes,
        long authChangedUtcTicks)
    {
        if (authChangedUtcTicks <= 0 || processes.Count == 0)
            return [];

        var stale = processes.Where(p => p.StartedTicks < authChangedUtcTicks).ToList();
        if (stale.Count <= 1)
            return stale;

        return stale
            .Where(p => !stale.Any(parent =>
                parent.Id == p.ParentId &&
                parent.Id != p.Id &&
                parent.StartedTicks <= p.StartedTicks))
            .ToList();
    }

    public int CountStaleSessions(
        Action<string, string>? writePhase = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changedTicks = _getAuthChangedUtcTicks();
        var scan = _runtime.Scan();
        LogScanIssues(scan, writePhase);
        return SelectStaleRoots(scan.Processes, changedTicks).Count;
    }

    public T3CodexResetResult ResetStale(
        Action<string, string>? writePhase = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var changedTicks = _getAuthChangedUtcTicks();
        var initialScan = _runtime.Scan();
        LogScanIssues(initialScan, writePhase);

        var staleRoots = SelectStaleRoots(initialScan.Processes, changedTicks);
        if (staleRoots.Count == 0)
        {
            var reason = initialScan.Processes.Count == 0 ? "no-running-t3" : "auth-unchanged";
            writePhase?.Invoke("t3-skip", $"reason={reason}; running_t3={initialScan.Processes.Count}; auth_changed_ticks={changedTicks}");
            return new(true, 0, [], SkipReason: reason);
        }

        var killedPids = new List<int>();
        var seenKilled = new HashSet<int>();
        try
        {
            var pending = staleRoots;
            var deadline = _runtime.ElapsedMilliseconds + ShutdownTimeoutMs;
            while (true)
            {
                foreach (var root in pending)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    foreach (var pid in _runtime.KillTree(root))
                    {
                        if (seenKilled.Add(pid))
                            killedPids.Add(pid);
                    }
                }

                cancellationToken.ThrowIfCancellationRequested();
                pending = SelectStaleRoots(_runtime.Scan().Processes, changedTicks);
                if (pending.Count == 0)
                {
                    writePhase?.Invoke("t3-reset", $"killed_pids={string.Join(',', killedPids)}; auth_changed_ticks={changedTicks}");
                    return new(true, staleRoots.Count, killedPids);
                }

                if (_runtime.ElapsedMilliseconds >= deadline)
                {
                    var remainingIds = string.Join(',', pending.Select(p => p.Id));
                    var warning = $"部分 T3 Code 的 Codex 会话进程尚未完全退出（PID：{remainingIds}），请检查残留进程。";
                    writePhase?.Invoke("t3-reset-warning", warning);
                    return new(false, staleRoots.Count, killedPids, Warning: warning);
                }

                _runtime.Delay(cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            var warning = SafeLogger.Redact(ex.Message);
            writePhase?.Invoke("t3-reset-warning", $"killed_pids={string.Join(',', killedPids)}; error={warning}");
            return new(false, staleRoots.Count, killedPids, Warning: warning);
        }
    }

    private static void LogScanIssues(T3CodexScan scan, Action<string, string>? writePhase)
    {
        if (writePhase is null) return;
        if (scan.SkippedInaccessiblePids.Count > 0 || scan.Errors.Count > 0)
        {
            writePhase("t3-scan", $"matched={scan.Processes.Count}; skipped_inaccessible={string.Join(',', scan.SkippedInaccessiblePids)}; errors={string.Join("；", scan.Errors)}");
        }
    }
}

internal sealed class WindowsT3CodexSessionRuntime : IT3CodexSessionRuntime
{
    private const uint Th32csSnapProcess = 0x00000002;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessTerminate = 0x0001;
    private const int ProcessCommandLineInformation = 60;
    private const int ErrorAccessDenied = 5;
    private const int ErrorInvalidParameter = 87;
    private const int StatusInfoLengthMismatch = unchecked((int)0xC0000004);
    private const int StatusBufferTooSmall = unchecked((int)0xC0000023);
    private const int StatusAccessDenied = unchecked((int)0xC0000022);
    private const int StatusProcessIsTerminating = unchecked((int)0xC000010A);

    public long ElapsedMilliseconds => Environment.TickCount64;

    public T3CodexScan Scan()
    {
        var matches = new List<T3CodexProcess>();
        var skippedInaccessible = new List<int>();
        var errors = new List<string>();

        var entries = ReadSnapshotEntries();
        var selfAndAncestors = BuildSelfAndAncestors(entries, Environment.ProcessId);

        if (!ProcessIdToSessionId((uint)Environment.ProcessId, out var currentSession))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using var currentIdentity = WindowsIdentity.GetCurrent();
        var currentUser = currentIdentity.User
            ?? throw new InvalidOperationException("无法核实当前 Windows 用户身份。");

        foreach (var entry in entries)
        {
            if (selfAndAncestors.Contains(entry.Pid)) continue;
            if (!entry.ExeFile.Equals("node.exe", StringComparison.OrdinalIgnoreCase) &&
                !entry.ExeFile.Equals("codex.exe", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                using var handle = OpenProcess(ProcessQueryLimitedInformation, false, entry.Pid);
                if (handle.IsInvalid)
                {
                    var error = Marshal.GetLastWin32Error();
                    if (error == ErrorInvalidParameter) continue;
                    if (error == ErrorAccessDenied) { skippedInaccessible.Add(entry.Pid); continue; }
                    errors.Add($"PID={entry.Pid}; OpenProcess({error})");
                    continue;
                }

                if (HasExited(handle)) continue;
                if (!ProcessIdToSessionId((uint)entry.Pid, out var session))
                {
                    var error = Marshal.GetLastWin32Error();
                    if (HasExited(handle) || error == ErrorInvalidParameter) continue;
                    errors.Add($"PID={entry.Pid}; ProcessIdToSessionId({error})");
                    continue;
                }
                if (session != currentSession) continue;

                if (!TryVerifyOwner(handle, currentUser, out var tokenAccessDenied))
                {
                    if (tokenAccessDenied) skippedInaccessible.Add(entry.Pid);
                    continue;
                }

                if (!TryReadImageAndStartTime(handle, out var imagePath, out var startedTicks))
                {
                    if (HasExited(handle)) continue;
                    continue;
                }

                if (!TryReadCommandLine(handle, out var commandLine, out var cmdAccessDenied))
                {
                    if (cmdAccessDenied) skippedInaccessible.Add(entry.Pid);
                    continue;
                }

                if (T3CodexSessionRestarter.IsT3CodexAppServer(entry.ExeFile, imagePath, commandLine))
                {
                    matches.Add(new(entry.Pid, entry.ParentPid, startedTicks, entry.ExeFile, imagePath, commandLine));
                }
            }
            catch (Exception ex)
            {
                errors.Add($"PID={entry.Pid}; {SafeLogger.Redact(ex.Message)}");
            }
        }

        return new(matches, skippedInaccessible, errors);
    }

    public IReadOnlyList<int> KillTree(T3CodexProcess root) =>
        KillVerifiedTree(root, T3CodexSessionRestarter.IsT3CodexAppServer);

    internal IReadOnlyList<int> KillVerifiedTree(
        T3CodexProcess root,
        Func<string?, string?, string?, bool> predicate)
    {
        var entries = ReadSnapshotEntries();
        var selfAndAncestors = BuildSelfAndAncestors(entries, Environment.ProcessId);
        if (selfAndAncestors.Contains(root.Id))
            throw new InvalidOperationException("拒绝结束当前工具箱或其父进程。");

        if (!ProcessIdToSessionId((uint)Environment.ProcessId, out var currentSession))
            throw new Win32Exception(Marshal.GetLastWin32Error());

        using var currentIdentity = WindowsIdentity.GetCurrent();
        var currentUser = currentIdentity.User
            ?? throw new InvalidOperationException("无法核实当前 Windows 用户身份。");

        using var rootHandle = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate, false, root.Id);
        if (rootHandle.IsInvalid)
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorInvalidParameter) return [];
            throw new Win32Exception(error);
        }

        if (HasExited(rootHandle)) return [];
        if (!ProcessIdToSessionId((uint)root.Id, out var rootSession) || rootSession != currentSession)
            throw new InvalidOperationException("T3 Codex 进程会话身份在关闭前发生变化，已停止终止。");
        if (!TryVerifyOwner(rootHandle, currentUser, out _))
            throw new InvalidOperationException("T3 Codex 进程所属用户在关闭前发生变化，已停止终止。");
        if (!TryReadImageAndStartTime(rootHandle, out var livePath, out var liveTicks))
        {
            if (HasExited(rootHandle)) return [];
            throw new InvalidOperationException("无法核实 T3 Codex 进程路径或启动时间，已停止终止。");
        }
        if (liveTicks != root.StartedTicks ||
            !string.Equals(livePath, root.Path, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("T3 Codex 进程身份在关闭前发生变化，已停止终止。");
        }
        if (!TryReadCommandLine(rootHandle, out var liveCommandLine, out _))
        {
            if (HasExited(rootHandle)) return [];
            throw new InvalidOperationException("无法核实 T3 Codex 进程命令行，已停止终止。");
        }
        if (!predicate(root.Name, livePath, liveCommandLine))
            throw new InvalidOperationException("T3 Codex 进程命令行特征不符合预期，已停止终止。");

        var descendants = CollectVerifiedDescendants(entries, root.Id, root.StartedTicks, selfAndAncestors, currentSession, currentUser);

        var terminated = new List<int>();
        if (TerminateVerifiedHandle(rootHandle))
            terminated.Add(root.Id);

        foreach (var child in descendants)
        {
            using var childHandle = OpenProcess(ProcessQueryLimitedInformation | ProcessTerminate, false, child.Pid);
            if (childHandle.IsInvalid || HasExited(childHandle)) continue;
            if (!ProcessIdToSessionId((uint)child.Pid, out var childSession) || childSession != currentSession) continue;
            if (!TryVerifyOwner(childHandle, currentUser, out _)) continue;
            if (!TryReadImageAndStartTime(childHandle, out _, out var childLiveTicks)) continue;
            if (childLiveTicks != child.StartedTicks) continue;
            if (TerminateVerifiedHandle(childHandle))
                terminated.Add(child.Pid);
        }

        return terminated;
    }

    public void Delay(CancellationToken token)
    {
        if (token.WaitHandle.WaitOne(150))
            token.ThrowIfCancellationRequested();
    }

    internal static bool TryReadProcessSnapshotForTesting(int pid, out string path, out string commandLine, out long startedTicks)
    {
        path = string.Empty;
        commandLine = string.Empty;
        startedTicks = 0;

        using var handle = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (handle.IsInvalid || HasExited(handle)) return false;
        if (!TryReadImageAndStartTime(handle, out path, out startedTicks)) return false;
        if (!TryReadCommandLine(handle, out commandLine, out _)) return false;
        return true;
    }

    private static List<(int Pid, int ParentPid, string ExeFile)> ReadSnapshotEntries()
    {
        using var snapshot = CreateToolhelp32Snapshot(Th32csSnapProcess, 0);
        if (snapshot.IsInvalid)
            throw new Win32Exception(Marshal.GetLastWin32Error());

        var result = new List<(int, int, string)>();
        var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
        if (!Process32FirstW(snapshot, ref entry))
            return result;

        do
        {
            result.Add(((int)entry.th32ProcessID, (int)entry.th32ParentProcessID, entry.szExeFile ?? string.Empty));
            entry.dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>();
        }
        while (Process32NextW(snapshot, ref entry));

        return result;
    }

    private static HashSet<int> BuildSelfAndAncestors(IReadOnlyList<(int Pid, int ParentPid, string ExeFile)> entries, int startPid)
    {
        var map = new Dictionary<int, int>(entries.Count);
        foreach (var entry in entries)
            map.TryAdd(entry.Pid, entry.ParentPid);

        var set = new HashSet<int>();
        var current = startPid;
        while (current > 0 && set.Add(current))
        {
            if (!map.TryGetValue(current, out var parent) || parent <= 0)
                break;
            current = parent;
        }
        return set;
    }

    private static List<(int Pid, long StartedTicks)> CollectVerifiedDescendants(
        IReadOnlyList<(int Pid, int ParentPid, string ExeFile)> entries,
        int rootPid,
        long rootStartedTicks,
        HashSet<int> selfAndAncestors,
        uint currentSession,
        SecurityIdentifier currentUser)
    {
        var childrenByParent = new Dictionary<int, List<int>>();
        foreach (var entry in entries)
        {
            if (entry.Pid <= 0 || entry.ParentPid <= 0 || entry.Pid == entry.ParentPid) continue;
            if (!childrenByParent.TryGetValue(entry.ParentPid, out var list))
            {
                list = [];
                childrenByParent[entry.ParentPid] = list;
            }
            list.Add(entry.Pid);
        }

        var collected = new List<(int Pid, long StartedTicks)>();
        var visited = new HashSet<int> { rootPid };
        var queue = new Queue<(int Pid, long StartedTicks)>();
        queue.Enqueue((rootPid, rootStartedTicks));

        while (queue.Count > 0)
        {
            var parent = queue.Dequeue();
            if (!childrenByParent.TryGetValue(parent.Pid, out var children)) continue;

            foreach (var childPid in children)
            {
                if (!visited.Add(childPid) || selfAndAncestors.Contains(childPid)) continue;
                using var childHandle = OpenProcess(ProcessQueryLimitedInformation, false, childPid);
                if (childHandle.IsInvalid || HasExited(childHandle)) continue;
                if (!ProcessIdToSessionId((uint)childPid, out var childSession) || childSession != currentSession) continue;
                if (!TryVerifyOwner(childHandle, currentUser, out _)) continue;
                if (!TryReadImageAndStartTime(childHandle, out _, out var childStartedTicks)) continue;
                if (childStartedTicks < parent.StartedTicks) continue;

                collected.Add((childPid, childStartedTicks));
                queue.Enqueue((childPid, childStartedTicks));
            }
        }

        return collected;
    }

    private static bool TerminateVerifiedHandle(SafeProcessHandle handle)
    {
        if (TerminateProcess(handle, 1)) return true;
        var error = Marshal.GetLastWin32Error();
        if (HasExited(handle)) return false;
        throw new Win32Exception(error);
    }

    private static bool TryVerifyOwner(SafeProcessHandle handle, SecurityIdentifier currentUser, out bool accessDenied)
    {
        accessDenied = false;
        if (!OpenProcessToken(handle, 8, out var token))
        {
            var error = Marshal.GetLastWin32Error();
            if (error == ErrorAccessDenied) accessDenied = true;
            return false;
        }
        using (token)
        using (var owner = new WindowsIdentity(token.DangerousGetHandle()))
        {
            return owner.User is not null && owner.User.Equals(currentUser);
        }
    }

    private static bool TryReadImageAndStartTime(SafeProcessHandle handle, out string path, out long startedTicks)
    {
        path = string.Empty;
        startedTicks = 0;

        var buffer = new StringBuilder(32768);
        var size = (uint)buffer.Capacity;
        if (!QueryFullProcessImageNameW(handle, 0, buffer, ref size))
            return false;
        if (!GetProcessTimes(handle, out var created, out _, out _, out _))
            return false;

        path = buffer.ToString();
        startedTicks = DateTime.FromFileTimeUtc(created).Ticks;
        return true;
    }

    private static bool TryReadCommandLine(SafeProcessHandle handle, out string commandLine, out bool accessDenied)
    {
        commandLine = string.Empty;
        accessDenied = false;

        var probeStatus = NtQueryInformationProcess(handle, ProcessCommandLineInformation, 0, 0, out var needed);
        if (probeStatus == StatusAccessDenied)
        {
            accessDenied = true;
            return false;
        }
        if (probeStatus == StatusProcessIsTerminating)
            return false;
        for (var attempt = 0; attempt < 2; attempt++)
        {
            if (needed == 0) return false;
            var buffer = Marshal.AllocHGlobal((int)needed);
            try
            {
                var status = NtQueryInformationProcess(handle, ProcessCommandLineInformation, buffer, needed, out needed);
                if (status == StatusInfoLengthMismatch || status == StatusBufferTooSmall)
                    continue;
                if (status == StatusAccessDenied)
                {
                    accessDenied = true;
                    return false;
                }
                if (status == StatusProcessIsTerminating || status != 0)
                    return false;

                var str = Marshal.PtrToStructure<UNICODE_STRING>(buffer);
                if (str.Buffer == 0 || str.Length == 0)
                {
                    commandLine = string.Empty;
                    return true;
                }

                commandLine = Marshal.PtrToStringUni(str.Buffer, str.Length / 2) ?? string.Empty;
                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return false;
    }

    private static bool HasExited(SafeProcessHandle handle) =>
        GetExitCodeProcess(handle, out var code) && code != 259;

    private sealed class SafeToolhelpSnapshotHandle : SafeHandleMinusOneIsInvalid
    {
        public SafeToolhelpSnapshotHandle() : base(ownsHandle: true) { }
        protected override bool ReleaseHandle() => CloseHandle(handle);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PROCESSENTRY32W
    {
        public uint dwSize;
        public uint cntUsage;
        public uint th32ProcessID;
        public nuint th32DefaultHeapID;
        public uint th32ModuleID;
        public uint cntThreads;
        public uint th32ParentProcessID;
        public int pcPriClassBase;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExeFile;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct UNICODE_STRING
    {
        public ushort Length;
        public ushort MaximumLength;
        public nint Buffer;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeToolhelpSnapshotHandle CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32FirstW(SafeToolhelpSnapshotHandle hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool Process32NextW(SafeToolhelpSnapshotHandle hSnapshot, ref PROCESSENTRY32W lppe);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(nint hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern SafeProcessHandle OpenProcess(uint access, bool inherit, int pid);

    [DllImport("kernel32.dll", EntryPoint = "QueryFullProcessImageNameW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool QueryFullProcessImageNameW(SafeProcessHandle process, uint flags, StringBuilder name, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetProcessTimes(SafeProcessHandle process, out long created, out long exited, out long kernel, out long user);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool TerminateProcess(SafeProcessHandle process, uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetExitCodeProcess(SafeProcessHandle process, out uint exitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool ProcessIdToSessionId(uint pid, out uint sessionId);

    [DllImport("advapi32.dll", SetLastError = true)]
    private static extern bool OpenProcessToken(SafeProcessHandle process, uint access, out SafeAccessTokenHandle token);

    [DllImport("ntdll.dll")]
    private static extern int NtQueryInformationProcess(SafeProcessHandle process, int processInformationClass, nint processInformation, uint processInformationLength, out uint returnLength);
}
