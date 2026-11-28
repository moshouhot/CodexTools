using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using CodexTools.Notifications;

namespace CodexTools.Cli;

public static class Cli
{
    public static async Task<int> RunAsync(string[] arguments)
    {
        try { Console.InputEncoding = new UTF8Encoding(false); Console.OutputEncoding = new UTF8Encoding(false); } catch (IOException) { }
        var options = new Dictionary<string, string>(StringComparer.Ordinal); var flags = new HashSet<string>(StringComparer.Ordinal); var positional = new List<string>();
        var command = arguments.FirstOrDefault(a => !a.StartsWith('-')) ?? "help";
        try
        {
            for (int i = 0; i < arguments.Length; i++)
            {
                var item = arguments[i];
                if (item is "--send" or "--once" or "--json" or "--help") flags.Add(item);
                else if (item is "--state-dir" or "--codex-home" or "--limit" or "--seconds" or "--output")
                    options[item] = ++i < arguments.Length ? arguments[i] : throw new ArgumentException("缺少参数值。");
                else if (item.StartsWith('-')) throw new ArgumentException("不支持的参数。");
                else positional.Add(item);
            }
            command = positional.Count == 0 || flags.Contains("--help") ? "help" : positional[0];
            string Value(string name, string fallback) => options.GetValueOrDefault(name, fallback);
            string Argument() => positional.Count > 1 ? positional[1] : throw new ArgumentException("缺少目标参数。");
            var home = Path.GetFullPath(Value("--codex-home", NotificationPaths.DefaultHome));
            var store = new StateStore(Value("--state-dir", NotificationPaths.DefaultState)); var index = new ThreadIndex(home);
            using var client = new HttpClient(); var transport = new TelegramTransport(client);
            var core = new NotificationCore(store, (text, cancellation) => transport.SendAsync(text, store, cancellation), () => Credentials.Get(store));
            object result;
            switch (command)
            {
                case "help":
                    Console.WriteLine("CodexTools.Cli：list / on / off / status / configure / pause / resume / hook / worker / event / replay / test / test-all / end-test / hook-plan\n全局参数：--state-dir PATH --codex-home PATH --json\nevent/replay/test 默认预览；--send 明确发送。configure 从 stdin JSON 或交互输入读取凭据。hook-plan 仅准备配置，不安装、不修改全局 Hook。"); return 0;
                case "hook":
                    try { await HookAsync(store, home); } catch { }
                    Console.WriteLine("{}"); return 0;
                case "worker": await new NotificationWorker(store, home, core, index).RunAsync(flags.Contains("--once")); return 0;
                case "list": result = index.List(int.Parse(Value("--limit", "100"))).Select(row => new { id = row.Id, title = row.Title, cwd = row.Cwd, selected = store.Selected().Contains(row.Id) }); break;
                case "on": case "off": result = store.SetSelected(ThreadIndex.Resolve(Argument(), index.List(10000)).Id, command == "on"); break;
                case "status": result = new { status = "ok", config = store.Read(), credentials_ready = CredentialsReady(store), state_directory = store.DirectoryPath,
                    entry_mode = File.Exists(store.PathFor("entry-mode.json")) ? StateJson.Read(store.PathFor("entry-mode.json")) : new JsonObject { ["mode"] = "capture_only" } }; break;
                case "pause": case "resume": result = store.SetEnabled(command == "resume"); break;
                case "configure":
                    string token, chat;
                    if (Console.IsInputRedirected)
                    {
                        var data = JsonNode.Parse(await Console.In.ReadToEndAsync()); token = StateJson.Text(data, "token") ?? ""; chat = StateJson.Text(data, "chat_id") ?? "";
                    }
                    else
                    {
                        Console.Write("Bot Token（输入隐藏）："); var buffer = new StringBuilder();
                        while (true) { var key = Console.ReadKey(true); if (key.Key == ConsoleKey.Enter) break; if (key.Key == ConsoleKey.Backspace) { if (buffer.Length > 0) buffer.Length--; } else if (!char.IsControl(key.KeyChar)) buffer.Append(key.KeyChar); }
                        token = buffer.ToString(); Console.Write("\nChat ID："); chat = Console.ReadLine() ?? "";
                    }
                    Credentials.Save(store, token.Trim(), chat.Trim()); result = new { status = "saved", credentials_ready = true }; break;
                case "test-all":
                    var duration = int.Parse(Value("--seconds", "300")); if (duration is < 1 or > 1800) throw new ArgumentException("测试窗口必须在 1 到 1800 秒之间。");
                    StateJson.Write(store.PathFor("test-window.json"), new { started_at = StateJson.Now, expires_at = StateJson.Now + duration }); result = new { status = "enabled", seconds = duration }; break;
                case "end-test": File.Delete(store.PathFor("test-window.json")); result = new { status = "disabled" }; break;
                case "test":
                    if (!flags.Contains("--send")) result = new { status = "prepared", message = "✅ Codex Telegram Notifier 测试消息" };
                    else if (store.Read() is var config && config.ContainsKey("enabled") && !StateJson.IsTrue(config["enabled"])) result = NotificationCore.Result("ignored", "paused");
                    else result = new { status = "sent", message_id = await transport.SendAsync("✅ Codex Telegram Notifier 测试消息", store) };
                    break;
                case "event": case "replay":
                    if (command == "replay" && !SessionPaths.IsSession(Argument(), home)) throw new InvalidDataException("replay 必须使用 Codex 会话目录中的记录。");
                    var events = command == "replay" ? CompletionReader.CompletedTurns(Argument()).ToArray() : [CompletionReader.FromPayload(StateJson.Read(Argument()), home)];
                    var outcomes = new List<JsonObject>(); foreach (var item in events) outcomes.Add(await core.DeliverAsync(item, flags.Contains("--send")));
                    result = outcomes; break;
                case "hook-plan":
                    var plan = new HookTrust(home, Environment.ProcessPath!, store.DirectoryPath, AppContext.BaseDirectory);
                    result = new { requires_approval = true, command = plan.Command, state_directory = store.DirectoryPath, codex_home = home,
                        handler = new JsonObject { ["type"] = "command", ["command"] = plan.Command, ["commandWindows"] = plan.Command, ["async"] = true, ["timeout"] = 3 },
                        effect = "仅准备工具箱 Stop 入口；接入时替换旧 Telegram 入口，保留普通 notify 和其他 Hook。安装后仍需运行时信任检查。" };
                    if (options.TryGetValue("--output", out var output)) StateJson.Write(output, result);
                    break;
                default: throw new ArgumentException("不支持的命令。");
            }
            Console.WriteLine(JsonSerializer.Serialize(result, StateJson.Options));
            return result is IEnumerable<JsonObject> list && list.Any(row => StateJson.Text(row, "status") is "unknown" or "failed") ? 1 : 0;
        }
        catch (Exception ex)
        {
            if (command == "hook") { Console.WriteLine("{}"); return 0; }
            Console.Error.WriteLine(JsonSerializer.Serialize(new { status = ex is DeliveryException delivery ? delivery.Status : "rejected", error = ex is DeliveryException ? ex.Message : "操作未完成，请检查参数、配置或本地状态。" })); return 1;
        }
    }
    private static bool CredentialsReady(StateStore store) { try { var pair = Credentials.Get(store); return pair.Token != "" && pair.Chat != ""; } catch { return false; } }
    private static async Task HookAsync(StateStore store, string home)
    {
        var data = JsonNode.Parse(await Console.In.ReadToEndAsync()) as JsonObject ?? throw new InvalidDataException();
        var payload = new JsonObject(); foreach (var key in new[] { "hook_event_name", "session_id", "turn_id", "transcript_path" })
            if (data[key] is { } value) payload[key] = value.DeepClone();
        var received = StateJson.Now;
        StateJson.Write(store.PathFor(Path.Combine("captures", Guid.NewGuid().ToString("N") + ".json")), new { payload, received_at = received, text_redacted = true });
        if (!File.Exists(store.PathFor("entry-mode.json")) || StateJson.Text(StateJson.Read(store.PathFor("entry-mode.json")), "mode") != "notify") return;
        StateJson.Write(store.PathFor(Path.Combine("pending", Guid.NewGuid().ToString("N") + ".json")), new { payload, received_at = received });
        var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var arg in new[] { "worker", "--state-dir", store.DirectoryPath, "--codex-home", home }) info.ArgumentList.Add(arg);
        using var process = Process.Start(info) ?? throw new InvalidDataException();
        process.StandardInput.Close(); process.StandardOutput.Close(); process.StandardError.Close();
    }
}
