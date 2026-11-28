using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public interface ICodexService
{
    CodexCliInfo DetectCli(string? configuredPath = null);

    Task<CodexRateLimitQueryResult> QueryRateLimitsAsync(
        AccountRecord account,
        string codexPath,
        bool includeResetCredits = false,
        CancellationToken cancellationToken = default);

    Task<ResetCreditsQueryResult> QueryResetCreditsAsync(
        AccountRecord account,
        CancellationToken cancellationToken = default);

    Task<ResetCreditConsumeResult> ConsumeResetCreditAsync(
        AccountRecord account,
        string creditId,
        string redeemRequestId,
        CancellationToken cancellationToken = default);

    Task<CodexDetailsQueryResult> QueryDetailsAsync(
        AccountRecord account,
        string codexPath,
        CancellationToken cancellationToken = default);

    Task<LoginWorkflowResult> LoginAsync(
        string codexPath,
        string? expectedEmail,
        IProgress<LoginProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
