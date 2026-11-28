using System.Collections.Concurrent;
using System.Text.Json;
using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

/// <summary>Deterministic disk-boundary fault seam; production does not install a hook.</summary>
public interface ICredentialPersistenceHooks
{
    Task CheckpointAsync(string checkpoint, CancellationToken cancellationToken);
}

public sealed partial class AccountManager
{
    private readonly ConcurrentDictionary<string, CredentialPendingState> _credentialStates = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, AccountRecord> _candidateAccounts = new(StringComparer.Ordinal);
    private readonly ICredentialPersistenceHooks? _persistenceHooks;
    private string CredentialStateDirectory => Path.Combine(_paths.DataRoot, "state");
    private string ConflictRoot => Path.Combine(_paths.DataRoot, "conflicts");
    private static string CredentialKey(string email) => Uri.EscapeDataString(email.Trim().ToLowerInvariant());
    private string ConflictDirectory(string email) => Path.Combine(ConflictRoot, CredentialKey(email));
    private string BaselinePath(string email) => Path.Combine(CredentialStateDirectory, CredentialKey(email) + ".snapshot.json");
    private string PendingPath(string email) => Path.Combine(ConflictDirectory(email), "state.json");
    private static string? Fingerprint(byte[]? bytes) => bytes is null ? null : AuthFileParser.ComputeFingerprint(bytes);
    private static async Task<byte[]?> ReadOptionalAsync(string path, CancellationToken ct) =>
        File.Exists(path) ? await File.ReadAllBytesAsync(path, ct) : null;
    private Task CheckpointAsync(string name, CancellationToken ct) =>
        _persistenceHooks?.CheckpointAsync(name, ct) ?? Task.CompletedTask;

    public CredentialPendingState? GetCredentialState(string email) =>
        _credentialStates.GetValueOrDefault(email.Trim().ToLowerInvariant());

    public async Task<string?> ReadStoredCredentialFingerprintAsync(string email, CancellationToken cancellationToken = default)
    {
        var account = _accountStore.Find(email);
        return account is null ? null : Fingerprint(await ReadOptionalAsync(account.AuthFilePath, cancellationToken));
    }

    public IReadOnlyList<CredentialCandidate> GetCredentialCandidates(string email)
    {
        email = email.Trim().ToLowerInvariant();
        var directory = ConflictDirectory(email);
        if (!Directory.Exists(directory)) return [];
        var result = new List<CredentialCandidate>();
        foreach (var file in Directory.EnumerateFiles(directory, "pending-*.json"))
        {
            var bytes = File.ReadAllBytes(file);
            var info = _parser.ParseBytes(bytes);
            if (!info.IsChatGpt || info.NormalizedEmail != email) continue;
            result.Add(new(Path.GetFileName(file), email, Fingerprint(bytes)!, File.GetCreationTimeUtc(file),
                Path.GetFileName(file).StartsWith("pending-login-", StringComparison.Ordinal) ? "登录候选" : "导入候选"));
        }
        return result.OrderByDescending(c => c.CreatedUtc).ToList();
    }

    private async Task SaveCredentialCandidateAsync(byte[] bytes, string source, CancellationToken ct)
    {
        var info = _parser.ParseBytes(bytes);
        if (!info.IsChatGpt) throw new AuthDataException("候选凭据无法识别。");
        var directory = ConflictDirectory(info.NormalizedEmail);
        Directory.CreateDirectory(directory);
        var prefix = source == "登录" ? "pending-login-" : "pending-import-";
        var path = Path.Combine(directory, prefix + Guid.NewGuid().ToString("N") + ".json");
        await AtomicFile.WriteAllBytesAtomicAsync(path, bytes, ct);
        if (_accountStore.Find(info.NormalizedEmail) is null)
            _candidateAccounts[info.NormalizedEmail] = new(info.Email!, path);
    }

    private async Task LoadCredentialStatesAsync(CancellationToken ct)
    {
        if (!Directory.Exists(ConflictRoot)) return;
        foreach (var directory in Directory.EnumerateDirectories(ConflictRoot))
        {
            var statePath = Path.Combine(directory, "state.json");
            if (File.Exists(statePath))
            {
                try
                {
                    var state = await JsonStore.ReadAsync<CredentialPendingState>(statePath, ct);
                    if (state is not null && PendingPath(state.Email) == statePath) _credentialStates[state.Email] = state;
                }
                catch (Exception ex) when (ex is JsonException or ArgumentException)
                {
                    File.Move(statePath, statePath + ".corrupt-" + Guid.NewGuid().ToString("N"));
                    _logger.Warn("凭据待处理记录损坏，已保留并将按磁盘重新判定。");
                }
            }
            foreach (var candidate in Directory.EnumerateFiles(directory, "pending-*.json"))
            {
                var info = _parser.ParseBytes(await File.ReadAllBytesAsync(candidate, ct));
                if (info.IsChatGpt && _accountStore.Find(info.NormalizedEmail) is null)
                    _candidateAccounts[info.NormalizedEmail] = new(info.Email!, candidate);
            }
        }
    }

