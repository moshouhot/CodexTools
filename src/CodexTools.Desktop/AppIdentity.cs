namespace CodexTools.Desktop;

public static class AppIdentity
{
    // All user-visible version labels follow the version generated from the project file.
    public static string Version { get; } = typeof(AppIdentity).Assembly.GetName().Version!.ToString(3);
    public static string WindowTitle => $"Codex 工具箱 v{Version}";
    public static string SidebarText => $"v{Version} · 本机工具";
}
