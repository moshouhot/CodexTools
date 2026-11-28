using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public sealed class NotificationCore(StateStore store, Func<string, CancellationToken, Task<long>> sender, Action? preflight = null)
{
    public static string Key(string thread, string turn) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(thread + "\0" + turn))).ToLowerInvariant();
    public async Task<JsonObject> DeliverAsync(Completion completion, bool send = false, string title = "", double? receivedAt = null, CancellationToken cancellation = default)
    {
        if (!store.Allowed(completion.ThreadId, receivedAt)) return Result("ignored", "not_allowlisted");
        var message = completion.Message(title);
        if (!send) return new JsonObject { ["status"] = "prepared", ["thread_id"] = completion.ThreadId, ["turn_id"] = completion.TurnId, ["message"] = message };
        preflight?.Invoke();
        var path = store.PathFor(Path.Combine("deliveries", Key(completion.ThreadId, completion.TurnId) + ".json"));
        using var hold = new StateLock(Path.ChangeExtension(path, ".lock"));
        if (File.Exists(path)) return new JsonObject { ["status"] = "ignored", ["reason"] = "already_attempted", ["previous"] = StateJson.Text(StateJson.Read(path), "status") };
        if (!store.Allowed(completion.ThreadId, receivedAt)) return Result("ignored", "not_allowlisted");
        cancellation.ThrowIfCancellationRequested();
        var result = new JsonObject { ["status"] = "unknown", ["thread_id"] = completion.ThreadId, ["turn_id"] = completion.TurnId,
            ["attempted_at"] = DateTimeOffset.UtcNow.ToString("O") };
        StateJson.Write(path, result);
        try { result["message_id"] = await sender(message, cancellation); result["status"] = "sent"; }
        catch (DeliveryException ex) { result["status"] = ex.Status; result["error"] = ex.Message; }
        catch { result["status"] = "unknown"; result["error"] = "发送结果未知，不自动重发。"; }
        StateJson.Write(path, result); return result;
    }
    public static JsonObject Result(string status, string? reason = null)
    {
        var result = new JsonObject { ["status"] = status }; if (reason is not null) result["reason"] = reason; return result;
    }
}
