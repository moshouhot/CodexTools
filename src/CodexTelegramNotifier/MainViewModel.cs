using System;
using System.Collections.ObjectModel;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using System.Windows.Threading;

namespace CodexTelegramNotifier;

public sealed class UiCommand(Action<object?> run, Func<bool> allowed, Func<object?,bool>? accepts = null) : ICommand
{
    public event EventHandler? CanExecuteChanged;
    public bool CanExecute(object? parameter) => allowed() && (accepts?.Invoke(parameter) ?? true);
    public void Execute(object? parameter) { if (CanExecute(parameter)) run(parameter); }
    public void Update() => CanExecuteChanged?.Invoke(this, EventArgs.Empty);
}

public sealed class MainViewModel : Observable, IDisposable
{
    private readonly ICoreBridge bridge;
    private readonly CancellationTokenSource closing = new();
    private readonly SemaphoreSlim requests = new(1,1);
    private readonly Dictionary<string,ThreadRow> pending = [];
    private HashSet<string> confirmed = [];
    private int confirmedCount, generation;
    private bool refreshing;
    private bool busy, showNotice;
    private string query = "", notice = "正在读取最近对话…";
    public Snapshot State { get; private set; } = new();
    public ObservableCollection<ThreadRow> VisibleThreads { get; } = [];
    public bool IsClosing { get; private set; }
    public bool Busy { get => busy; private set { if (Set(ref busy,value)) { Changed(nameof(CanEdit)); UpdateCommands(); } } }
    public bool CanEdit => !Busy && !IsClosing && pending.Count==0;
    public string Query { get => query; set { if (Set(ref query,value)) ApplyFilter(); } }
    public string Notice { get => notice; private set => Set(ref notice,value); }
    public bool ShowNotice { get => showNotice; private set => Set(ref showNotice,value); }
    public string CountLabel => $"已选择 {State.SelectedCount} 个对话";
    public string ModeLabel => !State.CredentialsReady ? "尚未配置 Telegram" : !State.Integration ? "自动推送未启动" : !State.Enabled ? "Telegram 已暂停" : State.SelectedCount == 0 ? "已启动 · 尚未选择对话" : "自动推送运行中";
    public string IntegrationLabel => State.Integration ? "停止自动推送" : "启动自动推送";
    public string PauseLabel => State.Enabled ? "暂停 Telegram" : "恢复 Telegram";
    public bool TestActive => State.TestActive;
    public bool Empty => VisibleThreads.Count == 0;
    public string EmptyLabel => string.IsNullOrWhiteSpace(Query) ? "暂无可显示的本机对话\n在 Codex 中开始聊天后刷新。" : "没有匹配的对话\n试试项目名或任务标题。";
    public string MissingLabel => State.MissingSelectedCount == 0 ? "" : $"另有 {State.MissingSelectedCount} 个已绑定对话不在最近列表中，绑定仍保留。";
    public UiCommand RefreshCommand { get; }
    public UiCommand SelectCommand { get; }
    public UiCommand IntegrationCommand { get; }
    public UiCommand PauseCommand { get; }
    public UiCommand TestCommand { get; }
    public UiCommand FinishTestCommand { get; }
    public event Action? Updated;

    public MainViewModel(ICoreBridge bridge)
    {
        this.bridge = bridge;
        RefreshCommand = new(_ => _ = RunAsync(new { action="snapshot" }), () => CanEdit);
        SelectCommand = new(p => { if (p is ThreadRow row) _ = SelectAsync(row); },
            () => !Busy && !IsClosing, p => p is ThreadRow row && !row.IsSaving);
        IntegrationCommand = new(_ => _ = RunAsync(new { action="integration", enabled=!State.Integration }), () => CanEdit && (State.CredentialsReady || State.Integration));
        PauseCommand = new(_ => _ = RunAsync(new { action="enabled", enabled=!State.Enabled }), () => CanEdit);
        TestCommand = new(_ => _ = RunAsync(new { action="test" },showSuccess:true), () => CanEdit && State.CredentialsReady && State.Enabled);
        FinishTestCommand = new(_ => _ = RunAsync(new { action="finish_test" }), () => CanEdit && State.TestActive);
    }

    private void UpdateCommands()
    {
        foreach (var command in new[] { RefreshCommand, SelectCommand, IntegrationCommand, PauseCommand, TestCommand, FinishTestCommand }) command.Update();
    }

    public async Task<bool> RunAsync(object request, bool quiet = false, bool showSuccess = false)
    {
        if (!CanEdit || (quiet && refreshing)) return false;
        if (!quiet) generation++;
        var startedAt = generation;
        if (quiet) refreshing = true;
        if (!quiet) Busy = true;
        if (!quiet) { Notice = "处理中…"; ShowNotice = false; }
        bool acquired = false;
        try
        {
            await requests.WaitAsync(closing.Token); acquired = true;
            var reply = await bridge.CallAsync(request, closing.Token);
            if (IsClosing) return false;
            // A refresh started before a checkbox click cannot restore stale choices.
            if (quiet && startedAt != generation) return false;
            if (!reply.Ok)
            {
                Notice = reply.Error;
                ShowNotice = true;
                foreach (var row in VisibleThreads) row.RestoreCheck();
                return false;
            }
            if (reply.Snapshot != null) ApplySnapshot(reply.Snapshot);
            if (!string.IsNullOrEmpty(reply.Notice)) Notice = reply.Notice;
            else if (!quiet) Notice = string.IsNullOrEmpty(State.ListError) ? "选择会立即保存；只通知勾选的对话。" : State.ListError;
            if (!string.IsNullOrEmpty(State.ListError)) { Notice = State.ListError; ShowNotice = true; }
            else if (!quiet) ShowNotice = showSuccess;
            return true;
        }
        catch (OperationCanceledException) when (IsClosing) { return false; }
        catch (Exception)
        {
            if (!IsClosing) { Notice = "操作未完成，请刷新确认状态。"; ShowNotice = true; }
            return false;
        }
        finally
        {
            if (acquired) requests.Release();
            if (quiet) refreshing = false;
            if (!IsClosing && !quiet) Busy = false;
        }
    }

