using System;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
namespace CodexTelegramNotifier;
public partial class ModulePage : UserControl, IDisposable
{
    private readonly MainViewModel model;
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(15) };
    private bool active;
    public ModulePage(MainViewModel model)
    {
        InitializeComponent(); this.model = model; DataContext = model;
        timer.Tick += async (_, _) => { if (active && model.CanEdit) await model.RunAsync(new { action = "snapshot" }, quiet: true); };
    }
    public async Task SetActiveAsync(bool value)
    {
        active = value;
        if (!value) { timer.Stop(); return; }
        await model.RunAsync(new { action = "snapshot" }, quiet: true);
        if (active && !model.IsClosing) timer.Start();
    }
    private void SettingsClick(object sender, RoutedEventArgs e)
    {
        if (model.CanEdit)
        {
            var owner = Window.GetWindow(this);
            new SettingsWindow(model) { Owner = owner, Icon = owner?.Icon }.ShowDialog();
        }
    }
    public void Dispose() { active = false; timer.Stop(); model.Dispose(); }
}
