using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public sealed record Completion(string ThreadId, string TurnId, string Cwd, string Result, string CompletedAt = "")
{
    public string Message(string title = "")
    {
        var project = Path.GetFileName(Cwd.Replace("\\\\?\\", "").TrimEnd('\\', '/'));
        var text = $"✅ Codex 已完成\n\n项目：{(string.IsNullOrEmpty(project) ? "未知" : project)}\n对话：{(string.IsNullOrEmpty(title) ? ThreadId : title)}\n结果：{Result}";
        // Python counted Unicode code points. Do not split an emoji's surrogate pair.
        var runes = text.EnumerateRunes().Take(3500);
        var result = new StringBuilder();
        foreach (var rune in runes) result.Append(rune);
        return result.ToString();
    }
}

public static class SessionPaths
{
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle handle, StringBuilder buffer, uint length, uint flags);
    public static string Resolve(string path)
    {
        var full = Path.GetFullPath(path);
        using var handle = CreateFileW(full, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero);
        if (!handle.IsInvalid)
        {
            var text = new StringBuilder(32768);
            var length = GetFinalPathNameByHandleW(handle, text, (uint)text.Capacity, 0);
            if (length == 0 || length >= text.Capacity) throw new IOException("无法解析会话实际路径。");
            full = text.ToString();
        }
        else if (File.Exists(full) || Directory.Exists(full)) throw new IOException("无法打开会话路径。");
        else
        {
            var parent = Path.GetDirectoryName(full);
            if (!string.IsNullOrEmpty(parent) && parent != full) full = Path.Combine(Resolve(parent), Path.GetFileName(full));
        }
        if (full.StartsWith(@"\\?\UNC\", StringComparison.Ordinal)) full = @"\\" + full[8..];
        else if (full.StartsWith(@"\\?\", StringComparison.Ordinal)) full = full[4..];
        return Path.TrimEndingDirectorySeparator(full);
    }
    public static bool IsSession(string path, string home)
    {
        var actual = Resolve(path);
        return new[] { "sessions", "archived_sessions" }.Any(name =>
            actual.StartsWith(Resolve(Path.Combine(home, name)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    }
}

public static class CompletionReader
{
    public static bool IsRoot(JsonNode? data) => data is JsonObject && !string.IsNullOrEmpty(StateJson.Text(data, "id")) &&
        (data["thread_source"] is null || StateJson.Text(data, "thread_source") == "user") &&
        (data["agent_path"] is null || StateJson.Text(data, "agent_path") is "" or "/root") &&
        StateJson.Text(data, "source") is "cli" or "vscode" or "exec";

    /// <summary>Only newline-terminated UTF-8 records are committed; ignore an in-flight final line.</summary>
    public static IEnumerable<JsonObject> Records(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        var line = new MemoryStream(); var buffer = new byte[65536];
        try
        {
            int count;
            while ((count = stream.Read(buffer)) != 0)
            {
                int start = 0;
                for (int index = 0; index < count; index++)
                {
                    if (buffer[index] != 10) continue;
                    line.Write(buffer, start, index - start);
                    var record = JsonNode.Parse(line.GetBuffer().AsSpan(0, checked((int)line.Length))) as JsonObject
                        ?? throw new InvalidDataException("rollout 记录必须是对象。");
                    line.SetLength(0); start = index + 1; yield return record;
                }
                line.Write(buffer, start, count - start);
            }
        }
        finally { line.Dispose(); }
    }
    public static IEnumerable<Completion> CompletedTurns(string path)
    {
        JsonObject? metadata = null; string? active = null;
        foreach (var record in Records(path))
        {
            if (record["payload"] is not JsonObject payload) continue;
            var type = StateJson.Text(record, "type");
            if (type == "session_meta" && metadata is null)
            {
                metadata = payload;
                if (!IsRoot(metadata)) yield break;
            }
            else if (metadata is not null && type == "event_msg")
            {
                switch (StateJson.Text(payload, "type"))
                {
                    case "task_started": active = StateJson.Text(payload, "turn_id"); if (active == "") active = null; break;
                    case "turn_aborted": if (payload["turn_id"] is null || StateJson.Text(payload, "turn_id") == active) active = null; break;
                    case "task_complete" when active is not null && StateJson.Text(payload, "turn_id") == active:
                        var result = StateJson.Text(payload, "last_agent_message");
                        if (!string.IsNullOrWhiteSpace(result)) yield return new Completion(StateJson.Text(metadata, "id")!, active,
                            StateJson.Text(metadata, "cwd") ?? "", result.Trim(), StateJson.Text(payload, "completed_at") ?? "");
                        active = null; break;
                }
            }
        }
    }
    public static Completion FromPayload(JsonObject payload, string home)
    {
        var notify = StateJson.Text(payload, "type") == "agent-turn-complete";
        if (!notify && StateJson.Text(payload, "hook_event_name") != "Stop") throw new InvalidDataException("不支持的事件类型。");
        var thread = StateJson.Text(payload, notify ? "thread-id" : "session_id");
        var turn = StateJson.Text(payload, notify ? "turn-id" : "turn_id");
        if (string.IsNullOrEmpty(thread) || string.IsNullOrEmpty(turn)) throw new InvalidDataException("缺少明确 thread-id/turn-id。");
        IEnumerable<string> candidates;
        if (payload["transcript_path"] is not null)
        {
            var path = StateJson.Text(payload, "transcript_path") ?? throw new InvalidDataException("transcript_path 必须是字符串。");
            if (!SessionPaths.IsSession(path, home)) throw new InvalidDataException("transcript_path 不在 Codex 会话目录中。");
            candidates = [SessionPaths.Resolve(path)];
        }
        else candidates = new[] { "sessions", "archived_sessions" }.Select(name => Path.Combine(home, name)).Where(Directory.Exists)
            .SelectMany(root => Directory.EnumerateFiles(root, "*.jsonl", new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint }))
            .Where(path => Path.GetFileName(path).Contains(thread, StringComparison.Ordinal));
        foreach (var path in candidates)
            foreach (var completion in CompletedTurns(path))
                if (completion.ThreadId == thread && completion.TurnId == turn) return completion;
        throw new InvalidDataException("未找到对应主对话的持久化 task_complete；不会发送。");
    }
}
