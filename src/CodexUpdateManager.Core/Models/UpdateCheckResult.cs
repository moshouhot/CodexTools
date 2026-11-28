namespace CodexUpdateManager.Core.Models;

public sealed record UpdateCheckResult(
    CodexPackageInfo Current,
    string? StagedTargetVersion,
    string? StagedTargetPackageFullName,
    DateTimeOffset CheckedAt,
    CodexPackageInfo? Target = null,
    bool RequiresElevation = false)
{
    public bool HasStagedUpdate => !string.IsNullOrWhiteSpace(StagedTargetVersion);
    public bool IsReady => HasStagedUpdate && !RequiresElevation && Target?.Status == "Ok";
    public bool CanAttemptInstall => IsReady || (HasStagedUpdate && (RequiresElevation || Target?.Status == "Servicing"));
    public string TargetStatus => RequiresElevation ? "未核实" : Target?.Status ?? "—";
}
