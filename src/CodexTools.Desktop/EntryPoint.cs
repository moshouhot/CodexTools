using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace CodexTools.Desktop;

/// <summary>
/// Single entry point for the merged executable. Console commands are dispatched to
/// <see cref="CodexTools.Cli.Cli"/>; every other invocation starts the WPF shell.
/// The executable keeps the console subsystem so the Hook / CLI / PowerShell tooling
/// can still capture stdout and read stdin; an OS-allocated console is hidden when the
/// process was started on its own (double click / startup entry).
/// </summary>
internal static class EntryPoint
{
    private static readonly HashSet<string> CliCommands = new(StringComparer.Ordinal)
    {
        "help", "list", "on", "off", "status", "configure", "pause", "resume",
        "hook", "worker", "event", "replay", "test", "test-all", "end-test", "hook-plan"
    };
    private static readonly string[] GuiFlags = ["--tray", "--background", "--smoke", "--elevated-install"];

    [DllImport("kernel32.dll")] private static extern IntPtr GetConsoleWindow();
    [DllImport("kernel32.dll")] private static extern uint GetConsoleProcessList(uint[] list, uint count);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [STAThread]
    public static int Main(string[] args)
    {
        if (IsCli(args)) return CodexTools.Cli.Cli.RunAsync(args).GetAwaiter().GetResult();
        HideOwnConsole();
        var app = new App();
        app.InitializeComponent();
        return app.Run();
    }

    private static bool IsCli(string[] args)
    {
        if (args.Length == 0) return false;
        if (args.Contains("--help", StringComparer.Ordinal)) return true;
        foreach (var flag in GuiFlags) if (args.Contains(flag, StringComparer.Ordinal)) return false;
        foreach (var arg in args) if (!arg.StartsWith('-')) return CliCommands.Contains(arg);
        return false;
    }

    private static void HideOwnConsole()
    {
        var window = GetConsoleWindow();
        if (window == IntPtr.Zero) return;
        // Only hide a console created for this process; keep an inherited terminal visible.
        var list = new uint[8];
        if (GetConsoleProcessList(list, (uint)list.Length) <= 1) ShowWindow(window, 0);
    }
}
