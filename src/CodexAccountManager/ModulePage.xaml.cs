using System.Windows;
using System.Windows.Controls;
namespace CodexAccountManager;
public partial class ModulePage : System.Windows.Controls.UserControl
{
    public Action? RestartRequested { get; set; }
    public ModulePage() => InitializeComponent();
    private void OnRestartCodexClick(object sender, RoutedEventArgs e) => RestartRequested?.Invoke();
}
