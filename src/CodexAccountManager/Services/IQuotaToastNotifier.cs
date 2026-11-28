namespace CodexAccountManager.Services;

/// <summary>
/// Shows Windows toast notifications for quota alerts. Implemented by the
/// tray icon service via NotifyIcon balloon tips (rendered as native toasts
/// on Windows 10/11, including their built-in system sound).
/// </summary>
public interface IQuotaToastNotifier
{
    void ShowQuotaToast(string title, string message, bool isWarning);
}