    private async Task<SnapshotBaseline?> ReadBaselineAsync(string email, CancellationToken ct)
    {
        var path = BaselinePath(email);
        if (!File.Exists(path)) return null;
        try
        {
            var baseline = await JsonStore.ReadAsync<SnapshotBaseline>(path, ct);
            return baseline?.NormalizedEmail == email ? baseline : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            _logger.Warn("共同凭据快照无法识别，按无基线处理，不猜测更新方向。");
            return null;
        }
    }

    private async Task WriteAgreedBaselineAsync(string email, byte[] bytes, CancellationToken ct)
    {
        var fp = Fingerprint(bytes)!;
        var baseline = await ReadBaselineAsync(email, ct);
        if (baseline?.RealFingerprint != fp)
            await JsonStore.WriteAtomicAsync(BaselinePath(email), new SnapshotBaseline(email, fp, fp), ct);
        await CheckpointAsync("credential-after-baseline", ct);
        _credentialStates.TryRemove(email, out _);
        var pendingPath = PendingPath(email);
        if (File.Exists(pendingPath)) File.Delete(pendingPath);
        await CheckpointAsync("credential-after-state", ct);
        _candidateAccounts.TryRemove(email, out _);
    }

    private async Task RecordPendingAsync(string email, CredentialDecision decision, byte[]? real, byte[]? stored, CancellationToken ct)
    {
        var r = Fingerprint(real);
        var s = Fingerprint(stored);
        var prior = GetCredentialState(email);
        if (prior is not null && prior.RealFingerprint == r && prior.StoredFingerprint == s && prior.Decision == decision) return;
        var directory = ConflictDirectory(email);
        Directory.CreateDirectory(directory);
        var id = Guid.NewGuid().ToString("N");
        string? realCopy = null, storedCopy = null;
        if (real is not null)
        {
            realCopy = id + "-real.json";
            await AtomicFile.WriteAllBytesAtomicAsync(Path.Combine(directory, realCopy), real, ct);
        }
        if (stored is not null)
        {
            storedCopy = id + "-stored.json";
            await AtomicFile.WriteAllBytesAtomicAsync(Path.Combine(directory, storedCopy), stored, ct);
        }
        var state = new CredentialPendingState(email, decision, r, s, DateTimeOffset.UtcNow, false, realCopy, storedCopy);
        await JsonStore.WriteAtomicAsync(PendingPath(email), state, ct);
        _credentialStates[email] = state;
    }

    // Caller holds the shared operation gate. A different currently active account is not this account's R snapshot.
    private async Task RecomputeCredentialStateCoreAsync(string email, bool acceptExternalUpdate, CancellationToken ct)
    {
        var real = await ReadOptionalAsync(_paths.AuthFile, ct);
        var info = real is null ? null : _parser.ParseBytes(real);
        if (info is { IsChatGpt: true } && info.NormalizedEmail != email) return;
        var account = _accountStore.Find(email);
        var stored = account is null ? null : await ReadOptionalAsync(account.AuthFilePath, ct);
        var decision = CredentialDecisions.Decide(SnapshotObservation.Observe(real, email),
            SnapshotObservation.Observe(stored, email), await ReadBaselineAsync(email, ct));
        if (decision == CredentialDecision.NoChange)
        {
            await WriteAgreedBaselineAsync(email, real!, ct);
            return;
        }
        if (decision == CredentialDecision.AbsentBoth) return;
        if (acceptExternalUpdate && !RecoveryBlocked && decision is CredentialDecision.RealChangedOnly or CredentialDecision.AdoptReal)
        {
            var cas = await _accountStore.UpsertRawIfAsync(real!, email, Fingerprint(stored), ct);
            if (cas.Outcome is UpsertOutcome.Applied or UpsertOutcome.SkippedUnchanged)
            {
                await CheckpointAsync("credential-after-write", ct);
                if (Fingerprint(await ReadOptionalAsync(_paths.AuthFile, ct)) == Fingerprint(real))
                {
                    await WriteAgreedBaselineAsync(email, real!, ct);
                    return;
                }
            }
            // Do not advance a baseline after an external writer or a conditional-update failure.
            real = await ReadOptionalAsync(_paths.AuthFile, ct);
            account = _accountStore.Find(email);
            stored = account is null ? null : await ReadOptionalAsync(account.AuthFilePath, ct);
            decision = CredentialDecision.Conflict;
        }
        await RecordPendingAsync(email, decision, real, stored, ct);
    }

