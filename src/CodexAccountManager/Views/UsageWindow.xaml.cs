using System.Windows;

using CodexAccountManager.Services;
using CodexAccountManager.ViewModels;

namespace CodexAccountManager.Views;

public partial class UsageWindow : Window
{
    private readonly UsageDetailsViewModel _viewModel;

    public UsageWindow(AccountManager manager, string email, QuotaEstimateViewModel? estimate = null)
    {
        InitializeComponent();
        _viewModel = new UsageDetailsViewModel(manager, email, estimate);
        DataContext = _viewModel;
    }

    private async void Window_OnLoaded(object sender, RoutedEventArgs e)
    {
        await _viewModel.LoadAsync(force: false);
    }

    private void Window_OnClosed(object? sender, EventArgs e) => _viewModel.Dispose();
}
