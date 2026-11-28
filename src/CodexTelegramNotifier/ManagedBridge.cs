using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading;
using System.Threading.Tasks;
using CodexTools.Notifications;
namespace CodexTelegramNotifier;
public interface ICoreBridge
{
    Task<Reply> CallAsync(object request, CancellationToken cancellation);
}
public sealed class CoreBridge(GuiService service) : ICoreBridge
{
    internal static readonly JsonSerializerOptions Json = new()
    { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, PropertyNameCaseInsensitive = true };
    public Task<Reply> CallAsync(object request, CancellationToken cancellation) => Task.Run(async () =>
    {
        var input = JsonSerializer.SerializeToNode(request, Json) as JsonObject ?? throw new InvalidDataException();
        var response = await service.HandleAsync(input, cancellation);
        return response.Deserialize<Reply>(Json) ?? new Reply { Error = "本地服务没有返回可读取的结果。" };
    }, cancellation);
}
