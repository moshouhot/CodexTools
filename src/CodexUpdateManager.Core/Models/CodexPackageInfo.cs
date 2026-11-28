namespace CodexUpdateManager.Core.Models;

public sealed record CodexPackageInfo(
    string Name,
    string Version,
    string PackageFullName,
    string PackageFamilyName,
    string InstallLocation,
    string Publisher,
    string? ApplicationVersion = null,
    string Status = "Unknown",
    string Architecture = "",
    string SignatureKind = "");
