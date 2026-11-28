using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public sealed class GuiService(StateStore store, ThreadIndex index, Func<CancellationToken, Task> entryVerifier,
    Func<string, CancellationToken, Task<long>> sender)
{
    public JsonObject Snapshot()
    {
        var config = store.Read(); var selected = ((JsonArray)config["allowlist"]!).Select(v => v!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        var mode = File.Exists(store.PathFor("entry-mode.json")) ? StateJson.Text(StateJson.Read(store.PathFor("entry-mode.json")), "mode") : "capture_only";
        var environment = !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_TG_BOT_TOKEN")) || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CODEX_TG_CHAT_ID"));
        var credentials = File.Exists(store.PathFor("credentials.json")) || environment ? Credentials.Get(store) : ("", "");
        IReadOnlyList<ThreadInfo> threads = []; string listError = "";
        try { threads = index.List(); } catch { listError = "暂时无法读取 Codex 对话，请确认 Codex 已启动，然后刷新。"; }
        var latest = new Dictionary<string, JsonObject>(StringComparer.Ordinal);
        if (Directory.Exists(store.PathFor("processed"))) foreach (var path in Directory.EnumerateFiles(store.PathFor("processed"), "*.json"))
        {
            try { var row = StateJson.Read(path); var thread = StateJson.Text(row, "thread_id"); if (thread is not null &&
                (!latest.TryGetValue(thread, out var old) || StateJson.Number(row, "processed_at") > StateJson.Number(old, "processed_at"))) latest[thread] = row; } catch { }
        }
        var labels = new Dictionary<string, string> { ["sent"] = "已发送", ["unknown"] = "发送结果未知", ["failed"] = "发送失败", ["unconfirmed"] = "完成记录未确认", ["rejected"] = "事件未通过校验", ["ignored"] = "未发送" };
        var rows = new JsonArray();
        foreach (var thread in threads)
        {
            var status = latest.TryGetValue(thread.Id, out var row) ? StateJson.Text(row, "status") : null;
            rows.Add(new JsonObject { ["id"] = thread.Id, ["title"] = thread.Title == "" ? "未命名对话" : thread.Title, ["cwd"] = thread.Cwd,
                ["project"] = Path.GetFileName(thread.Cwd.TrimEnd('\\', '/')), ["selected"] = selected.Contains(thread.Id), ["last_result"] = status is not null && labels.TryGetValue(status, out var label) ? label : "" });
        }
        bool testActive = false;
        try { testActive = StateJson.Number(StateJson.Read(store.PathFor("test-window.json")), "expires_at") > StateJson.Now; } catch { }
        return new JsonObject { ["threads"] = rows, ["enabled"] = !config.ContainsKey("enabled") || StateJson.IsTrue(config["enabled"]), ["integration"] = mode == "notify",
            ["credentials_ready"] = credentials.Item1 != "" && credentials.Item2 != "", ["chat_id"] = credentials.Item2, ["environment_credentials"] = environment,
            ["selected_count"] = selected.Count, ["missing_selected_count"] = selected.Except(threads.Select(row => row.Id)).Count(), ["test_active"] = testActive, ["list_error"] = listError };
    }
    public async Task<JsonObject> HandleAsync(JsonObject request, CancellationToken cancellation = default)
    {
        try
        {
            string notice = "";
            bool Boolean(string key) => request[key] is JsonValue value && value.TryGetValue<bool>(out var flag) ? flag : throw new InvalidDataException("开关值无效。");
            switch (StateJson.Text(request, "action"))
            {
                case "snapshot": break;
                case "select":
                    var thread = StateJson.Text(request, "thread_id"); var selected = Boolean("selected");
                    if (string.IsNullOrEmpty(thread) || (selected && index.List(1, thread).Count == 0)) throw new InvalidDataException("对话已不可用，请刷新列表。");
                    store.SetSelected(thread, selected); notice = "已保存对话选择";
                    if (StateJson.IsTrue(request["compact"])) return new JsonObject { ["ok"] = true, ["notice"] = notice, ["allowlist"] = store.Read()["allowlist"]!.DeepClone() };
                    break;
                case "enabled": store.SetEnabled(Boolean("enabled")); notice = Boolean("enabled") ? "Telegram 已恢复" : "Telegram 已暂停"; break;
                case "integration":
                    var enabled = Boolean("enabled");
                    if (enabled) { Credentials.Get(store); await entryVerifier(cancellation); }
                    using (new StateLock(store.PathFor("entry-mode.lock"))) StateJson.Write(store.PathFor("entry-mode.json"), new { mode = enabled ? "notify" : "capture_only" });
                    notice = enabled ? "自动推送已启动，只通知勾选的对话" : "自动推送已停止"; break;
                case "finish_test": File.Delete(store.PathFor("test-window.json")); notice = "已结束测试全开模式，恢复按勾选对话通知"; break;
                case "credentials":
                    var token = StateJson.Text(request, "token") ?? throw new InvalidDataException();
                    var chat = StateJson.Text(request, "chat_id") ?? throw new InvalidDataException();
                    if (token == "") token = Credentials.LoadStored(store).Token;
                    Credentials.Save(store, token.Trim(), chat.Trim()); notice = "凭据已加密保存"; break;
                case "test":
                    var config = store.Read();
                    if (config.ContainsKey("enabled") && !StateJson.IsTrue(config["enabled"])) notice = "Telegram 已暂停，请先恢复再发送测试消息";
                    else { var id = await sender("✅ Codex Telegram Notifier 测试消息", cancellation); notice = $"Telegram 已接受测试消息（{id}），请查看手机"; }
                    break;
                default: throw new InvalidDataException("不支持的界面操作。");
            }
            return new JsonObject { ["ok"] = true, ["notice"] = notice, ["snapshot"] = Snapshot() };
        }
        catch (OperationCanceledException) when (cancellation.IsCancellationRequested) { throw; }
        catch (DeliveryException ex) { return new JsonObject { ["ok"] = false, ["outcome"] = ex.Status, ["error"] = ex.Message }; }
        catch { return new JsonObject { ["ok"] = false, ["error"] = "操作未完成。请检查凭据、Codex 状态或配置，再刷新确认。" }; }
    }
}
