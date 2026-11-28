using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;

using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public interface IResetCreditsClient
{
    Task<RateLimitResetCreditsSummary?> QueryAsync(
        ReadOnlyMemory<byte> authBytes,
        CancellationToken cancellationToken = default);

    Task<ResetCreditConsumeResult> ConsumeAsync(
        ReadOnlyMemory<byte> authBytes,
        string creditId,
        string redeemRequestId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Client for the reset-credit endpoints used by the Codex desktop app.
/// Reading and consuming credits are separate operations; consumption never retries automatically.
/// </summary>
public sealed class ResetCreditsClient : IResetCreditsClient
{
    private const string Endpoint = "https://chatgpt.com/backend-api/wham/rate-limit-reset-credits";
    private static readonly HttpClient SharedHttpClient = CreateHttpClient();

    private readonly AuthFileParser _parser;
    private readonly SafeLogger _logger;
    private readonly HttpClient _httpClient;

    public ResetCreditsClient(AuthFileParser parser, SafeLogger logger, HttpClient? httpClient = null)
    {
        _parser = parser;
        _logger = logger;
        _httpClient = httpClient ?? SharedHttpClient;
    }

    public async Task<RateLimitResetCreditsSummary?> QueryAsync(
        ReadOnlyMemory<byte> authBytes,
        CancellationToken cancellationToken = default)
    {
        var accessToken = _parser.GetAccessToken(authBytes.Span);
        if (string.IsNullOrWhiteSpace(accessToken)) return null;

        using var request = CreateRequest(HttpMethod.Get, Endpoint, accessToken, authBytes.Span);

        try
        {
            using var response = await _httpClient.SendAsync(
                request,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);

            if (response.StatusCode is HttpStatusCode.Unauthorized or
                HttpStatusCode.Forbidden or
                HttpStatusCode.NotFound)
                return null;

            if (!response.IsSuccessStatusCode)
            {
                _logger.Warn($"读取重置次数接口失败，HTTP {(int)response.StatusCode}；保留 app-server 返回的数据。");
                return null;
            }

            var payload = await response.Content.ReadAsByteArrayAsync(cancellationToken);
            return ParsePayload(payload);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.Warn("读取重置次数接口超时；保留 app-server 返回的数据。");
            return null;
        }
        catch (HttpRequestException)
        {
            _logger.Warn("读取重置次数接口网络失败；保留 app-server 返回的数据。");
            return null;
        }
        catch (JsonException)
        {
            _logger.Warn("读取重置次数接口返回的数据无法解析；保留 app-server 返回的数据。");
            return null;
        }
    }

    public async Task<ResetCreditConsumeResult> ConsumeAsync(
        ReadOnlyMemory<byte> authBytes,
        string creditId,
        string redeemRequestId,
        CancellationToken cancellationToken = default)
    {
        var accessToken = _parser.GetAccessToken(authBytes.Span);
        if (string.IsNullOrWhiteSpace(accessToken) || string.IsNullOrWhiteSpace(creditId) ||
            !Guid.TryParse(redeemRequestId, out _))
            return new(ResetCreditConsumeCode.Rejected);

        cancellationToken.ThrowIfCancellationRequested();
        using var request = CreateRequest(HttpMethod.Post, Endpoint + "/consume", accessToken, authBytes.Span);
        request.Content = JsonContent.Create(new { credit_id = creditId, redeem_request_id = redeemRequestId });
        try
        {
            using var response = await _httpClient.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode)
                return new((int)response.StatusCode >= 500
                    ? ResetCreditConsumeCode.Unknown : ResetCreditConsumeCode.Rejected);

            using var payload = JsonDocument.Parse(await response.Content.ReadAsByteArrayAsync(cancellationToken));
            var root = payload.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("code", out var code) || code.ValueKind != JsonValueKind.String)
                return new(ResetCreditConsumeCode.Unknown);
            var result = code.GetString() switch
            {
                "reset" => ResetCreditConsumeCode.Reset,
                "already_redeemed" => ResetCreditConsumeCode.AlreadyRedeemed,
                "no_credit" => ResetCreditConsumeCode.NoCredit,
                "nothing_to_reset" => ResetCreditConsumeCode.NothingToReset,
                _ => ResetCreditConsumeCode.Unknown,
            };
            if (result is ResetCreditConsumeCode.Reset or ResetCreditConsumeCode.AlreadyRedeemed)
            {
                if (!root.TryGetProperty("credit", out var credit) || credit.ValueKind != JsonValueKind.Object ||
                    !credit.TryGetProperty("id", out var id) || id.ValueKind != JsonValueKind.String || id.GetString() != creditId ||
                    !credit.TryGetProperty("reset_type", out var type) || type.ValueKind != JsonValueKind.String ||
                    type.GetString() != "codex_rate_limits")
                    return new(ResetCreditConsumeCode.Unknown);
            }
            return new(result);
        }
        catch (Exception ex) when (ex is OperationCanceledException or HttpRequestException or IOException or JsonException)
        {
            _logger.Warn("使用重置券未收到可确认的结果，请刷新后核对；未自动重试。");
            return new(ResetCreditConsumeCode.Unknown);
        }
    }

    private HttpRequestMessage CreateRequest(HttpMethod method, string endpoint, string token, ReadOnlySpan<byte> authBytes)
    {
        var request = new HttpRequestMessage(method, endpoint);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (_parser.GetAccountId(authBytes) is { Length: > 0 } accountId)
            request.Headers.TryAddWithoutValidation("ChatGPT-Account-Id", accountId);
        request.Headers.TryAddWithoutValidation("OAI-Language", "en");
        request.Headers.TryAddWithoutValidation("originator", "Codex Desktop");
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        return request;
    }

    public static RateLimitResetCreditsSummary? ParsePayload(ReadOnlySpan<byte> payload)
    {
        var response = JsonSerializer.Deserialize<ResetCreditsApiResponse>(payload, JsonStore.Options);
        if (response is null) return null;

        var count = response.ApplicableAvailableCount ?? response.AvailableCount ?? 0;
        return new RateLimitResetCreditsSummary
        {
            AvailableCount = Math.Max(0, count),
            Credits = response.Credits?.Select(credit => new RateLimitResetCredit
            {
                Id = credit.Id ?? string.Empty,
                Title = credit.Title,
                Description = credit.Description,
                ExpiresAt = credit.ExpiresAt,
                ResetType = credit.ResetType,
                Status = credit.Status,
            }).ToList(),
        };
    }

    private static HttpClient CreateHttpClient() => new()
    {
        Timeout = TimeSpan.FromSeconds(15),
    };

    private sealed class ResetCreditsApiResponse
    {
        [JsonPropertyName("available_count")]
        public long? AvailableCount { get; set; }

        [JsonPropertyName("applicable_available_count")]
        public long? ApplicableAvailableCount { get; set; }

        [JsonPropertyName("credits")]
        public List<ResetCreditsApiItem>? Credits { get; set; }
    }

    private sealed class ResetCreditsApiItem
    {
        [JsonPropertyName("id")]
        public string? Id { get; set; }

        [JsonPropertyName("title")]
        public string? Title { get; set; }

        [JsonPropertyName("description")]
        public string? Description { get; set; }

        [JsonPropertyName("expires_at")]
        public DateTimeOffset? ExpiresAt { get; set; }

        [JsonPropertyName("reset_type")]
        public string? ResetType { get; set; }

        [JsonPropertyName("status")]
        public string? Status { get; set; }
    }
}
