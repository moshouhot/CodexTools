using System.Windows.Media;
using Brush = System.Windows.Media.Brush;

using CodexAccountManager.Models;

namespace CodexAccountManager.ViewModels;

public sealed class RateLimitWindowItemViewModel : ObservableObject
{
    private RateLimitWindow _window;

    public RateLimitWindowItemViewModel(string label, RateLimitWindow window)
    {
        Label = label;
        _window = window;
    }

    public string Label { get; }
    public int RemainingPercent => _window.RemainingPercent;
    public string RemainingText => $"剩余 {RemainingPercent:0}%";
    public Brush ProgressBrush => RemainingPercent switch
    {
        >= 50 => BrushFromHex("#22A06B"),
        >= 20 => BrushFromHex("#D99A06"),
        _ => BrushFromHex("#D14343"),
    };
    public string ResetText => AccountCardViewModel.FormatResetText(_window);

    public void Update(RateLimitWindow window)
    {
        _window = window;
        OnPropertyChanged(string.Empty);
    }

    public void RefreshTimeDisplays() => OnPropertyChanged(nameof(ResetText));

    private static SolidColorBrush BrushFromHex(string hex)
    {
        var brush = (SolidColorBrush)new BrushConverter().ConvertFromString(hex)!;
        brush.Freeze();
        return brush;
    }
}
