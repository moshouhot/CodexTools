using System.Net.Http;
using System.Text.Json;

namespace CodexAccountManager.Services;

internal sealed class ModelPricingService(AppPaths paths, HttpClient http)
{
    private const string Url = "https://raw.githubusercontent.com/BerriAI/litellm/main/model_prices_and_context_window.json";
    private readonly string _cache = Path.Combine(paths.DataRoot, "usage-model-rates.json");
    private readonly string _t3 = Path.Combine(paths.UserProfile, ".t3", "userdata", "usage-model-rates.json");
    private DateTimeOffset _retryAfter;
    private DateTimeOffset _updated;
    private Dictionary<string, JsonElement> _models = new(StringComparer.OrdinalIgnoreCase);
    public string Source { get; private set; } = "内置参考价";
    public DateTimeOffset? Updated => _models.Count == 0 ? null : _updated;

    public async Task UpdateAsync(DateTimeOffset now, CancellationToken ct)
    {
        if (now < _retryAfter || now - _updated < TimeSpan.FromDays(1)) return;
        foreach (var file in new[] { _cache, _t3 })
        {
            if (!File.Exists(file)) continue;
            try
            {
                using var doc = JsonDocument.Parse(await File.ReadAllBytesAsync(file, ct));
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object ||
                    !root.TryGetProperty("fetchedAtMs", out var time) || time.ValueKind != JsonValueKind.Number ||
                    !time.TryGetInt64(out var ms) || ms <= _updated.ToUnixTimeMilliseconds() || ms > now.ToUnixTimeMilliseconds() ||
                    !root.TryGetProperty("document", out var table)) continue;
                if (Load(table, DateTimeOffset.FromUnixTimeMilliseconds(ms), file == _t3 ? "T3 · LiteLLM" : "LiteLLM 缓存")
                    && now - _updated < TimeSpan.FromDays(1)) return;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }

        _retryAfter = now.AddMinutes(30);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(12));
        try
        {
            var bytes = await http.GetByteArrayAsync(Url, timeout.Token);
            using var doc = JsonDocument.Parse(bytes);
            if (!Load(doc.RootElement, now, "LiteLLM 在线")) return;
            var cache = new { fetchedAtMs = now.ToUnixTimeMilliseconds(), document = _models };
            await AtomicFile.WriteAllBytesAtomicAsync(_cache, JsonSerializer.SerializeToUtf8Bytes(cache), ct);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
        catch (Exception ex) when (ex is HttpRequestException or IOException or UnauthorizedAccessException or JsonException) { }
    }

    private bool Load(JsonElement table, DateTimeOffset at, string source)
    {
        if (table.ValueKind != JsonValueKind.Object) return false;
        var models = new Dictionary<string, JsonElement>(StringComparer.OrdinalIgnoreCase);
        foreach (var entry in table.EnumerateObject())
        {
            var row = entry.Value;
            if (row.ValueKind != JsonValueKind.Object || !row.TryGetProperty("litellm_provider", out var provider) ||
                provider.ValueKind != JsonValueKind.String || !provider.ValueEquals("openai"u8) || Rate(row, "input_cost_per_token") is null ||
                Rate(row, "output_cost_per_token") is null) continue;
            var name = entry.Name.StartsWith("openai/", StringComparison.Ordinal) ? entry.Name[7..] : entry.Name;
            if (!name.Contains('/')) models[name] = row.Clone();
        }
        if (models.Count == 0) return false;
        _models = models;
        _updated = at;
        Source = source;
        return true;
    }

    private static decimal? Rate(JsonElement row, string key) =>
        row.TryGetProperty(key, out var value) && value.ValueKind == JsonValueKind.Number &&
        value.TryGetDecimal(out var price) && price is > 0 and < 1 ? price : null;

    public decimal? Cost(UsagePoint point, out bool builtin)
    {
        builtin = false;
        if (point.Input < 0 || point.Cached < 0 || point.Cached > point.Input || point.Output < 0 ||
            point.Written < 0 || point.Written > point.Input - point.Cached) return null;
        var tier = point.Tier switch
        {
            // Normalize Fast at valuation time so existing usage history is repriced too.
            "" or "standard" or "default" or "auto" or "priority" or "fast" => "",
            "ultrafast" => "_ultrafast",
            "flex" => "_flex",
            _ => null
        };
        if (tier is null) return null;
        var name = point.Model.StartsWith("openai/", StringComparison.Ordinal) ? point.Model[7..] : point.Model;
        var longInput = point.Input > 272_000;
        if (_models.TryGetValue(name, out var row))
        {
            var suffix = (longInput && row.TryGetProperty("input_cost_per_token_above_272k_tokens", out _)
                ? "_above_272k_tokens" : "") + tier;
            var input = Rate(row, "input_cost_per_token" + suffix);
            var output = Rate(row, "output_cost_per_token" + suffix);
            var cached = point.Cached == 0 ? 0m : Rate(row, "cache_read_input_token_cost" + suffix);
            var write = point.Written == 0 ? 0m : Rate(row, "cache_creation_input_token_cost" + suffix);
            if (input.HasValue && output.HasValue && cached.HasValue && write.HasValue)
                return (point.Input - point.Cached - point.Written) * input + point.Cached * cached +
                    point.Output * output + point.Written * write;
        }

        // Offline fallback: https://developers.openai.com/api/docs/pricing (USD / 1M, 2026-12-12).
        decimal unit = name switch
        {
            "gpt-6.3-astra" or "gpt-6.2-astra" => 8m,
            "gpt-6.2-sol" => 2m,
            "gpt-6.1-terra" => 1m,
            "gpt-6-luna" => 0.1m,
            _ => 0m
        };
        if (unit == 0 || tier != "") return null;
        builtin = true;
        var cacheUnit = name == "gpt-6-luna" ? 0.01m : unit / 20;
        var prompt = (point.Input - point.Cached - point.Written) * unit + point.Cached * cacheUnit +
            point.Written * unit * 1.25m;
        return (prompt * (longInput ? 2 : 1) + point.Output * unit * (longInput ? 7.5m : 5m)) / 1_000_000;
    }
}
