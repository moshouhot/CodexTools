using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.InteropServices;

namespace CodexTools.Desktop;

/// <summary>
/// Single entry point for the merged WinExe executable. Console commands are dispatched to
/// <see cref="CodexTools.Cli.Cli"/>; every other invocation starts the WPF shell without
/// allocating a console window.
/// </summary>
internal static class EntryPoint
{
    private const uint AttachParentProcess = 0xFFFFFFFF;
    private const int StdInputHandle = -10;
    private const int StdOutputHandle = -11;
    private const int StdErrorHandle = -12;
    private const uint FileTypeUnknown = 0;

    private static readonly HashSet<string> CliCommands = new(StringComparer.Ordinal)
    {
        "help", "list", "on", "off", "status", "configure", "pause", "resume",
        "hook", "worker", "event", "replay", "test", "test-all", "end-test", "hook-plan"
    };
    private static readonly string[] GuiFlags = ["--tray", "--background", "--smoke", "--elevated-install"];

    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool AttachConsole(uint dwProcessId);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern IntPtr GetStdHandle(int nStdHandle);
    [DllImport("kernel32.dll", SetLastError = true)] private static extern uint GetFileType(IntPtr hFile);

    [STAThread]
    public static int Main(string[] args)
    {
        if (IsCli(args))
        {
            AttachParentConsoleIfNeeded();
            return CodexTools.Cli.Cli.RunAsync(args).GetAwaiter().GetResult();
        }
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

    private static void AttachParentConsoleIfNeeded()
    {
        if (!HasValidStdHandle(StdInputHandle) || !HasValidStdHandle(StdOutputHandle) || !HasValidStdHandle(StdErrorHandle))
            AttachConsole(AttachParentProcess);
    }

    private static bool HasValidStdHandle(int stdHandle)
    {
        var handle = GetStdHandle(stdHandle);
        return handle != IntPtr.Zero && handle != new IntPtr(-1) && GetFileType(handle) != FileTypeUnknown;
    }
}
