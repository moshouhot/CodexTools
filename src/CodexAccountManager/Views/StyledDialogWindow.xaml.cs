using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Brush = System.Windows.Media.Brush;
using Button = System.Windows.Controls.Button;

namespace CodexAccountManager.Views;

/// <summary>
/// Application-styled modal dialog used instead of the native MessageBox.
/// Returns a MessageBoxResult so existing call sites keep their semantics.
/// </summary>
public partial class StyledDialogWindow : Window
{
    private MessageBoxResult _result = MessageBoxResult.None;
    private MessageBoxButton _buttons = MessageBoxButton.OK;

    public StyledDialogWindow()
    {
        InitializeComponent();
        HeaderGrid.MouseLeftButtonDown += (_, _) =>
        {
            try
            {
                DragMove();
            }
            catch (InvalidOperationException)
            {
                // DragMove throws when the mouse button was released already.
            }
        };
    }

    public static MessageBoxResult Show(
        string message,
        string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult focusedResult = MessageBoxResult.None) =>
        Show(null, message, title, buttons, image, focusedResult);

    public static MessageBoxResult Show(
        Window? owner,
        string message,
        string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult focusedResult = MessageBoxResult.None)
    {
        var dialog = new StyledDialogWindow();
        dialog.Configure(message, title, buttons, image, focusedResult);

        if (owner is { IsVisible: true })
        {
            dialog.Owner = owner;
        }
        else
        {
            // Without a visible owner (e.g. main window hidden to the tray)
            // make sure the dialog appears in the foreground.
            dialog.Topmost = true;
            dialog.ContentRendered += (_, _) => dialog.Topmost = false;
        }

        dialog.ShowDialog();
        return dialog._result;
    }

