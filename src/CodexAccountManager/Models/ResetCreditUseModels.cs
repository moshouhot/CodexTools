namespace CodexAccountManager.Models;

public enum ResetCreditConsumeCode
{
    Reset,
    AlreadyRedeemed,
    NoCredit,
    NothingToReset,
    Rejected,
    Unknown,
}

public sealed record ResetCreditConsumeResult(ResetCreditConsumeCode Code);

public sealed record ResetCreditUseOutcome(bool IsSuccess, bool IsUnknown, string Message);
