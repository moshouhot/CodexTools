using System.Text.Json.Serialization;

namespace CodexAccountManager.Models;

public enum AuthParseKind
{
    ChatGpt,
    Unsupported,
    Unrecognized,
}

public sealed record AuthFileInfo(
    AuthParseKind Kind,
    string? Email,
    string? PlanType,
    string? Error)
{
    public bool IsChatGpt => Kind == AuthParseKind.ChatGpt && !string.IsNullOrWhiteSpace(Email);

    public string NormalizedEmail =>
        Email?.Trim().ToLowerInvariant() ?? string.Empty;
}

public sealed class AccountIndexEntry
{
    public string Email { get; set; } = string.Empty;
    public string AuthFileName { get; set; } = string.Empty;
    public string? PlanType { get; set; }
    public DateTimeOffset FirstSeenUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }
}

public enum AccountHealth
{
    Ready,
    NeedsLogin,
    QueryFailed,
    LocalError,
}

public sealed class AccountRecord
{
    public AccountRecord(string email, string authFilePath)
    {
        Email = email;
        AuthFilePath = authFilePath;
    }

    public string Email { get; set; }
    public string NormalizedEmail => Email.Trim().ToLowerInvariant();
    public string AuthFilePath { get; set; }
    public string? PlanType { get; set; }
    public DateTimeOffset FirstSeenUtc { get; set; }
    public DateTimeOffset UpdatedUtc { get; set; }

    [JsonIgnore]
    public AccountHealth Health { get; set; } = AccountHealth.Ready;

    [JsonIgnore]
    public string? LastError { get; set; }

    [JsonIgnore]
    public AccountCache? Cache { get; set; }
}
