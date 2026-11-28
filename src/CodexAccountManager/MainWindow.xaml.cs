using System.ComponentModel;
using System.Windows;

using CodexAccountManager.ViewModels;

namespace CodexAccountManager;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
    }

    private void Window_OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is MainViewModel viewModel)
            viewModel.OwnerWindow = this;
    }

    private void Window_OnClosing(object? sender, CancelEventArgs e)
    {
        if (System.Windows.Application.Current is App app)
        {
            app.HandleMainWindowClosing(this, e);
            return;
        }

        if (DataContext is MainViewModel viewModel)
            viewModel.CancelOperations();
    }

    private void OnRestartCodexClick(object sender, RoutedEventArgs e)
    {
        if (System.Windows.Application.Current is App app)
            app.RestartCodexWithConfirmation();
    }
}
