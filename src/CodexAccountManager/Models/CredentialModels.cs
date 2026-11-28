using CodexAccountManager.Services;

namespace CodexAccountManager.Models;

public enum SnapshotState { Absent, Invalid, OtherAccount, Match }
public enum CredentialDecision
{
    NoChange, RealChangedOnly, StoredChangedOnly, Conflict, AdoptReal,
    PendingNoBaseline, Undecidable, AbsentBoth, Invalid,
}

public sealed record SnapshotObservation(SnapshotState State, string? Fingerprint, string? NormalizedEmail)
{
    public static SnapshotObservation Observe(byte[]? bytes, string email)
    {
        if (bytes is null) return new(SnapshotState.Absent, null, null);
        var info = new AuthFileParser().ParseBytes(bytes);
        return new(!info.IsChatGpt ? SnapshotState.Invalid : info.NormalizedEmail == email
            ? SnapshotState.Match : SnapshotState.OtherAccount, AuthFileParser.ComputeFingerprint(bytes), info.NormalizedEmail);
    }
}

public sealed record SnapshotBaseline
{
    public string NormalizedEmail { get; }
    public string RealFingerprint { get; }
    public string StoredFingerprint { get; }

    public SnapshotBaseline(string normalizedEmail, string realFingerprint, string storedFingerprint)
    {
        if (string.IsNullOrEmpty(realFingerprint) || realFingerprint != storedFingerprint)
            throw new ArgumentException("A baseline requires identical, present snapshots.");
        NormalizedEmail = normalizedEmail;
        RealFingerprint = realFingerprint;
        StoredFingerprint = storedFingerprint;
    }
}

public static class CredentialDecisions
{
    public static CredentialDecision Decide(SnapshotObservation real, SnapshotObservation stored, SnapshotBaseline? baseline)
    {
        if (real.State is SnapshotState.Invalid or SnapshotState.OtherAccount ||
            stored.State is SnapshotState.Invalid or SnapshotState.OtherAccount) return CredentialDecision.Invalid;
        if (real.State == SnapshotState.Absent && stored.State == SnapshotState.Absent) return CredentialDecision.AbsentBoth;
        if (real.State == SnapshotState.Match && stored.State == SnapshotState.Match && real.Fingerprint == stored.Fingerprint)
            return CredentialDecision.NoChange;
        if (real.State == SnapshotState.Absent) return CredentialDecision.PendingNoBaseline;
        if (stored.State == SnapshotState.Absent) return baseline is null ? CredentialDecision.AdoptReal : CredentialDecision.Undecidable;
        if (baseline is null) return CredentialDecision.Undecidable;
        if (stored.Fingerprint == baseline.StoredFingerprint) return CredentialDecision.RealChangedOnly;
        if (real.Fingerprint == baseline.RealFingerprint) return CredentialDecision.StoredChangedOnly;
        return CredentialDecision.Conflict;
    }
}

public enum UpsertOutcome { Applied, SkippedUnchanged, SkippedStale, SkippedIdentityMismatch }
public readonly record struct CasResult(UpsertOutcome Outcome, AccountRecord? Record);

public sealed record CredentialPendingState(
    string Email, CredentialDecision Decision, string? RealFingerprint, string? StoredFingerprint,
    DateTimeOffset DetectedUtc, bool IsDeferred = false,
    string? RealCopy = null, string? StoredCopy = null);

public sealed record CredentialCandidate(string Id, string Email, string Fingerprint, DateTimeOffset CreatedUtc, string Source)
{
    public string Display => $"{CreatedUtc.ToLocalTime():MM-dd HH:mm:ss} · {Source} · {Fingerprint[..12]}";
}

public readonly record struct AuthFileConfirmation(bool Exists, string? Fingerprint);
public enum PreviousExistence { Unknown, Present, Absent }
