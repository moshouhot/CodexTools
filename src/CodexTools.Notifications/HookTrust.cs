using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public sealed class HookTrust(string home, string cliPath, string stateDirectory, string projectDirectory)
{
    private static string Literal(string path) => "'" + Path.GetFullPath(path).Replace("'", "''") + "'";
    public string Command => $"& {Literal(cliPath)} hook --state-dir {Literal(stateDirectory)} --codex-home {Literal(home)} | Write-Output";
    public async Task VerifyAsync(CancellationToken cancellation = default)
    {
        var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var process in Process.GetProcessesByName("codex"))
        {
            using (process) { try { if (process.MainModule?.FileName is { } path && File.Exists(path)) candidates.Add(path); } catch { } }
        }
        if (candidates.Count != 1) throw new InvalidDataException("无法唯一识别活跃 Codex runtime，请启动 Codex 后重试。");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellation); timeout.CancelAfter(TimeSpan.FromSeconds(20));
        var info = new ProcessStartInfo(candidates.Single()) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardInput = true,
            RedirectStandardOutput = true, RedirectStandardError = true, StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8 };
        info.ArgumentList.Add("app-server"); info.ArgumentList.Add("--stdio"); info.Environment["CODEX_HOME"] = home;
        using var child = Process.Start(info) ?? throw new InvalidDataException("无法启动 Hook 状态查询。");
        var errors = child.StandardError.ReadToEndAsync(timeout.Token);
        async Task<JsonNode> Request(int id, string method, JsonObject parameters)
        {
            await child.StandardInput.WriteLineAsync(new JsonObject { ["id"] = id, ["method"] = method, ["params"] = parameters }.ToJsonString());
            await child.StandardInput.FlushAsync(timeout.Token);
            while (await child.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                var response = JsonNode.Parse(line);
                if (StateJson.Number(response, "id") != id) continue;
                if (response?["error"] is not null) throw new InvalidDataException("Codex 未能返回 Hook 状态。");
                return response?["result"] ?? throw new InvalidDataException("Hook 状态为空。");
            }
            throw new InvalidDataException("Hook 状态查询已结束。");
        }
        try
        {
            await Request(1, "initialize", new JsonObject { ["clientInfo"] = new JsonObject { ["name"] = "codex_tools_notifications", ["version"] = "1.0" },
                ["capabilities"] = new JsonObject { ["experimentalApi"] = true } });
            await child.StandardInput.WriteLineAsync("{\"method\":\"initialized\",\"params\":{}}");
            var result = await Request(2, "hooks/list", new JsonObject { ["cwds"] = new JsonArray(projectDirectory) });
            var matches = Handlers(result).Where(handler => StateJson.Text(handler, "eventName") == "stop" && StateJson.Text(handler, "command") == Command).ToArray();
            if (matches.Length != 1 || StateJson.Text(matches[0], "trustStatus") != "trusted" || !StateJson.IsTrue(matches[0]["enabled"]))
                throw new InvalidDataException("工具箱完成 Hook 尚未安装、已变更或未信任，无法启动自动推送。");
        }
        finally
        {
            if (!child.HasExited) child.Kill(true);
            await child.WaitForExitAsync(CancellationToken.None);
            try { await errors; } catch (OperationCanceledException) { }
        }
    }
    public static IEnumerable<JsonObject> Handlers(JsonNode? node)
    {
        if (node is JsonObject item)
        {
            if (item.ContainsKey("eventName")) yield return item;
            else foreach (var property in item) foreach (var result in Handlers(property.Value)) yield return result;
        }
        else if (node is JsonArray list) foreach (var value in list) foreach (var result in Handlers(value)) yield return result;
    }
}
