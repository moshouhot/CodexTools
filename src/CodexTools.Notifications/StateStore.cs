using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public static class StateJson
{
    public static readonly JsonSerializerOptions Options = new() { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, WriteIndented = true };
    public static JsonObject Read(string path) => JsonNode.Parse(File.ReadAllText(path, Encoding.UTF8)) as JsonObject
        ?? throw new InvalidDataException("JSON 必须是对象。");

    public static void Write(string path, object value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                var bytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(value, Options) + "\n");
                stream.Write(bytes);
                stream.Flush(true);
            }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }

    public static string? Text(JsonNode? node, string key) => node?[key] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
    public static double? Number(JsonNode? node, string key) => node?[key] is JsonValue value && value.TryGetValue<double>(out var number) && double.IsFinite(number) ? number : null;
    public static bool IsTrue(JsonNode? value) => value is JsonValue item && item.TryGetValue<bool>(out var result) && result;
    public static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
}

/// <summary>Byte-zero lock compatible with the original Windows msvcrt.locking protocol.</summary>
public sealed class StateLock : IDisposable
{
    private readonly FileStream stream;
    public StateLock(string path, TimeSpan? timeout = null)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        stream = new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        var timer = Stopwatch.StartNew();
        try
        {
            while (true)
            {
                try { stream.Lock(0, 1); break; }
                catch (IOException) when (timer.Elapsed < (timeout ?? TimeSpan.FromSeconds(5))) { Thread.Sleep(20); }
                catch (IOException) { throw new TimeoutException("配置正在被其他进程使用。"); }
            }
        }
        catch { stream.Dispose(); throw; }
    }
    public void Dispose() { try { stream.Unlock(0, 1); } finally { stream.Dispose(); } }
}

public sealed class StateStore(string directory)
{
    public string DirectoryPath { get; } = Path.GetFullPath(directory);
    public string PathFor(string name) => Path.Combine(DirectoryPath, name);
    public JsonObject Read()
    {
        if (!File.Exists(PathFor("config.json"))) return new JsonObject { ["version"] = 1, ["allowlist"] = new JsonArray() };
        var data = StateJson.Read(PathFor("config.json"));
        if (StateJson.Number(data, "version") != 1 || data["allowlist"] is not JsonArray ids ||
            ids.Any(id => id is not JsonValue value || !value.TryGetValue<string>(out var text) || string.IsNullOrEmpty(text)))
            throw new InvalidDataException("无效配置；已停止 Telegram 路由。");
        return data;
    }
    public IReadOnlyList<string> Selected() => ((JsonArray)Read()["allowlist"]!).Select(id => id!.GetValue<string>()).ToArray();
    public bool Allowed(string thread, double? receivedAt = null, double? now = null)
    {
        var data = Read();
        if (data.ContainsKey("enabled") && !StateJson.IsTrue(data["enabled"])) return false;
        if (((JsonArray)data["allowlist"]!).Any(id => id!.GetValue<string>() == thread)) return true;
        if (receivedAt is null || !double.IsFinite(receivedAt.Value)) return false;
        try
        {
            var window = StateJson.Read(PathFor("test-window.json"));
            var start = StateJson.Number(window, "started_at"); var end = StateJson.Number(window, "expires_at");
            return start is not null && end is not null && start <= receivedAt && receivedAt <= (now ?? StateJson.Now) &&
                (now ?? StateJson.Now) < end && end - start > 0 && end - start <= 1800;
        }
        catch (Exception ex) when (ex is IOException or JsonException or InvalidDataException) { return false; }
    }
    public JsonObject SetSelected(string thread, bool selected)
    {
        if (string.IsNullOrEmpty(thread)) throw new ArgumentException("对话 ID 不能为空。");
        using var hold = new StateLock(PathFor("config.lock"));
        var data = Read(); var ids = ((JsonArray)data["allowlist"]!).Select(id => id!.GetValue<string>()).ToHashSet(StringComparer.Ordinal);
        if (selected) ids.Add(thread); else ids.Remove(thread);
        data["allowlist"] = new JsonArray(ids.Order(StringComparer.Ordinal).Select(id => (JsonNode?)JsonValue.Create(id)).ToArray());
        StateJson.Write(PathFor("config.json"), data); return data;
    }
    public JsonObject SetEnabled(bool enabled)
    {
        using var hold = new StateLock(PathFor("config.lock"));
        var data = Read(); data["enabled"] = enabled; StateJson.Write(PathFor("config.json"), data); return data;
    }
}
