namespace CodexUpdateManager.Core.Models;

public sealed record ElevatedInstallResult(
    bool Success,
    string Message,
    string? InstalledVersion = null,
    bool OutcomeUnknown = false,
    bool Cancelled = false,
    string? OperationId = null,
    string? TargetPackageFullName = null,
    string? RelaunchWarning = null);
