using System.Windows;

namespace CodexTelegramNotifier;

public partial class SettingsWindow : Window
{
    private readonly MainViewModel model;
    private bool closing;
    public SettingsWindow(MainViewModel model)
    {
        InitializeComponent(); this.model = model;
        ChatId.Text = model.State.ChatId;
        if (!model.State.CredentialsReady) TokenHint.Text = "填写 BotFather 提供的 Bot Token。";
        if (model.State.EnvironmentCredentials) TokenHint.Text = "当前环境变量优先于本机配置；此处保存的是本机加密凭据。";
        Closing += (_, _) => { closing = true; Token.Clear(); };
    }

    private async void SaveClick(object sender, RoutedEventArgs e)
    {
        SaveButton.IsEnabled = false;
        var saved = await model.RunAsync(new { action="credentials", token=Token.Password, chat_id=ChatId.Text });
        Token.Clear();
        if (closing) return;
        if (saved) Close();
        else { Feedback.Text = model.Notice; SaveButton.IsEnabled = true; }
    }
}
