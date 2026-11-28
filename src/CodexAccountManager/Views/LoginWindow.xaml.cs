using System.ComponentModel;
using System.Diagnostics;
using System.Windows;

using CodexAccountManager.Services;

namespace CodexAccountManager.Views;

public partial class LoginWindow : Window
{
    private readonly AccountManager _manager;
    private readonly string? _expectedEmail;
    private CancellationTokenSource? _cancellation;
    private string? _currentUrl;
    private bool _completed;
    private bool _isClosing;

    public LoginWindow(AccountManager manager, string? expectedEmail)
    {
        InitializeComponent();
        _manager = manager;
        _expectedEmail = expectedEmail;
    }

    private async void Window_OnLoaded(object sender, RoutedEventArgs e)
    {
        await StartLoginAsync();
    }

    private async Task StartLoginAsync()
    {
        _cancellation = new CancellationTokenSource();
        var progress = new Progress<LoginProgress>(UpdateProgress);
        try
        {
            var outcome = await _manager.LoginAsync(_expectedEmail, progress, _cancellation.Token);
            if (_isClosing || !IsVisible) return;
            _completed = true;
            StatusText.Text = string.IsNullOrWhiteSpace(_expectedEmail) || outcome.MatchedExpectedEmail
                ? "登录成功，账号已保存。"
                : "登录成功，检测到其他邮箱，已作为新账号加入。";
            HintText.Text = "当前默认账号没有改变。";
            CancelButton.Content = "完成";
            DialogResult = true;
        }
        catch (OperationCanceledException)
        {
            // IsCancel closes a modal Window automatically. Do not assign
            // DialogResult again after that close has started.
            if (_isClosing || !IsVisible) return;
            if (!_completed)
            {
                StatusText.Text = "已取消登录。";
                HintText.Text = "当前默认账号和账号库均未被本次登录污染。";
            }
        }
        catch (Exception ex)
        {
            if (_isClosing || !IsVisible) return;
            StatusText.Text = "登录失败";
            HintText.Text = SafeLogger.Redact(ex.Message);
            CancelButton.Content = "关闭";
            CancelButton.IsCancel = false;
        }
    }

    private void UpdateProgress(LoginProgress progress)
    {
        StatusText.Text = progress.Message;
        if (!string.IsNullOrWhiteSpace(progress.Url))
        {
            _currentUrl = progress.Url;
            UrlText.Text = progress.Url;
            UrlBorder.Visibility = Visibility.Visible;
            UrlText.Visibility = Visibility.Visible;
            CopyUrlButton.Visibility = Visibility.Visible;
            OpenUrlButton.Visibility = Visibility.Visible;
        }
        if (!string.IsNullOrWhiteSpace(progress.UserCode))
        {
            CodeText.Text = $"设备码：{progress.UserCode}";
            CodeText.Visibility = Visibility.Visible;
            HintText.Text = "设备码通常只可使用一次，请按页面提示完成授权。";
        }
    }

    private void CopyUrlButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentUrl)) return;
        HintText.Text = WindowsClipboard.TrySetText(_currentUrl)
            ? "登录地址已复制。"
            : "剪贴板当前被其他程序占用，请手动选择地址或点击打开。";
    }

    private void OpenUrlButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (!Uri.TryCreate(_currentUrl, UriKind.Absolute, out var uri) ||
            (uri.Scheme != Uri.UriSchemeHttps && uri.Scheme != Uri.UriSchemeHttp))
        {
            HintText.Text = "登录地址无效，请重新生成。";
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
            HintText.Text = "已打开登录页，请在浏览器中完成授权。";
        }
        catch (Exception ex)
        {
            HintText.Text = $"无法打开浏览器：{SafeLogger.Redact(ex.Message)}";
        }
    }

    private void CancelButton_OnClick(object sender, RoutedEventArgs e)
    {
        if (_completed)
        {
            if (!_isClosing && IsVisible) DialogResult = true;
            return;
        }
        // Mark the close before cancelling so a synchronous/fast cancellation
        // continuation cannot race the modal Window's automatic IsCancel close.
        _isClosing = true;
        _cancellation?.Cancel();
        CancelButton.IsEnabled = false;
        StatusText.Text = "正在取消登录会话…";
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // The window X button can start closing before OnClosed is raised.
        // Set the sentinel at the earliest close lifecycle point.
        _isClosing = true;
        _cancellation?.Cancel();
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _isClosing = true;
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        base.OnClosed(e);
    }
}