    internal async Task<bool> SelectAsync(ThreadRow row)
    {
        if (!SelectCommand.CanExecute(row)) return false;
        generation++;
        pending.Add(row.Id,row);
        row.IsSaving = true; row.Selected = !row.Selected;
        UpdateCounts(); Changed(nameof(CanEdit)); UpdateCommands();
        Notice = "正在保存对话选择…";
        ShowNotice = false;
        bool acquired = false, saved = false;
        try
        {
            // Let WPF paint the pending choice before starting a local process.
            await Dispatcher.Yield(DispatcherPriority.Background);
            await requests.WaitAsync(closing.Token); acquired = true;
            var reply = await bridge.CallAsync(new { action="select", thread_id=row.Id, selected=row.Selected, compact=true },closing.Token);
            if (IsClosing) return false;
            if (reply.Ok && reply.Allowlist != null)
            {
                confirmed = reply.Allowlist.ToHashSet(StringComparer.Ordinal);
                confirmedCount = confirmed.Count;
                State.MissingSelectedCount = confirmed.Except(State.Threads.Select(r => r.Id)).Count();
                Changed(nameof(MissingLabel));
                foreach (var item in State.Threads)
                    if (!item.IsSaving || item.Id==row.Id) item.Selected = confirmed.Contains(item.Id);
                saved = true;
                Notice = reply.Notice;
                ShowNotice = false;
            }
            else { Notice = string.IsNullOrEmpty(reply.Error) ? "保存结果未确认，请刷新确认。" : reply.Error; ShowNotice = true; }
            return saved;
        }
        catch (OperationCanceledException) when (IsClosing) { return false; }
        catch (Exception)
        {
            if (!IsClosing) { Notice = "保存结果未确认，请刷新确认。"; ShowNotice = true; }
            return false;
        }
        finally
        {
            if (acquired) requests.Release();
            if (!IsClosing)
            {
                if (!saved) row.Selected = confirmed.Contains(row.Id);
                row.IsSaving = false; pending.Remove(row.Id);
                UpdateCounts(); Changed(nameof(CanEdit)); UpdateCommands(); Updated?.Invoke();
                if (!saved && pending.Count==0) await RunAsync(new { action="snapshot" },quiet:true);
            }
        }
    }

    private void UpdateCounts()
    {
        State.SelectedCount = confirmedCount + pending.Values.Sum(r => (r.Selected ? 1 : 0) - (confirmed.Contains(r.Id) ? 1 : 0));
        Changed(nameof(CountLabel)); Changed(nameof(ModeLabel));
    }

    internal void ApplySnapshot(Snapshot state)
    {
        var existing = State.Threads.ToDictionary(r => r.Id,StringComparer.Ordinal);
        state.Threads = state.Threads.Select(incoming =>
        {
            if (!existing.TryGetValue(incoming.Id,out var row)) return incoming;
            row.Title=incoming.Title; row.Project=incoming.Project; row.Cwd=incoming.Cwd;
            row.LastResult=incoming.LastResult;
            if (!row.IsSaving) row.Selected=incoming.Selected;
            return row;
        }).ToList();
        confirmed = state.Threads.Where(r => r.Selected).Select(r => r.Id).ToHashSet(StringComparer.Ordinal);
        confirmedCount = state.SelectedCount;
        State = state; ApplyFilter();
        foreach (var name in new[] { nameof(State), nameof(CountLabel), nameof(ModeLabel), nameof(IntegrationLabel), nameof(PauseLabel), nameof(TestActive), nameof(MissingLabel) }) Changed(name);
        UpdateCommands(); Updated?.Invoke();
    }

    private void ApplyFilter()
    {
        var desired = State.Threads.Where(r => string.IsNullOrWhiteSpace(Query) ||
            r.Title.Contains(Query,StringComparison.OrdinalIgnoreCase) || r.Cwd.Contains(Query,StringComparison.OrdinalIgnoreCase)).ToList();
        var wanted = desired.ToHashSet();
        for (int i=VisibleThreads.Count-1; i>=0; i--)
            if (!wanted.Contains(VisibleThreads[i])) VisibleThreads.RemoveAt(i);
        for (int i=0; i<desired.Count; i++)
        {
            if (i<VisibleThreads.Count && ReferenceEquals(VisibleThreads[i],desired[i])) continue;
            int previous = VisibleThreads.IndexOf(desired[i]);
            if (previous>=0) VisibleThreads.Move(previous,i);
            else VisibleThreads.Insert(i,desired[i]);
        }
        Changed(nameof(Empty)); Changed(nameof(EmptyLabel));
    }

    public void Dispose()
    {
        IsClosing = true; closing.Cancel(); UpdateCommands();
        // Disposed only after continuations stop using its token; CTS has no
        // unmanaged wait handle here and follows the ViewModel's lifetime.
    }
}
