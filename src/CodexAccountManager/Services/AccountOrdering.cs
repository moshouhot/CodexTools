using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

/// <summary>
/// Fixed account list ordering: first-seen order, then email as a stable
/// tie-breaker. Deliberately independent of the current default account so
/// switching never reorders the list.
/// </summary>
public static class AccountOrdering
{
    public static IEnumerable<AccountRecord> OrderFixed(IEnumerable<AccountRecord> accounts) =>
        accounts
            .OrderBy(account => account.FirstSeenUtc)
            .ThenBy(account => account.Email, StringComparer.OrdinalIgnoreCase);
}
