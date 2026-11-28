namespace CodexAccountManager.Models;

public enum ResetCreditOperationStatus { Pending, Unknown, Completed, Rejected }

public sealed class ResetCreditOperation
{
    public string Email { get; set; } = string.Empty;
    public string CreditId { get; set; } = string.Empty;
    public DateTimeOffset ExpiresAt { get; set; }
    public string RequestId { get; set; } = string.Empty;
    public DateTimeOffset SubmittedUtc { get; set; }
    public ResetCreditOperationStatus Status { get; set; }
    public bool HadTransportFailure { get; set; }
    public bool IsAutomatic { get; set; }
    public bool AwaitingQuotaConfirmation { get; set; }
    public bool AutoPauseAcknowledged { get; set; }
    public bool Completed => Status == ResetCreditOperationStatus.Completed;
}
