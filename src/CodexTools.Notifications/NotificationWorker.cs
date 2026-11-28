using System.Diagnostics;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public sealed class NotificationWorker(StateStore store, string home, NotificationCore core, ThreadIndex index)
{
    public async Task<JsonObject> ProcessAsync(JsonObject item, double? now = null, CancellationToken cancellation = default)
    {
        var received = StateJson.Number(item, "received_at"); var clock = now ?? StateJson.Now;
        if (received is null) return NotificationCore.Result("rejected", "invalid_receive_time");
        if (received > clock + 5) return NotificationCore.Result("rejected", "future_receive_time");
        if (item["payload"] is not JsonObject payload || StateJson.Text(payload, "hook_event_name") != "Stop") return NotificationCore.Result("rejected", "unsupported_event");
        Completion completion;
        try
        {
            var transcript = StateJson.Text(payload, "transcript_path") ?? throw new InvalidDataException();
            if (!SessionPaths.IsSession(transcript, home)) return NotificationCore.Result("rejected", "outside_session_directory");
            var first = CompletionReader.Records(transcript).FirstOrDefault();
            if (first is null || StateJson.Text(first, "type") != "session_meta" || !CompletionReader.IsRoot(first["payload"])) return NotificationCore.Result("rejected", "not_user_root");
            var thread = StateJson.Text(first["payload"], "id")!;
            if (thread != StateJson.Text(payload, "session_id")) return NotificationCore.Result("rejected", "thread_mismatch");
            if (!store.Allowed(thread, received, clock)) return NotificationCore.Result("ignored", "not_allowlisted_or_test_expired");
            completion = CompletionReader.FromPayload(payload, home);
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or System.Text.Json.JsonException)
        { return clock - received >= 120 ? NotificationCore.Result("unconfirmed", "completion_not_persisted") : NotificationCore.Result("pending"); }
        string title = "";
        try { title = index.List(10000, completion.ThreadId).FirstOrDefault()?.Title ?? ""; } catch { }
        return await core.DeliverAsync(completion, true, title, received, cancellation);
    }
    public async Task<IReadOnlyList<JsonObject>> DrainAsync(CancellationToken cancellation = default)
    {
        var pending = store.PathFor("pending"); var results = new List<JsonObject>();
        if (!Directory.Exists(pending)) return results;
        foreach (var path in Directory.EnumerateFiles(pending, "*.json").Order())
        {
            cancellation.ThrowIfCancellationRequested(); JsonObject? item = null; JsonObject outcome;
            try { item = StateJson.Read(path); outcome = await ProcessAsync(item, cancellation: cancellation); if (StateJson.Text(outcome, "status") == "pending") continue; }
            catch (OperationCanceledException) { throw; }
            catch { outcome = NotificationCore.Result("failed", "worker_processing_error"); }
            outcome["processed_at"] = StateJson.Now;
            outcome["thread_id"] = StateJson.Text(item?["payload"], "session_id"); outcome["turn_id"] = StateJson.Text(item?["payload"], "turn_id");
            StateJson.Write(store.PathFor(Path.Combine("processed", Path.GetFileName(path))), outcome);
            File.Delete(path); results.Add(outcome);
        }
        return results;
    }
    public async Task RunAsync(bool once = false, CancellationToken cancellation = default)
    {
        bool Pending() => Directory.Exists(store.PathFor("pending")) && Directory.EnumerateFiles(store.PathFor("pending"), "*.json").Any();
        while (true)
        {
            StateLock hold;
            try { hold = new StateLock(store.PathFor("worker.lock"), TimeSpan.FromMilliseconds(50)); } catch (TimeoutException) { return; }
            using (hold)
            {
                var idle = Stopwatch.StartNew();
                while (true)
                {
                    var outcomes = await DrainAsync(cancellation); var pending = Pending();
                    if (outcomes.Count > 0 || pending) idle.Restart();
                    StateJson.Write(store.PathFor("worker.json"), new { state = "running", updated_at = StateJson.Now, pending, last_results = outcomes });
                    if (once || idle.Elapsed > TimeSpan.FromSeconds(15)) break;
                    await Task.Delay(1000, cancellation);
                }
                StateJson.Write(store.PathFor("worker.json"), new { state = "idle", updated_at = StateJson.Now });
            }
            if (once || !Pending()) return;
        }
    }
}
