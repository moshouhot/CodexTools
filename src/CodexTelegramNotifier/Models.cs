using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace CodexTelegramNotifier;

public class Observable : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    protected bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value)) return false;
        field = value; Changed(name); return true;
    }
}

public sealed class ThreadRow : Observable
{
    private string title="", cwd="", project="", lastResult="";
    private bool selected, isSaving;
    public string Id { get; set; } = "";
    public string Title { get => title; set => Set(ref title,value); }
    public string Cwd { get => cwd; set => Set(ref cwd,value); }
    public string Project { get => project; set => Set(ref project,value); }
    public bool Selected { get => selected; set { if (Set(ref selected,value)) Changed(nameof(StateLabel)); } }
    public bool IsSaving { get => isSaving; set { if (Set(ref isSaving,value)) Changed(nameof(StateLabel)); } }
    public string LastResult { get => lastResult; set => Set(ref lastResult,value); }
    public string StateLabel => IsSaving ? "保存中…" : Selected ? "Telegram 开启" : "Telegram 关闭";
    public void RestoreCheck() => Changed(nameof(Selected));
}

public sealed class Snapshot
{
    public List<ThreadRow> Threads { get; set; } = [];
    public bool Enabled { get; set; } = true;
    public bool Integration { get; set; }
    public bool CredentialsReady { get; set; }
    public string ChatId { get; set; } = "";
    public bool EnvironmentCredentials { get; set; }
    public int SelectedCount { get; set; }
    public int MissingSelectedCount { get; set; }
    public bool TestActive { get; set; }
    public string ListError { get; set; } = "";
}

public sealed class Reply
{
    public bool Ok { get; set; }
    public string Notice { get; set; } = "";
    public string Error { get; set; } = "";
    public string Outcome { get; set; } = "";
    public Snapshot? Snapshot { get; set; }
    public List<string>? Allowlist { get; set; }
}
