using System.Diagnostics;
using System.Windows;
using WpfMessageBox = CodexAccountManager.Views.StyledDialogWindow;

using CodexAccountManager.Services;

namespace CodexAccountManager.Views;

public partial class SettingsWindow : Window
{
    private readonly AccountManager _manager;
    private bool _rendering;

    public SettingsWindow(AccountManager manager)
    {
        InitializeComponent();
        _manager = manager;
        Render();
        _manager.AccountsChanged += OnAccountsChanged;
        Closed += (_, _) => _manager.AccountsChanged -= OnAccountsChanged;
    }

    private void OnAccountsChanged(object? sender, EventArgs e) => Dispatcher.BeginInvoke(new Action(Render));

    private void Render()
    {
        _rendering = true;
        try
        {
            AccountsPathText.Text = _manager.Paths.AccountsDirectory;
            LogsPathText.Text = _manager.Paths.LogsDirectory;
            CliPathText.Text = _manager.CliInfo.Path ?? "未检测到 codex CLI";
            CliVersionText.Text = _manager.CliInfo.Version ?? string.Empty;
            StartWithWindowsCheckBox.IsChecked = _manager.StartWithWindows;
            MinimizeToTrayCheckBox.IsChecked = _manager.MinimizeToTray;
            AutoResetCreditsCheckBox.IsChecked = _manager.Settings.AutoResetCreditsEnabled;
            AutoResetLeadComboBox.SelectedIndex = _manager.Settings.AutoResetCreditsLeadMinutes == 5 ? 0 : 1;
            AutoResetStatusText.Text = _manager.AutoResetStatusText;
            AcknowledgeResetPauseButton.IsEnabled = _manager.AutoResetPausedAccountCount > 0;
        }
        finally
        {
            _rendering = false;
        }
    }

    private async void AutoReset_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_rendering || _manager is null) return;
        var enabled = AutoResetCreditsCheckBox.IsChecked == true;
        if (enabled && WpfMessageBox.Show(this,
                "启用后，账号库全部账号在券即将到期且周剩余额度低于 90% 时，会自动使用最早到期的一张完全重置券（每周 + 5 小时），无需逐张确认。\n\n程序须保持运行，可隐藏到托盘；退出或休眠期间不执行。确定启用？",
                "启用自动用券", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
        { Render(); return; }
        await SaveAutoResetOptionsAsync(enabled);
    }

    private async void AutoResetLead_OnChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_rendering || _manager is null) return;
        await SaveAutoResetOptionsAsync(AutoResetCreditsCheckBox.IsChecked == true);
    }

    private async Task SaveAutoResetOptionsAsync(bool enabled)
    {
        AutoResetCreditsCheckBox.IsEnabled = false;
        AutoResetLeadComboBox.IsEnabled = false;
        try { await _manager.SetAutoResetCreditsAsync(enabled, AutoResetLeadComboBox.SelectedIndex == 0 ? 5 : 10); }
        catch (Exception ex) { WpfMessageBox.Show(this, SafeLogger.Redact(ex.Message), "设置失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
        finally { Render(); AutoResetCreditsCheckBox.IsEnabled = true; AutoResetLeadComboBox.IsEnabled = true; }
    }

    private async void AcknowledgeResetPause_OnClick(object sender, RoutedEventArgs e)
    {
        if (WpfMessageBox.Show(this,
                "请先查看相关账号的券列表和周额度，确认是否已使用。解除暂停后，其他符合条件的券可能自动使用；未确认的原券不会自动重发，显式手动重试仍复用原请求标识。\n\n确认已核对，并解除自动暂停？",
                "解除自动暂停", MessageBoxButton.YesNo, MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes) return;
        try { await _manager.AcknowledgeAutoResetPauseAsync(); Render(); }
        catch (Exception ex) { WpfMessageBox.Show(this, SafeLogger.Redact(ex.Message), "核对失败", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }

    private async void Option_OnChanged(object sender, RoutedEventArgs e)
    {
        if (_rendering) return;

        try
        {
            if (ReferenceEquals(sender, StartWithWindowsCheckBox))
                await _manager.SetStartWithWindowsAsync(StartWithWindowsCheckBox.IsChecked == true);
            else if (ReferenceEquals(sender, MinimizeToTrayCheckBox))
                await _manager.SetMinimizeToTrayAsync(MinimizeToTrayCheckBox.IsChecked == true);
        }
        catch (Exception ex)
        {
            Render();
            WpfMessageBox.Show(this, SafeLogger.Redact(ex.Message), "设置失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private async void RedetectCli_OnClick(object sender, RoutedEventArgs e)
    {
        try
        {
            await _manager.RedetectCliAsync();
            Render();
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(this, SafeLogger.Redact(ex.Message), "检测失败", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OpenAccounts_OnClick(object sender, RoutedEventArgs e) => OpenFolder(_manager.Paths.AccountsDirectory);
    private void OpenLogs_OnClick(object sender, RoutedEventArgs e) => OpenFolder(_manager.Paths.LogsDirectory);
    private void CloseButton_OnClick(object sender, RoutedEventArgs e) => Close();

    private static void OpenFolder(string path)
    {
        try
        {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{path}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            WpfMessageBox.Show(SafeLogger.Redact(ex.Message), "无法打开文件夹", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