    /// <summary>
    /// Shows a modeless informational alert popup. Used for quota depletion
    /// and recovery notifications so multiple accounts can cascade simultaneously
    /// on screen without blocking each other. When <paramref name="replaceWindow"/>
    /// is provided, the previous popup is closed and its screen position is reused
    /// when still valid.
    /// </summary>
    public static StyledDialogWindow ShowAlert(
        Window? owner,
        string message,
        string title,
        MessageBoxImage image = MessageBoxImage.None,
        int cascadeIndex = 0,
        StyledDialogWindow? replaceWindow = null)
    {
        var effectiveOwner = owner is { IsVisible: true } ? owner : null;
        (double Left, double Top)? preservedPosition = null;
        if (replaceWindow is not null)
        {
            preservedPosition = TryGetReusablePosition(replaceWindow, effectiveOwner);
            TryCloseWindow(replaceWindow);
        }

        var dialog = new StyledDialogWindow();
        dialog.Configure(message, title, MessageBoxButton.OK, image);
        var cascadeOffset = (Math.Max(0, cascadeIndex) % 10) * 26;

        if (effectiveOwner is not null)
        {
            dialog.Owner = effectiveOwner;
            if (preservedPosition is { } pos)
            {
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = pos.Left;
                dialog.Top = pos.Top;
            }
            else if (cascadeIndex > 0)
            {
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = effectiveOwner.Left + Math.Max(20, (effectiveOwner.Width - dialog.Width) / 2) + cascadeOffset;
                dialog.Top = effectiveOwner.Top + Math.Max(40, (effectiveOwner.Height - 160) / 2) + cascadeOffset;
            }
        }
        else
        {
            if (preservedPosition is { } pos)
            {
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                dialog.Left = pos.Left;
                dialog.Top = pos.Top;
            }
            else if (cascadeIndex > 0)
            {
                dialog.WindowStartupLocation = WindowStartupLocation.Manual;
                var screenW = SystemParameters.PrimaryScreenWidth;
                var screenH = SystemParameters.PrimaryScreenHeight;
                dialog.Left = Math.Max(20, (screenW - dialog.Width) / 2) + cascadeOffset;
                dialog.Top = Math.Max(40, (screenH - 160) / 2) + cascadeOffset;
            }
            else
            {
                dialog.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            dialog.Topmost = true;
            dialog.ContentRendered += (_, _) => dialog.Topmost = false;
        }

        dialog.Show();
        return dialog;
    }

    private static (double Left, double Top)? TryGetReusablePosition(
        StyledDialogWindow existing,
        Window? effectiveOwner)
    {
        if (!existing.IsVisible ||
            existing.WindowState != WindowState.Normal ||
            !ReferenceEquals(existing.Owner, effectiveOwner))
        {
            return null;
        }

        var left = existing.Left;
        var top = existing.Top;
        if (!double.IsFinite(left) || !double.IsFinite(top))
        {
            return null;
        }

        var vLeft = SystemParameters.VirtualScreenLeft;
        var vTop = SystemParameters.VirtualScreenTop;
        var vRight = vLeft + SystemParameters.VirtualScreenWidth;
        var vBottom = vTop + SystemParameters.VirtualScreenHeight;
        if (left < vLeft || left > vRight - 80 || top < vTop || top > vBottom - 80)
        {
            return null;
        }

        return (left, top);
    }

    private static void TryCloseWindow(Window window)
    {
        try
        {
            window.Close();
        }
        catch (InvalidOperationException)
        {
            // Ignore when the window is already closing or closed.
        }
    }

    /// <summary>
    /// Populates title, message, severity icon and buttons. Public so UI
    /// smoke tests can validate the template without showing a modal dialog.
    /// </summary>
    public void Configure(
        string message,
        string title,
        MessageBoxButton buttons = MessageBoxButton.OK,
        MessageBoxImage image = MessageBoxImage.None,
        MessageBoxResult focusedResult = MessageBoxResult.None)
    {
        _buttons = buttons;
        _result = MessageBoxResult.None;

        Title = title;
        TitleText.Text = title;
        MessageText.Text = message;

        var (badge, glyph) = GetIconStyle(image);
        IconBadge.Background = badge;
        IconGlyph.Text = glyph;

        ConfigureButtons(focusedResult);
    }

    private static (Brush Background, string Glyph) GetIconStyle(MessageBoxImage image) => image switch
    {
        MessageBoxImage.Error or MessageBoxImage.Hand or MessageBoxImage.Stop
            => (Brush("#D14343"), "✕"),
        MessageBoxImage.Warning => (Brush("#D99A06"), "!"),
        MessageBoxImage.Question => (Brush("#2563EB"), "?"),
        _ => (Brush("#2563EB"), "i"),
    };

    private void ConfigureButtons(MessageBoxResult focusedResult)
    {
        ButtonsPanel.Children.Clear();

        if (_buttons == MessageBoxButton.YesNo)
        {
            var yes = CreateButton("是", isPrimary: true, MessageBoxResult.Yes);
            var no = CreateButton("否", isPrimary: false, MessageBoxResult.No);
            no.IsCancel = true;

            var defaultButton = focusedResult == MessageBoxResult.No ? no : yes;
            defaultButton.IsDefault = true;
            ButtonsPanel.Children.Add(yes);
            ButtonsPanel.Children.Add(no);
            no.Margin = new Thickness(0);
            defaultButton.Focus();
        }
        else
        {
            // OK (and unsupported combinations) behave as a plain OK dialog.
            _buttons = MessageBoxButton.OK;
            var ok = CreateButton("确定", isPrimary: true, MessageBoxResult.OK);
            ok.IsDefault = true;
            ok.IsCancel = true;
            ok.Margin = new Thickness(0);
            ButtonsPanel.Children.Add(ok);
        }
    }

    private Button CreateButton(string label, bool isPrimary, MessageBoxResult result)
    {
        var button = new Button
        {
            Content = label,
            Style = (Style)FindResource(isPrimary ? "CommonPrimaryButton" : "CommonButton"),
        };
        button.Click += (_, _) =>
        {
            _result = result;
            Close();
        };
        return button;
    }

    private void OnCloseClick(object sender, RoutedEventArgs e)
    {
        _result = _buttons == MessageBoxButton.YesNo ? MessageBoxResult.No : MessageBoxResult.OK;
        Close();
    }

    private static SolidColorBrush Brush(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
