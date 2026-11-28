using System.ComponentModel;
using System.Windows;
using System.Windows.Threading;

using CodexAccountManager.Services;
using CodexAccountManager.ViewModels;

namespace CodexAccountManager.Views;

public partial class ResetCreditsWindow : Window
{
    private readonly ResetCreditsViewModel _viewModel;
    private readonly DispatcherTimer _timeDisplayTimer = new() { Interval = TimeSpan.FromSeconds(1) };

    public ResetCreditsWindow(AccountManager manager, string email)
    {
        InitializeComponent();
        _viewModel = new ResetCreditsViewModel(manager, email, ConfirmUse);
        DataContext = _viewModel;
        _timeDisplayTimer.Tick += TimeDisplayTimer_OnTick;
    }

    public ResetCreditsWindow(ResetCreditsViewModel viewModel)
    {
        InitializeComponent();
        _viewModel = viewModel;
        DataContext = _viewModel;
        _timeDisplayTimer.Tick += TimeDisplayTimer_OnTick;
    }

    private bool ConfirmUse(ResetCreditItemViewModel item) =>
        StyledDialogWindow.Show(this,
            _viewModel.BuildConfirmationText(item),
            "确认使用重置券",
            MessageBoxButton.YesNo,
            MessageBoxImage.Warning,
            MessageBoxResult.No) == MessageBoxResult.Yes;

    private async void Window_OnLoaded(object sender, RoutedEventArgs e)
    {
        _timeDisplayTimer.Start();
        await _viewModel.LoadAsync();
    }

    private void Window_OnClosing(object? sender, CancelEventArgs e) => e.Cancel = !_viewModel.CanClose;

    private void Window_OnClosed(object? sender, EventArgs e)
    {
        _timeDisplayTimer.Stop();
        _timeDisplayTimer.Tick -= TimeDisplayTimer_OnTick;
        _viewModel.Dispose();
    }

    private void TimeDisplayTimer_OnTick(object? sender, EventArgs e) => _viewModel.RefreshTimeDisplays();

    private void CloseButton_OnClick(object sender, RoutedEventArgs e) => Close();
}
