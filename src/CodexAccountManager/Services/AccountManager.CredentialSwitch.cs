using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed partial class AccountManager
{
    // All Manager-owned writers, including Transfer.ImportAsync, hold _operationGate for the whole commit.
    private async Task<SwitchOutcome> SwitchCredentialCoreAsync(string email, AuthFileConfirmation? confirmation,
        string? confirmedTargetFingerprint, CancellationToken ct)
    {
        if (_recoveryNotice is null) await InspectRecoveryAsync(ct);
        if (_recoveryNotice is not null) throw new RecoveryBlockedException(_recoveryNotice);
        var target = _accountStore.Find(email) ?? throw new InvalidOperationException("目标账号不在账号库中。");
        var targetBytes = await _accountStore.ReadRawAsync(target, ct);
        var targetInfo = _parser.ParseBytes(targetBytes);
        if (!targetInfo.IsChatGpt || targetInfo.NormalizedEmail != target.NormalizedEmail)
            throw new AuthDataException("目标账号文件损坏或邮箱与账号卡片不匹配，已拒绝切换。");
        var previousBytes = await ReadOptionalAsync(_paths.AuthFile, ct);
        var previousInfo = previousBytes is null ? null : _parser.ParseBytes(previousBytes);
        if (previousInfo is { IsChatGpt: false })
            throw new AuthDataException(previousInfo.Error ?? "当前认证文件无法识别，已拒绝覆盖。");
        var previousFingerprint = Fingerprint(previousBytes);
        var targetFingerprint = Fingerprint(targetBytes)!;
        if (confirmation is { } shown && (shown.Exists != (previousBytes is not null) ||
            shown.Fingerprint != previousFingerprint || confirmedTargetFingerprint != targetFingerprint))
            throw new AuthDataException("凭据在确认期间已变化，请重新查看后应用。");

        if (previousFingerprint == targetFingerprint)
        {
            _currentDefaultEmail = target.NormalizedEmail;
            _currentAuthError = null;
            await WriteAgreedBaselineAsync(target.NormalizedEmail, targetBytes, ct);
            RaiseAccountsChanged();
            return new(true, "该账号已经是当前默认账号，且凭据完全相同。");
        }
        if (previousInfo is { IsChatGpt: true })
        {
            if (previousInfo.NormalizedEmail == target.NormalizedEmail)
                await RecordPendingAsync(target.NormalizedEmail, CredentialDecision.StoredChangedOnly, previousBytes, targetBytes, ct);
            else
                await RecomputeCredentialStateCoreAsync(previousInfo.NormalizedEmail, true, ct);
        }

        // External processes do not share our gate. Detect changes without claiming an OS-wide transaction.
        if (Fingerprint(await ReadOptionalAsync(target.AuthFilePath, ct)) != targetFingerprint ||
            Fingerprint(await ReadOptionalAsync(_paths.AuthFile, ct)) != previousFingerprint)
            throw new AuthDataException("提交前凭据已变化，本次未替换认证文件，请重新查看。");

        var id = $"switch-{DateTime.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        var backup = previousBytes is null ? string.Empty : Path.Combine(_paths.RecoveryDirectory, id + ".auth");
        var marker = Path.Combine(_paths.RecoveryDirectory, id + ".json");
        if (previousBytes is not null) await AtomicFile.WriteAllBytesAtomicAsync(backup, previousBytes, ct);
        var transaction = new RecoveryTransaction(id, _paths.AuthFile, backup, previousInfo?.Email,
            target.Email, DateTimeOffset.UtcNow, 2, previousBytes is null ? PreviousExistence.Absent : PreviousExistence.Present,
            previousFingerprint, targetFingerprint);
        await JsonStore.WriteAtomicAsync(marker, transaction, ct);
        _recoveryNotice = new(marker, backup, previousInfo?.Email, target.Email, transaction.CreatedUtc,
            RecoveryState.PendingUserAction, "凭据切换事务尚未完成。", previousBytes is not null);
        var temporary = Path.Combine(_paths.CodexHome, $".auth.json.{id}.tmp");
        var replaced = false;
        try
        {
            await WriteFlushedFileAsync(temporary, targetBytes, ct);
            if (Fingerprint(await ReadOptionalAsync(_paths.AuthFile, ct)) != previousFingerprint)
                throw new AuthDataException("外部程序在提交前改变了认证文件，已保留现场。");
            AtomicFile.ReplaceExistingFile(temporary, _paths.AuthFile);
            replaced = true;
            await _switchHooks.AfterAtomicReplaceAsync(target.NormalizedEmail, false, ct);
            if (Fingerprint(await ReadOptionalAsync(_paths.AuthFile, ct)) != targetFingerprint ||
                Fingerprint(await ReadOptionalAsync(target.AuthFilePath, ct)) != targetFingerprint)
                throw new AuthDataException("切换后内容与目标不一致，已停止自动处理。");
            await CheckpointAsync("credential-after-write", ct);
            await WriteAgreedBaselineAsync(target.NormalizedEmail, targetBytes, ct);
            var clean = TryFinalizeRecovery(marker, backup);
            _recoveryNotice = clean ? null : _recoveryNotice! with
            { StatusMessage = "凭据已应用，但事务清理失败，请重新检查恢复状态。" };
            _currentDefaultEmail = target.NormalizedEmail;
            _currentAuthError = null;
            target.Health = AccountHealth.Ready;
            target.LastError = null;
            AuthFileReplaced?.Invoke(targetBytes);
            RaiseAccountsChanged();
            return new(true, clean ? "凭据已应用。新启动的 Codex 将使用它；已运行的会话可能仍使用原凭据。"
                : "凭据已应用，但事务清理失败，后续切换仍锁定。");
        }
        catch (Exception error)
        {
            AtomicFile.TryDelete(temporary);
            try
            {
                var current = await ReadOptionalAsync(_paths.AuthFile, CancellationToken.None);
                var actual = Fingerprint(current);
                // Never restore an old snapshot over a third-party writer's different content.
                if (actual != targetFingerprint && actual != previousFingerprint)
                {
                    await RecordPendingAsync(target.NormalizedEmail, CredentialDecision.Conflict, current, targetBytes, CancellationToken.None);
                    throw new AuthDataException("检测到外部凭据变化，未用旧备份覆盖；请处理恢复事务。");
                }
                if (replaced && actual == targetFingerprint)
                {
                    if (previousBytes is null) File.Delete(_paths.AuthFile);
                    else
                    {
                        await AtomicFile.WriteAllBytesAtomicAsync(_paths.AuthFile, previousBytes, CancellationToken.None);
                        await _switchHooks.AfterAtomicReplaceAsync(previousInfo!.NormalizedEmail, true, CancellationToken.None);
                    }
                }
                if (Fingerprint(await ReadOptionalAsync(_paths.AuthFile, CancellationToken.None)) != previousFingerprint)
                    throw new AuthDataException("回滚内容读回失败。");
                var clean = TryFinalizeRecovery(marker, backup);
                _recoveryNotice = clean ? null : _recoveryNotice! with
                { StatusMessage = "原凭据已恢复，但事务清理失败，请重新检查恢复状态。" };
                _currentDefaultEmail = previousInfo?.NormalizedEmail;
                _currentAuthError = null;
                // A baseline written before a later disk failure is no longer agreed after rollback.
                if (File.Exists(BaselinePath(target.NormalizedEmail))) File.Delete(BaselinePath(target.NormalizedEmail));
                RaiseAccountsChanged();
                return new(false, "应用失败，原凭据已恢复：" + SafeLogger.Redact(error.Message));
            }
            catch (Exception rollbackError)
            {
                _recoveryNotice = _recoveryNotice! with
                { State = RecoveryState.Severe, StatusMessage = "凭据未被确认恢复，已保留事务并锁定后续切换。" };
                RaiseAccountsChanged();
                throw new CriticalRecoveryException(_recoveryNotice.StatusMessage, new AggregateException(error, rollbackError));
            }
        }
    }
}
