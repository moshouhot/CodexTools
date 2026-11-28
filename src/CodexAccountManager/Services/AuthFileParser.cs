using System.Text;
using System.Text.Json;

using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed class AuthFileParser
{
    public static string ComputeFingerprint(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(bytes)).ToLowerInvariant();

    public AuthFileInfo ParseFile(string path)
    {
        if (!File.Exists(path))
            return new(AuthParseKind.Unrecognized, null, null, "未找到认证文件。");

        try
        {
            return ParseBytes(File.ReadAllBytes(path));
        }
        catch (JsonException)
        {
            return new(AuthParseKind.Unrecognized, null, null, "认证文件不是有效 JSON。");
        }
        catch (IOException ex)
        {
            return new(AuthParseKind.Unrecognized, null, null, $"读取认证文件失败：{ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            return new(AuthParseKind.Unrecognized, null, null, $"没有权限读取认证文件：{ex.Message}");
        }
    }

    public string? GetAccessToken(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return null;

        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            var root = document.RootElement;
            var tokens = GetObject(root, "tokens");
            return tokens.HasValue
                ? GetString(tokens.Value, "access_token") ?? GetString(tokens.Value, "accessToken")
                : GetString(root, "access_token") ?? GetString(root, "accessToken");
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string? GetAccountId(ReadOnlySpan<byte> bytes)
    {
        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            var tokens = GetObject(document.RootElement, "tokens");
            if (tokens is { } tokenObject && GetString(tokenObject, "account_id") is { Length: > 0 } accountId)
                return accountId;
            if (TryReadJwtPayload(GetAccessToken(bytes), out var payload))
                return GetNestedString(payload, "https://api.openai.com/auth", "chatgpt_account_id");
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public AuthFileInfo ParseBytes(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty)
            return new(AuthParseKind.Unrecognized, null, null, "认证文件为空。");

        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return new(AuthParseKind.Unrecognized, null, null, "认证文件根节点不是对象。");

            var authMode = GetString(root, "auth_mode") ?? GetString(root, "authMode");
            if (!string.IsNullOrWhiteSpace(authMode) &&
                !string.Equals(authMode, "chatgpt", StringComparison.OrdinalIgnoreCase))
            {
                return new(AuthParseKind.Unsupported, null, null, "当前认证方式不是 ChatGPT 登录。");
            }

            var tokens = GetObject(root, "tokens");
            var email = GetString(root, "email")
                ?? (tokens.HasValue ? GetString(tokens.Value, "email") : null);
            var plan = GetString(root, "plan_type") ?? GetString(root, "planType");

            if (tokens.HasValue)
            {
                var idToken = GetString(tokens.Value, "id_token");
                if (TryReadJwtPayload(idToken, out var idPayload))
                {
                    email ??= GetString(idPayload, "email");
                    plan ??= GetPlanFromClaims(idPayload);
                }

                var accessToken = GetString(tokens.Value, "access_token");
                if (TryReadJwtPayload(accessToken, out var accessPayload))
                {
                    email ??= GetNestedString(accessPayload, "https://api.openai.com/profile", "email");
                    plan ??= GetPlanFromClaims(accessPayload);
                }
            }

            email ??= GetNestedString(root, "account", "email");
            if (string.IsNullOrWhiteSpace(email))
                return new(AuthParseKind.Unrecognized, null, plan, "未能从认证文件识别 ChatGPT 邮箱。");

            var normalizedEmail = email.Trim();
            if (!normalizedEmail.Contains('@', StringComparison.Ordinal) || normalizedEmail.Length > 320)
                return new(AuthParseKind.Unrecognized, null, plan, "认证文件中的邮箱格式不可识别。");

            return new(AuthParseKind.ChatGpt, normalizedEmail, NormalizePlan(plan), null);
        }
        catch (JsonException)
        {
            return new(AuthParseKind.Unrecognized, null, null, "认证文件不是有效 JSON。");
        }
        catch (Exception ex) when (ex is FormatException or ArgumentException or DecoderFallbackException)
        {
            return new(AuthParseKind.Unrecognized, null, null, "认证文件中的身份字段不可识别。");
        }
    }

    private static string? GetPlanFromClaims(JsonElement payload)
    {
        var auth = GetObject(payload, "https://api.openai.com/auth");
        return auth.HasValue
            ? GetString(auth.Value, "chatgpt_plan_type") ?? GetString(auth.Value, "plan_type")
            : GetString(payload, "chatgpt_plan_type") ?? GetString(payload, "plan_type");
    }

    private static string? NormalizePlan(string? plan)
    {
        if (string.IsNullOrWhiteSpace(plan)) return null;
        return plan.Trim().ToLowerInvariant();
    }

    private static bool TryReadJwtPayload(string? token, out JsonElement payload)
    {
        payload = default;
        if (string.IsNullOrWhiteSpace(token)) return false;
        var parts = token.Split('.');
        if (parts.Length < 2) return false;

        try
        {
            var encoded = parts[1].Replace('-', '+').Replace('_', '/');
            encoded = encoded.PadRight(encoded.Length + ((4 - encoded.Length % 4) % 4), '=');
            var bytes = Convert.FromBase64String(encoded);
            using var document = JsonDocument.Parse(bytes);
            payload = document.RootElement.Clone();
            return payload.ValueKind == JsonValueKind.Object;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return false;
        }
    }

    private static JsonElement? GetObject(JsonElement element, string name)
    {
        var value = GetProperty(element, name);
        return value is { ValueKind: JsonValueKind.Object } ? value : null;
    }

    private static string? GetNestedString(JsonElement element, string objectName, string valueName)
    {
        var nested = GetObject(element, objectName);
        return nested.HasValue ? GetString(nested.Value, valueName) : null;
    }

    private static string? GetString(JsonElement element, string name)
    {
        var value = GetProperty(element, name);
        return value is { ValueKind: JsonValueKind.String } ? value.Value.GetString() : null;
    }

    private static JsonElement? GetProperty(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object) return null;
        foreach (var property in element.EnumerateObject())
        {
            if (string.Equals(property.Name, name, StringComparison.OrdinalIgnoreCase))
                return property.Value;
        }
        return null;
    }
}
