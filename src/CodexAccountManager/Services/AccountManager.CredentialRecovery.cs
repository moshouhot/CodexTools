using System.Text.Json;
using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed partial class AccountManager
{
    private sealed record AbandonProgress(string TransactionId, string TransactionPath, string BackupPath,
        string Destination, string? TransactionFingerprint, string? BackupFingerprint, AuthFileConfirmation Confirmation);

    public string? RecoveryTransactionId => _recoveryNotice is null ? null :
        Path.GetFileNameWithoutExtension(string.IsNullOrEmpty(_recoveryNotice.TransactionPath)
            ? _recoveryNotice.BackupPath : _recoveryNotice.TransactionPath);
    public bool CanAbandonRecovery => _recoveryNotice is not null &&
        (!string.IsNullOrEmpty(_recoveryNotice.TransactionPath) || !string.IsNullOrEmpty(_recoveryNotice.BackupPath));

    private async Task<bool> InspectAbandonProgressAsync(CancellationToken ct)
    {
        var progressFile = Directory.EnumerateFiles(_paths.RecoveryDirectory, "abandon-*.json").Order().FirstOrDefault();
        if (progressFile is null) return false;
        // A durable active record survives even if both original artifacts have already moved.
        _recoveryNotice = new(progressFile, string.Empty, null, "待确认的归档事务",
            File.GetCreationTimeUtc(progressFile), RecoveryState.PendingUserAction,
            "恢复事务归档未确认完成，请再次确认当前文件后继续归档。", false);
        await Task.CompletedTask;
        return true;
    }

    public async Task AbandonRecoveryAsync(string transactionId, AuthFileConfirmation acknowledged,
        CancellationToken cancellationToken = default)
    {
        await EnsureInitializedAsync(cancellationToken);
        await _operationGate.WaitAsync(cancellationToken);
        try
        {
            if (!CanAbandonRecovery || transactionId != RecoveryTransactionId)
                throw new InvalidOperationException("恢复事务已变化，请重新查看。");
            if (await ReadCurrentAuthConfirmationAsync(cancellationToken) != acknowledged)
                throw new AuthDataException("当前认证文件已变化，请重新确认；恢复锁仍保持。");
            var notice = _recoveryNotice!;
            AbandonProgress progress;
            string progressPath;
            if (Path.GetFileName(notice.TransactionPath).StartsWith("abandon-", StringComparison.Ordinal))
            {
                progressPath = notice.TransactionPath;
                AbandonProgress? saved;
                try { saved = await JsonStore.ReadAsync<AbandonProgress>(progressPath, cancellationToken); }
                catch (JsonException) { saved = null; }
                if (saved is not null && !string.IsNullOrEmpty(saved.Destination) &&
                    !string.IsNullOrEmpty(saved.TransactionId) && saved.TransactionPath is not null && saved.BackupPath is not null)
                    progress = saved;
                else
                {
                    // Preserve an unreadable progress record as its own artifact. Any original
                    // marker/backup still present is inspected again before unlocking.
                    progressPath = Path.Combine(_paths.RecoveryDirectory, "abandon-" + transactionId + ".json");
                    progress = new(transactionId, notice.TransactionPath, string.Empty,
                        Path.Combine(_paths.RecoveryDirectory, "abandoned", transactionId),
                        Fingerprint(await ReadOptionalAsync(notice.TransactionPath, cancellationToken)), null, acknowledged);
                    await JsonStore.WriteAtomicAsync(progressPath, progress, cancellationToken);
                }
            }
            else
            {
                var destination = Path.Combine(_paths.RecoveryDirectory, "abandoned", transactionId);
                progressPath = Path.Combine(_paths.RecoveryDirectory, "abandon-" + transactionId + ".json");
                progress = new(transactionId, notice.TransactionPath, notice.BackupPath, destination,
                    Fingerprint(await ReadOptionalAsync(notice.TransactionPath, cancellationToken)),
                    Fingerprint(await ReadOptionalAsync(notice.BackupPath, cancellationToken)), acknowledged);
                await JsonStore.WriteAtomicAsync(progressPath, progress, cancellationToken);
            }
            _recoveryNotice = notice with { TransactionPath = progressPath, CanRestorePrevious = false };
            await CheckpointAsync("abandon-after-progress", cancellationToken);
            Directory.CreateDirectory(progress.Destination);
            await ArchiveRecoveryFileAsync(progress.BackupPath, progress.BackupFingerprint, progress.Destination, cancellationToken);
            await CheckpointAsync("abandon-after-backup", cancellationToken);
            await ArchiveRecoveryFileAsync(progress.TransactionPath, progress.TransactionFingerprint, progress.Destination, cancellationToken);
            await CheckpointAsync("abandon-after-transaction", cancellationToken);
            await JsonStore.WriteAtomicAsync(Path.Combine(progress.Destination, "completed.json"), progress, cancellationToken);
            await CheckpointAsync("abandon-after-completed", cancellationToken);
            // Only this final deletion releases the durable lock. Never delete it in a finally block.
            File.Delete(progressPath);
            _recoveryNotice = null;
            await InspectRecoveryAsync(cancellationToken);
            await SyncCurrentAuthCoreAsync(cancellationToken, acceptExternalUpdate: false);
            RaiseAccountsChanged();
        }
        catch
        {
            if (_recoveryNotice is not null) _recoveryNotice = _recoveryNotice with
            { State = RecoveryState.Severe, StatusMessage = "归档尚未确认完成，进度已保留，请重试；后续切换保持锁定。" };
            RaiseAccountsChanged();
            throw;
        }
        finally { _operationGate.Release(); }
    }

    private static async Task ArchiveRecoveryFileAsync(string source, string? fingerprint, string destination, CancellationToken ct)
    {
        if (fingerprint is null) return;
        var target = Path.Combine(destination, Path.GetFileName(source));
        if (File.Exists(source))
        {
            if (Fingerprint(await File.ReadAllBytesAsync(source, ct)) != fingerprint)
                throw new AuthDataException("待归档文件已变化，未覆盖归档内容。");
            File.Move(source, target, overwrite: false);
        }
        if (!File.Exists(target) || Fingerprint(await File.ReadAllBytesAsync(target, ct)) != fingerprint)
            throw new AuthDataException("归档内容读回失败，已保持恢复锁。");
    }

    private async Task<RecoveryAssessment> AssessFingerprintRecoveryAsync(RecoveryTransaction transaction, CancellationToken ct)
    {
        if (transaction.SchemaVersion == 1)
        {
            var legacyBackup = await ReadOptionalAsync(transaction.BackupPath, ct);
            var info = legacyBackup is null ? null : _parser.ParseBytes(legacyBackup);
            return RecoveryAssessment.Blocked("旧事务没有内容指纹，请显式恢复已校验备份或保留当前文件并结束恢复。",
                info is { IsChatGpt: true } && info.NormalizedEmail == NormalizeEmailOrNull(transaction.PreviousEmail));
        }
        if (transaction.SchemaVersion != 2 || transaction.PreviousExistence == PreviousExistence.Unknown ||
            string.IsNullOrEmpty(transaction.TargetFingerprint) ||
            (transaction.PreviousExistence == PreviousExistence.Present && string.IsNullOrEmpty(transaction.PreviousFingerprint)) ||
            (transaction.PreviousExistence == PreviousExistence.Absent &&
                (transaction.PreviousFingerprint is not null || !string.IsNullOrEmpty(transaction.BackupPath))))
            return RecoveryAssessment.Blocked("旧格式或不完整事务无法按内容判定，请恢复备份或显式放弃事务。", false);
        var actual = await ReadOptionalAsync(_paths.AuthFile, ct);
        var actualFingerprint = Fingerprint(actual);
        var backup = await ReadOptionalAsync(transaction.BackupPath, ct);
        var canRestore = transaction.PreviousExistence == PreviousExistence.Present &&
            Fingerprint(backup) == transaction.PreviousFingerprint;
        if (actualFingerprint == transaction.TargetFingerprint ||
            (transaction.PreviousExistence == PreviousExistence.Present && actualFingerprint == transaction.PreviousFingerprint) ||
            (transaction.PreviousExistence == PreviousExistence.Absent && actual is null))
            return RecoveryAssessment.Resolved("真实凭据内容与事务快照一致", canRestore);
        return RecoveryAssessment.Blocked("真实凭据与事务两端快照均不相同，未自动覆盖。", canRestore);
    }
}
