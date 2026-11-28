namespace CodexUpdateManager.Core.Models;

public sealed record RunningCodexConfirmation(string CurrentVersion, string TargetVersion,
    string CurrentLocation, string TargetLocation);
