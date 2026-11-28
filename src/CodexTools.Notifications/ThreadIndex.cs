using Microsoft.Data.Sqlite;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public sealed record ThreadInfo(string Id, string Title, string Cwd, string RolloutPath);
public sealed class ThreadIndex(string home)
{
    public IReadOnlyList<ThreadInfo> List(int limit = 500, string? threadId = null)
    {
        var path = Path.Combine(home, "state_5.sqlite");
        if (!File.Exists(path)) throw new InvalidDataException("找不到 Codex 对话索引，请确认 Codex 已启动。");
        using var connection = new SqliteConnection(new SqliteConnectionStringBuilder { DataSource = path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 2 }.ToString());
        connection.Open();
        using var query = connection.CreateCommand();
        query.CommandText = "SELECT id,name,title,cwd,rollout_path,source FROM threads WHERE archived=0" +
            (threadId is null ? "" : " AND id=$id") + " ORDER BY updated_at DESC";
        if (threadId is not null) query.Parameters.AddWithValue("$id", threadId);
        using var rows = query.ExecuteReader(); var result = new List<ThreadInfo>();
        while (rows.Read())
        {
            string Get(int i) => rows.IsDBNull(i) ? "" : rows.GetString(i);
            if (Get(5) is not ("cli" or "vscode" or "exec")) continue;
            var rollout = Get(4);
            try
            {
                if (!SessionPaths.IsSession(rollout, home)) continue;
                var first = CompletionReader.Records(rollout).FirstOrDefault();
                if (first is null || StateJson.Text(first, "type") != "session_meta" || !CompletionReader.IsRoot(first["payload"]) || StateJson.Text(first["payload"], "id") != Get(0)) continue;
            }
            catch { continue; }
            var title = Get(1);
            if (string.IsNullOrEmpty(title)) { title = string.Join(' ', Get(2).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)); if (title.Length > 120) title = title[..120]; }
            result.Add(new ThreadInfo(Get(0), title, Get(3).Replace(@"\\?\", ""), rollout));
            if (result.Count >= limit) break;
        }
        return result;
    }
    public static ThreadInfo Resolve(string query, IReadOnlyList<ThreadInfo> rows)
    {
        var matches = rows.Where(row => row.Id == query).ToArray();
        if (matches.Length == 0 && query.Length >= 8) matches = rows.Where(row => row.Id.StartsWith(query, StringComparison.Ordinal)).ToArray();
        if (matches.Length == 0) matches = rows.Where(row => row.Title == query).ToArray();
        if (matches.Length != 1) throw new InvalidDataException("对话不存在或有重名；请使用 list 中的明确 ID。");
        return matches[0];
    }
}
