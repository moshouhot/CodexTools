using System.Text.Json;

namespace CodexAccountManager.Services;

internal sealed record UsagePoint(long At, string Plan, long WeekReset, long ShortReset, int Weekly, int Short,
    string Model, string Tier, long Input, long Cached, long Written, long Output, long Total);

internal sealed record RolloutCursor
{
    public long Offset { get; set; }
    public long Modified { get; set; }
    public string Owner { get; set; } = "";
    public string Model { get; set; } = "";
    public string Tier { get; set; } = "";
    public long Total { get; set; }
    public List<UsagePoint> Points { get; set; } = [];
}

internal static class CodexUsageCostReader
{
    private static JsonElement Field(this JsonElement obj, string name) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var value) ? value : default;

    private static string Text(this JsonElement obj, string name) =>
        obj.Field(name) is { ValueKind: JsonValueKind.String } value ? value.GetString()! : "";

    private static long Number(this JsonElement obj, string name, long fallback = -1) =>
        obj.Field(name) is { ValueKind: JsonValueKind.Number } value && value.TryGetInt64(out var n) ? n : fallback;

    private static int Used(JsonElement window) =>
        window.Field("used_percent") is { ValueKind: JsonValueKind.Number } value &&
        value.TryGetDecimal(out var n) && n is >= 0 and <= 100 ? (int)n : -1;

    public static string Owner(string? account, string? user) =>
        string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(user) ? "" : account + ":" + user;

    public static bool Update(string home, Dictionary<string, RolloutCursor> files, DateTimeOffset since, CancellationToken ct)
    {
        var changed = false;
        var cutoff = since.ToUnixTimeMilliseconds();
        foreach (var key in files.Keys.ToList())
        {
            var cursor = files[key];
            if (cursor.Modified < since.UtcTicks) changed |= files.Remove(key);
            else changed |= cursor.Points.RemoveAll(p => p.At < cutoff) > 0;
        }
        var options = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var directory in new[] { "sessions", "archived_sessions" })
        {
            var root = new DirectoryInfo(Path.Combine(home, directory));
            if (!root.Exists) continue;
            foreach (var file in root.EnumerateFiles("*.jsonl", options))
            {
                ct.ThrowIfCancellationRequested();
                if (file.LastWriteTimeUtc < since.UtcDateTime) continue;
                files.TryGetValue(file.Name, out var cursor);
                if (cursor?.Offset == file.Length && cursor.Modified == file.LastWriteTimeUtc.Ticks) continue;
                try
                {
                    using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                    // Keep the committed cursor untouched if the writer is mid-record.
                    cursor = cursor is null || stream.Length <= cursor.Offset
                        ? new() : cursor with { Points = [.. cursor.Points] };
                    stream.Position = cursor.Offset;
                    using var reader = new StreamReader(stream);
                    while (reader.ReadLine() is { } line)
                    {
                        ct.ThrowIfCancellationRequested();
                        var prefix = line.AsSpan(0, Math.Min(line.Length, 160));
                        if (!prefix.Contains("session_meta", StringComparison.Ordinal) &&
                            !prefix.Contains("turn_context", StringComparison.Ordinal) &&
                            !prefix.Contains("thread_settings_applied", StringComparison.Ordinal) &&
                            !prefix.Contains("token_count", StringComparison.Ordinal)) continue;
                        try
                        {
                            using var doc = JsonDocument.Parse(line);
                            ReadRecord(doc.RootElement, cursor, cutoff);
                        }
                        catch (JsonException)
                        {
                            // A writer may not yet have finished the last line. Re-read on the next pass.
                            if (reader.EndOfStream) break;
                            cursor.Model = "";
                        }
                    }
                    var end = stream.Position;
                    if (end > 0)
                    {
                        stream.Position = end - 1;
                        if (stream.ReadByte() != '\n') continue;
                    }
                    cursor.Offset = end;
                    cursor.Modified = file.LastWriteTimeUtc.Ticks;
                    files[file.Name] = cursor;
                    changed = true;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
        return changed;
    }

    private static void ReadRecord(JsonElement root, RolloutCursor cursor, long cutoff)
    {
        var data = root.Field("payload");
        switch (root.Text("type"))
        {
            case "session_meta":
                var owner = Owner(data.Text("creator_account_id"), data.Text("creator_user_id"));
                if (cursor.Owner != owner) cursor.Points.Clear();
                cursor.Owner = owner;
                cursor.Total = 0;
                cursor.Model = cursor.Tier = "";
                return;
            case "turn_context":
                cursor.Model = data.Text("model");
                return;
            case "event_msg" when data.Text("type") == "thread_settings_applied":
                var settings = data.Field("thread_settings");
                cursor.Tier = settings.Text("service_tier");
                cursor.Model = settings.Text("model");
                return;
            case "event_msg" when data.Text("type") == "token_count":
                break;
            default:
                return;
        }
        var info = data.Field("info");
        var total = info.Field("total_token_usage").Number("total_tokens");
        if (total <= 0 || total == cursor.Total) return;
        var last = info.Field("last_token_usage");
        var continuous = cursor.Total == 0 || total - cursor.Total == last.Number("total_tokens");
        cursor.Total = total;
        if (!root.Field("timestamp").TryGetDate(out var at) || at < cutoff) return;
        var limits = data.Field("rate_limits");
        if (cursor.Owner.Length == 0) return;
        if (limits.Text("limit_id") is not ("" or "codex")) return;
        var primary = limits.Field("primary");
        var secondary = limits.Field("secondary");
        if (primary.Number("window_minutes") == 10080) (primary, secondary) = (secondary, primary);
        if (secondary.Number("window_minutes") != 10080)
        {
            // Retain a gap marker so missing quota data cannot depress the inferred capacity.
            cursor.Points.Add(new(at, "", -1, -1, -1, -1, "", "", 0, 0, 0, 0, total));
            return;
        }
        if (primary.Number("window_minutes") != 300) primary = default;
        // output_tokens already includes reasoning. Never add reasoning_output_tokens a second time.
        var output = last.Number("output_tokens");
        if (info.Field("last_usage_includes_reasoning").ValueKind == JsonValueKind.False)
            output += last.Number("reasoning_output_tokens", 0);
        cursor.Points.Add(new(at, limits.Text("plan_type"), secondary.Number("resets_at"), primary.Number("resets_at"),
            Used(secondary), Used(primary), continuous ? cursor.Model : "", cursor.Tier, last.Number("input_tokens"),
            last.Number("cached_input_tokens", 0), last.Number("cache_write_input_tokens", 0), output, total));
    }

    private static bool TryGetDate(this JsonElement value, out long milliseconds)
    {
        milliseconds = 0;
        if (value.ValueKind != JsonValueKind.String || !value.TryGetDateTimeOffset(out var date)) return false;
        milliseconds = date.ToUnixTimeMilliseconds();
        return true;
    }
}