    private async Task AfterImportCredentialAsync(string email, CancellationToken ct)
    {
        await RecomputeCredentialStateCoreAsync(email, false, ct);
        RaiseAccountsChanged();
    }

    public async Task AcceptRealCredentialAsync(string email, AuthFileConfirmation realConfirmation,
        string? storedFingerprint, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (RecoveryBlocked) throw new RecoveryBlockedException(_recoveryNotice!);
            email = email.Trim().ToLowerInvariant();
            var bytes = await ReadOptionalAsync(_paths.AuthFile, cancellationToken);
            if (bytes is null || !realConfirmation.Exists || Fingerprint(bytes) != realConfirmation.Fingerprint ||
                SnapshotObservation.Observe(bytes, email).State != SnapshotState.Match)
                throw new AuthDataException("当前凭据已变化、无效或不属于此账号，请重新查看后选择。");
            var cas = await _accountStore.UpsertRawIfAsync(bytes, email, storedFingerprint, cancellationToken);
            if (cas.Outcome is not (UpsertOutcome.Applied or UpsertOutcome.SkippedUnchanged))
                throw new AuthDataException("账号库已变化，请重新查看后选择。");
            await CheckpointAsync("credential-after-write", cancellationToken);
            await RecomputeCredentialStateCoreAsync(email, false, cancellationToken);
            RaiseAccountsChanged();
        }
        finally { _operationGate.Release(); }
    }

    public async Task DismissCredentialAsync(string email, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            email = email.Trim().ToLowerInvariant();
            await RecomputeCredentialStateCoreAsync(email, false, cancellationToken);
            if (GetCredentialState(email) is { } state)
            {
                state = state with { IsDeferred = true };
                await JsonStore.WriteAtomicAsync(PendingPath(email), state, cancellationToken);
                _credentialStates[email] = state;
            }
            RaiseAccountsChanged();
        }
        finally { _operationGate.Release(); }
    }

    public async Task SaveCredentialCandidateAsync(string email, string candidateId, string candidateFingerprint,
        string? expectedStoredFingerprint, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (RecoveryBlocked) throw new RecoveryBlockedException(_recoveryNotice!);
            email = email.Trim().ToLowerInvariant();
            var candidate = GetCredentialCandidates(email).FirstOrDefault(c => c.Id == candidateId && c.Fingerprint == candidateFingerprint)
                ?? throw new AuthDataException("候选已变化，请重新选择。");
            var path = Path.Combine(ConflictDirectory(email), candidate.Id);
            var bytes = await File.ReadAllBytesAsync(path, cancellationToken);
            if (Fingerprint(bytes) != candidateFingerprint) throw new AuthDataException("候选已变化，请重新选择。");
            var cas = await _accountStore.UpsertRawIfAsync(bytes, email, expectedStoredFingerprint, cancellationToken);
            if (cas.Outcome is not (UpsertOutcome.Applied or UpsertOutcome.SkippedUnchanged))
                throw new AuthDataException("账号库已变化，候选仍保留，请重新选择。");
            // This only saves the selected candidate. Applying auth.json remains a separate explicit action.
            var resolved = Path.Combine(ConflictDirectory(email), "resolved");
            Directory.CreateDirectory(resolved);
            File.Move(path, Path.Combine(resolved, candidate.Id), false);
            _candidateAccounts.TryRemove(email, out _);
            await RecomputeCredentialStateCoreAsync(email, false, cancellationToken);
            RaiseAccountsChanged();
        }
        finally { _operationGate.Release(); }
    }

    public async Task<AuthFileConfirmation> ReadCurrentAuthConfirmationAsync(CancellationToken cancellationToken = default)
    {
        var bytes = await ReadOptionalAsync(_paths.AuthFile, cancellationToken);
        return new(bytes is not null, Fingerprint(bytes));
    }

    public async Task<SwitchOutcome> ApplyStoredCredentialAsync(string email, AuthFileConfirmation realConfirmation,
        string storedFingerprint, CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try { return await SwitchCredentialCoreAsync(email, realConfirmation, storedFingerprint, cancellationToken); }
        finally { _operationGate.Release(); }
    }
}
