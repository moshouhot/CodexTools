using System.Windows;
using CodexAccountManager.Services;
using Dialog = CodexAccountManager.Views.StyledDialogWindow;

namespace CodexAccountManager.ViewModels;

public sealed partial class MainViewModel
{
    public AsyncRelayCommand AbandonRecoveryCommand { get; }
    public bool CanAbandonRecovery => _manager.CanAbandonRecovery;

    private async Task HandleCredentialActionAsync(AccountCardViewModel card, string action)
    {
        if (IsBusy || IsBackgroundRefreshing || OwnerWindow is null) return;
        try
        {
            if (action == "defer")
            {
                await _manager.DismissCredentialAsync(card.Email);
                RefreshCards();
                return;
            }
            var real = await _manager.ReadCurrentAuthConfirmationAsync();
            var stored = await _manager.ReadStoredCredentialFingerprintAsync(card.Email);
            var candidate = card.SelectedCandidate;
            var question = action switch
            {
                "apply" => "将用账号库中的已保存凭据替换当前认证文件。已经运行的 Codex 会话不会自动重启。",
                "accept" => "将保留当前认证文件，并用它更新此账号的账号库。",
                "candidate" when candidate is not null => $"将把所选{candidate.Source}保存到账号库。当前认证文件不会改变；保存后可再应用。",
                _ => throw new InvalidOperationException("请选择有效的凭据候选。"),
            };
            if (Dialog.Show(OwnerWindow, $"账号：{card.Email}\n\n{question}\n\n是否继续？", "确认凭据选择",
                    MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            SetBusy(true, "正在处理凭据…");
            switch (action)
            {
                case "apply":
                    var result = await _manager.ApplyStoredCredentialAsync(card.Email, real,
                        stored ?? throw new InvalidOperationException("账号库凭据不存在。"));
                    _statusText = result.Message;
                    break;
                case "accept":
                    await _manager.AcceptRealCredentialAsync(card.Email, real, stored);
                    _statusText = "已保留当前凭据并更新账号库。";
                    break;
                case "candidate":
                    await _manager.SaveCredentialCandidateAsync(card.Email, candidate!.Id, candidate.Fingerprint, stored);
                    _statusText = "候选已保存到账号库，当前认证文件未改变。";
                    break;
            }
        }
        catch (Exception ex)
        {
            ShowMessage(SafeLogger.Redact(ex.Message), "凭据处理未完成", MessageBoxImage.Warning);
        }
        finally
        {
            SetBusy(false, string.Empty);
            RefreshCards();
            OnPropertyChanged(nameof(StatusText));
        }
    }

    private async Task AbandonRecoveryAsync()
    {
        if (IsBusy || OwnerWindow is null || _manager.RecoveryTransactionId is not { } id) return;
        try
        {
            var confirmation = await _manager.ReadCurrentAuthConfirmationAsync();
            if (Dialog.Show(OwnerWindow,
                    "将保留当前认证文件，仅归档恢复事务和备份。此操作不会恢复登录状态，也不会切换账号。\n\n是否结束此恢复事务？",
                    "结束恢复事务", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
            SetBusy(true, "正在归档恢复事务…");
            await _manager.AbandonRecoveryAsync(id, confirmation);
            _statusText = "恢复事务已归档，当前认证文件未改变。";
        }
        catch (Exception ex) { ShowMessage(SafeLogger.Redact(ex.Message), "归档未完成", MessageBoxImage.Warning); }
        finally { SetBusy(false, string.Empty); RefreshCards(); OnPropertyChanged(nameof(StatusText)); }
    }
}
