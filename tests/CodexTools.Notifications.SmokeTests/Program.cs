using System.Diagnostics;
using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using CodexTools.Notifications;
using Microsoft.Data.Sqlite;

if (args.FirstOrDefault() == "--attempt")
{
    var childStore = new StateStore(args[1]);
    var childCore = new NotificationCore(childStore, async (_, _) => { File.AppendAllText(childStore.PathFor("fake-send-count.txt"), "send\n"); await Task.Delay(250); return 999L; });
    await childCore.DeliverAsync(new Completion("thread-1", "parallel-turn", "synthetic", "done"), true);
    return;
}

var root = Path.Combine(Path.GetTempPath(), "codex-tools-notifications-tests", Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(root);
var savedEnvironment = new[] { "CODEX_TG_BOT_TOKEN", "CODEX_TG_CHAT_ID" }.ToDictionary(key => key, Environment.GetEnvironmentVariable);
foreach (var key in savedEnvironment.Keys) Environment.SetEnvironmentVariable(key, null);
var checks = 0;
void Check(bool ok, string name) { if (!ok) throw new InvalidOperationException(name); checks++; Console.WriteLine("[PASS] " + name); }
void Throws(Action action, string name) { try { action(); } catch { Check(true, name); return; } throw new InvalidOperationException(name); }
async Task ThrowsAsync(Func<Task> action, string name) { try { await action(); } catch { Check(true, name); return; } throw new InvalidOperationException(name); }
string Status(JsonObject item) => StateJson.Text(item, "status") ?? "";
JsonObject Meta(string id, bool child = false) => new() { ["type"] = "session_meta", ["payload"] = new JsonObject { ["id"] = id, ["cwd"] = @"F:\示例项目", ["source"] = "cli", ["agent_path"] = child ? "/root/worker" : "/root" } };
JsonObject Event(string type, string turn, string? text = null) => new() { ["type"] = "event_msg", ["payload"] = new JsonObject { ["type"] = type, ["turn_id"] = turn, ["last_agent_message"] = text } };
void Rollout(string path, params JsonObject[] items) { Directory.CreateDirectory(Path.GetDirectoryName(path)!); File.WriteAllText(path, string.Join('\n', items.Select(item => item.ToJsonString())) + "\n", new UTF8Encoding(false)); }
try
{
    var store = new StateStore(Path.Combine(root, "state"));
    Check(!store.Allowed("thread-1"), "fresh state does not route a thread");
    store.SetSelected("thread-1", true); Check(store.Allowed("thread-1") && !store.Allowed("thread-2"), "exact thread routing");
    store.SetEnabled(false); Check(!store.Allowed("thread-1"), "pause overrides allowlist"); store.SetEnabled(true);
    var config = store.Read(); config["extension"] = "preserved"; StateJson.Write(store.PathFor("config.json"), config); store.SetSelected("thread-2", true);
    Check(StateJson.Text(store.Read(), "extension") == "preserved", "config edits preserve extra fields");
    StateJson.Write(store.PathFor("test-window.json"), new { started_at = 1000, expires_at = 1300 });
    Check(store.Allowed("other", 1100, 1200) && !store.Allowed("other", 900, 1200) && !store.Allowed("other", 1100, 1300) && !store.Allowed("other", null, 1200), "bounded test window cannot authorize replay");
    StateJson.Write(store.PathFor("test-window.json"), new { started_at = 0, expires_at = 9999 }); Check(!store.Allowed("other", 100, 200), "oversized test window fails closed");
    StateJson.Write(store.PathFor("config.json"), new { version = 1, allowlist = new object[] { 42 } }); Throws(() => store.Read(), "malformed config fails closed");
    StateJson.Write(store.PathFor("config.json"), new { version = 1, allowlist = new[] { "thread-1" } });
    var completed = new Completion("thread-1", "turn-1", @"F:\示例项目", "完成 ✅");
    var sends = 0; var core = new NotificationCore(store, (_, _) => { sends++; return Task.FromResult(123L); });
    Check(Status(await core.DeliverAsync(completed)) == "prepared" && sends == 0 && !Directory.Exists(store.PathFor("deliveries")), "preview does not reserve or send");
    var noCredentials = new NotificationCore(store, (_, _) => Task.FromResult(1L), () => Credentials.Get(store));
    await ThrowsAsync(() => noCredentials.DeliverAsync(completed, true), "credential preflight rejects before reservation");
    Check(!Directory.Exists(store.PathFor("deliveries")), "missing credentials leave no attempted record");
    var beforeNetwork = false;
    var uncertain = new NotificationCore(store, (_, _) => {
        var file = store.PathFor(Path.Combine("deliveries", NotificationCore.Key("thread-1", "turn-1") + ".json"));
        beforeNetwork = Status(StateJson.Read(file)) == "unknown"; throw new IOException("https://secret-token.example");
    });
    var unknown = await uncertain.DeliverAsync(completed, true);
    Check(Status(unknown) == "unknown" && beforeNetwork && !unknown.ToJsonString().Contains("secret-token"), "unknown persisted before transport and errors redact secrets");
    Check(Status(await core.DeliverAsync(completed, true)) == "ignored" && sends == 0, "unknown delivery is never resent");
    Check(Status(await core.DeliverAsync(completed with { TurnId = "turn-2" }, true)) == "sent" && sends == 1, "new turn has its own attempt");
    var attempts = Enumerable.Range(0, 4).Select(async _ =>
    {
        var start = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.ArgumentList.Add("--attempt"); start.ArgumentList.Add(store.DirectoryPath);
        using var process = Process.Start(start)!; var output = process.StandardOutput.ReadToEndAsync(); var error = process.StandardError.ReadToEndAsync(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20)); await output; await error; return process.ExitCode;
    });
    Check((await Task.WhenAll(attempts)).All(code => code == 0) && File.ReadAllLines(store.PathFor("fake-send-count.txt")).Length == 1, "independent processes attempt the same turn only once");
    var unicode = (completed with { Result = string.Concat(Enumerable.Repeat("😀", 4000)) }).Message();
    Check(unicode.EnumerateRunes().Count() == 3500 && !char.IsHighSurrogate(unicode[^1]), "message truncation preserves Unicode code points");

    var home = Path.Combine(root, "home"); var path = Path.Combine(home, "sessions", "rollout-thread-1.jsonl");
    Rollout(path, Meta("thread-1"), Event("task_started", "turn-1"), Event("task_complete", "different", "wrong"), Event("turn_aborted", "different"), Event("task_complete", "turn-1", "完成 ✅"));
    Check(CompletionReader.CompletedTurns(path).Single().Result == "完成 ✅", "completion uses matching started turn and ignores foreign abort");
    File.AppendAllText(path, Event("task_complete", "partial", "unfinished").ToJsonString());
    Check(CompletionReader.CompletedTurns(path).Count() == 1, "partial final JSONL line is ignored");
    var aborted = Path.Combine(home, "sessions", "aborted.jsonl");
    Rollout(aborted, Meta("aborted"), Event("task_started", "t"), Event("turn_aborted", "t"), Event("task_complete", "t", "wrong")); Check(!CompletionReader.CompletedTurns(aborted).Any(), "aborted turn cannot complete");
    var child = Path.Combine(home, "sessions", "child.jsonl");
    Rollout(child, Meta("child", true), Meta("child"), Event("task_started", "t"), Event("task_complete", "t", "wrong")); Check(!CompletionReader.CompletedTurns(child).Any(), "first subagent metadata cannot be replaced by later root metadata");
    var fallback = Path.Combine(home, "sessions", "fallback.jsonl");
    Rollout(fallback, Meta("fallback"), Event("task_started", "t"), new JsonObject { ["type"] = "response_item", ["payload"] = new JsonObject { ["text"] = "response only" } }); Check(!CompletionReader.CompletedTurns(fallback).Any(), "response_item is not completion evidence");
    var hook = new JsonObject { ["hook_event_name"] = "Stop", ["session_id"] = "thread-1", ["turn_id"] = "turn-1", ["transcript_path"] = path };
    Check(CompletionReader.FromPayload(hook, home).ThreadId == "thread-1", "Stop resolves exact persistent completion");
    var mismatch = (JsonObject)hook.DeepClone(); mismatch["session_id"] = "foreign"; Throws(() => CompletionReader.FromPayload(mismatch, home), "mismatched thread rejected");
    Check(!SessionPaths.IsSession(Path.Combine(root, "outside.jsonl"), home) && SessionPaths.IsSession(@"\\?\" + path, home), "physical session boundary handles extended paths");
    var junction = Path.Combine(home, "sessions", "escape"); var outside = Path.Combine(root, "outside"); Directory.CreateDirectory(outside);
    using (var process = Process.Start(new ProcessStartInfo("cmd.exe") { Arguments = $"/c mklink /J \"{junction}\" \"{outside}\"", UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true })!) { await process.WaitForExitAsync(); Check(process.ExitCode == 0, "synthetic junction created"); }
    Check(!SessionPaths.IsSession(Path.Combine(junction, "escape.jsonl"), home), "junction escape fails session containment"); Directory.Delete(junction);

    Directory.CreateDirectory(home);
    using (var database = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = Path.Combine(home, "state_5.sqlite"), Pooling = false }.ToString()))
    {
        database.Open(); using var schema = database.CreateCommand(); schema.CommandText = "PRAGMA journal_mode=WAL; CREATE TABLE threads(id TEXT,name TEXT,title TEXT,cwd TEXT,rollout_path TEXT,source TEXT,archived INTEGER,updated_at INTEGER);"; schema.ExecuteNonQuery();
        using var insert = database.CreateCommand(); insert.CommandText = "INSERT INTO threads VALUES($id,$name,'fallback title',$cwd,$path,'cli',0,1)";
        insert.Parameters.AddWithValue("$id", "thread-1"); insert.Parameters.AddWithValue("$name", "示例对话"); insert.Parameters.AddWithValue("$cwd", @"F:\示例项目"); insert.Parameters.AddWithValue("$path", path); insert.ExecuteNonQuery();
        using var version = database.CreateCommand(); version.CommandText = "select sqlite_version()"; var engineVersion = Version.Parse((string)version.ExecuteScalar()!); Check(engineVersion >= new Version(3, 50, 2), "bundled SQLite version is at least 3.50.2: " + engineVersion);
        var index = new ThreadIndex(home); var rows = index.List(); Check(rows.Count == 1 && rows[0].Title == "示例对话", "read-only thread index sees committed WAL records and rejects child threads");
        Check(ThreadIndex.Resolve("thread-1", rows).Id == "thread-1", "exact index ID resolution"); Throws(() => ThreadIndex.Resolve("示例对话", [rows[0], rows[0] with { Id = "duplicate" }]), "ambiguous titles rejected");
        var worker = new NotificationWorker(store, home, core, index);
        Check(Status(await worker.ProcessAsync(new JsonObject { ["received_at"] = StateJson.Now, ["payload"] = mismatch })) == "rejected", "worker rejects mismatched identity");
        var waitingHook = (JsonObject)hook.DeepClone(); waitingHook["turn_id"] = "not-persisted";
        Check(Status(await worker.ProcessAsync(new JsonObject { ["received_at"] = StateJson.Now, ["payload"] = waitingHook })) == "pending", "worker waits for persistent task_complete");
        Check(Status(await worker.ProcessAsync(new JsonObject { ["received_at"] = StateJson.Now - 121, ["payload"] = waitingHook.DeepClone() })) == "unconfirmed", "worker never sends after completion timeout");
        store.SetEnabled(false); StateJson.Write(store.PathFor("pending/paused.json"), new { received_at = StateJson.Now, payload = hook }); await worker.RunAsync(true);
        Check(!File.Exists(store.PathFor("pending/paused.json")) && Status(StateJson.Read(store.PathFor("processed/paused.json"))) == "ignored", "worker persists processed status before draining paused item"); store.SetEnabled(true);
        var verified = 0; var gui = new GuiService(store, index, _ => { verified++; return Task.CompletedTask; }, (_, _) => Task.FromResult(777L));
        Credentials.Save(store, "123456:synthetic_token", "-100000");
        var selected = await gui.HandleAsync(new JsonObject { ["action"] = "select", ["thread_id"] = "thread-1", ["selected"] = false, ["compact"] = true }); Check(StateJson.IsTrue(selected["ok"]) && !store.Selected().Contains("thread-1"), "GUI and delivery share allowlist state");
        var integration = await gui.HandleAsync(new JsonObject { ["action"] = "integration", ["enabled"] = true }); Check(StateJson.IsTrue(integration["ok"]) && verified == 1, "GUI requires entry trust verification before enabling");
    }
    var plaintext = Encoding.UTF8.GetBytes("{\"bot_token\": \"123456:legacy_token\", \"chat_id\": \"-100000\"}");
    StateJson.Write(store.PathFor("credentials.json"), new { version = 1, dpapi = Convert.ToBase64String(Credentials.Crypt(plaintext)) }); Check(Credentials.LoadStored(store).Token == "123456:legacy_token", "legacy DPAPI JSON envelope is readable without Python");
    foreach (var sample in new[] { (200, "{\"ok\":true,\"result\":{\"message_id\":42}}", "sent"), (400, "", "failed"), (500, "", "unknown"), (200, "bad", "unknown"), (200, "{\"ok\":false}", "failed"), (200, "{\"ok\":true,\"result\":{\"message_id\":true}}", "unknown") })
    {
        using var client = new HttpClient(new FakeHttp(sample.Item1, sample.Item2)); var transport = new TelegramTransport(client);
        string outcome; try { var id = await transport.SendAsync("test", store); outcome = id == 42 ? "sent" : "bad"; } catch (DeliveryException ex) { outcome = ex.Status; Check(!ex.ToString().Contains("legacy_token"), "transport exception redacts token"); }
        Check(outcome == sample.Item3, $"HTTP classification {sample.Item1} / {sample.Item3}");
    }
    var cli = Path.GetFullPath(args.Length > 0 ? args[0] : "src/CodexTools.Desktop/bin/Release/net10.0-windows/CodexTools.exe");
    async Task<(int Exit, string Output)> RunCli(string command, string input = "")
    {
        var start = new ProcessStartInfo(cli) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
        foreach (var item in command.Split(' ').Concat(new[] { "--state-dir", store.DirectoryPath, "--codex-home", home })) start.ArgumentList.Add(item);
        using var process = Process.Start(start)!; var read = process.StandardOutput.ReadToEndAsync(); var errors = process.StandardError.ReadToEndAsync(); await process.StandardInput.WriteAsync(input); process.StandardInput.Close(); await process.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(30));
        return (process.ExitCode, await read + await errors);
    }
    StateJson.Write(store.PathFor("entry-mode.json"), new { mode = "capture_only" });
    var malformedHook = await RunCli("hook", "{ invalid"); Check(malformedHook.Exit == 0 && malformedHook.Output.Trim() == "{}", "malformed Hook always succeeds silently");
    var privateHook = (JsonObject)hook.DeepClone(); privateHook["last_assistant_message"] = "PRIVATE_MESSAGE"; var capture = await RunCli("hook", privateHook.ToJsonString());
    Check(capture.Exit == 0 && capture.Output.Trim() == "{}" && Directory.EnumerateFiles(store.PathFor("captures")).All(file => !File.ReadAllText(file).Contains("PRIVATE_MESSAGE")), "Hook capture redacts messages and does not send");
    var pause = await RunCli("pause"); Check(pause.Exit == 0 && !store.Allowed("thread-1"), "CLI and GUI share pause state");
    var resumes = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => RunCli("resume"))); Check(resumes.All(row => row.Exit == 0) && StateJson.IsTrue(store.Read()["enabled"]), "independent CLI processes serialize config writes");
    var plan = await RunCli("hook-plan"); Check(plan.Exit == 0 && plan.Output.Contains("requires_approval") && !File.Exists(Path.Combine(home, "hooks.json")), "Hook plan does not write Codex configuration");
    var preparedCommand = StateJson.Text(JsonNode.Parse(plan.Output), "command")!;
    Check(StateJson.Text(JsonNode.Parse(plan.Output)?["handler"], "commandWindows") == preparedCommand && JsonNode.Parse(plan.Output)?["handler"]?["command_windows"] is null, "Hook handler preserves exact Codex commandWindows schema");
    var capturesBeforeShell = Directory.Exists(store.PathFor("captures")) ? Directory.EnumerateFiles(store.PathFor("captures")).Count() : 0;
    var shellStart = new ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var item in new[] { "-NoProfile", "-NonInteractive", "-Command", preparedCommand }) shellStart.ArgumentList.Add(item);
    using (var shell = Process.Start(shellStart)!)
    {
        var output = shell.StandardOutput.ReadToEndAsync(); var error = shell.StandardError.ReadToEndAsync();
        await shell.StandardInput.WriteAsync(privateHook.ToJsonString()); shell.StandardInput.Close();
        await shell.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));
        var capturesAfterShell = Directory.Exists(store.PathFor("captures")) ? Directory.EnumerateFiles(store.PathFor("captures")).Count() : 0;
        Check(shell.ExitCode == 0 && (await output).Trim() == "{}" && (await error) == "" && capturesAfterShell == capturesBeforeShell + 1, "prepared Hook command executes synchronously in Windows PowerShell with spaced paths and stdin");
    }
    var preview = await RunCli("test"); Check(preview.Exit == 0 && preview.Output.Contains("prepared"), "CLI test defaults to preview");
    var destination = Path.GetFullPath("artifacts/notifications-summary.json"); StateJson.Write(destination, new { passed = true, checks, synthetic = true, real_network_calls = 0 }); Console.WriteLine($"Notification smoke tests passed: {checks}.");
}
finally
{
    foreach (var pair in savedEnvironment) Environment.SetEnvironmentVariable(pair.Key, pair.Value);
    if (Directory.Exists(root)) Directory.Delete(root, true);
}

sealed class FakeHttp(int status, string body) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token) => Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body) });
}
