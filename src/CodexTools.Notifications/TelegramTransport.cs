using System.Net;
using System.Text;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public sealed class DeliveryException(string status, string message) : Exception(message)
{
    public string Status { get; } = status;
}

public sealed class TelegramTransport(HttpClient client)
{
    public async Task<long> SendAsync(string text, StateStore store, CancellationToken cancellation = default)
    {
        var (token, chat) = Credentials.Get(store);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        // Explicit total deadline replaces urllib's per-operation timeout; ambiguous outcomes never retry.
        deadline.CancelAfter(TimeSpan.FromSeconds(8));
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, "https://api.telegram.org/bot" + token + "/sendMessage")
            { Content = new StringContent(new JsonObject { ["chat_id"] = chat, ["text"] = text }.ToJsonString(), Encoding.UTF8, "application/json") };
            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseContentRead, deadline.Token);
            if (!response.IsSuccessStatusCode)
                throw new DeliveryException((int)response.StatusCode is >= 400 and < 500 ? "failed" : "unknown", $"Telegram HTTP {(int)response.StatusCode}");
            var result = JsonNode.Parse(await response.Content.ReadAsStringAsync(deadline.Token));
            if (StateJson.IsTrue(result?["ok"]) && result?["result"]?["message_id"] is JsonValue id && id.TryGetValue<long>(out var messageId)) return messageId;
            if (result?["ok"] is JsonValue flag && flag.TryGetValue<bool>(out var ok) && !ok) throw new DeliveryException("failed", "Telegram 拒绝消息。");
            throw new DeliveryException("unknown", "Telegram 响应无法确认送达。");
        }
        catch (DeliveryException) { throw; }
        catch { throw new DeliveryException("unknown", "网络或响应异常；可能已送达，不自动重发。"); }
    }
}
