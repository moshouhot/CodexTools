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
        if (bytes.IsEmpty) return null;

        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return GetAccountId(root, GetObject(root, "tokens"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string? GetUserId(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return null;

        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            return GetUserId(root, GetObject(root, "tokens"));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public string ComputeAuthIdentityHash(ReadOnlySpan<byte> bytes)
    {
        if (bytes.IsEmpty) return "empty";

        try
        {
            using var document = JsonDocument.Parse(bytes.ToArray());
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return "raw:" + ComputeFingerprint(bytes);

            var authMode = (GetString(root, "auth_mode") ?? GetString(root, "authMode") ?? string.Empty)
                .Trim()
                .ToLowerInvariant();
            var tokens = GetObject(root, "tokens");
            var email = (ExtractEmail(root, tokens) ?? string.Empty).Trim().ToLowerInvariant();
            var userId = (GetUserId(root, tokens) ?? string.Empty).Trim();
            var accountId = (GetAccountId(root, tokens) ?? string.Empty).Trim();

            if (authMode is "" or "chatgpt" && (!string.IsNullOrEmpty(email) || !string.IsNullOrEmpty(userId)))
            {
                return "id:" + ComputeFingerprint(Encoding.UTF8.GetBytes($"chatgpt|{email}|{userId}|{accountId}"));
            }

            return "raw:" + ComputeFingerprint(bytes);
        }
        catch (Exception ex) when (ex is JsonException or FormatException or ArgumentException or DecoderFallbackException)
        {
            return "raw:" + ComputeFingerprint(bytes);
        }
    }

    private static string? GetAccountId(JsonElement root, JsonElement? tokens)
    {
        if (tokens is { } tokenObject)
        {
            var accountId = GetString(tokenObject, "account_id") ?? GetString(tokenObject, "accountId");
            if (!string.IsNullOrWhiteSpace(accountId)) return accountId;
            if (TryReadJwtPayload(GetString(tokenObject, "id_token"), out var idPayload) &&
                GetNestedString(idPayload, "https://api.openai.com/auth", "chatgpt_account_id") is { Length: > 0 } idAccountId)
            {
                return idAccountId;
            }
            var accessToken = GetString(tokenObject, "access_token") ?? GetString(tokenObject, "accessToken");
            if (TryReadJwtPayload(accessToken, out var accessPayload) &&
                GetNestedString(accessPayload, "https://api.openai.com/auth", "chatgpt_account_id") is { Length: > 0 } accessAccountId)
            {
                return accessAccountId;
            }
        }
        else
        {
            var accessToken = GetString(root, "access_token") ?? GetString(root, "accessToken");
            if (TryReadJwtPayload(accessToken, out var accessPayload))
                return GetNestedString(accessPayload, "https://api.openai.com/auth", "chatgpt_account_id");
        }
        return null;
    }

    private static string? GetUserId(JsonElement root, JsonElement? tokens)
    {
        if (tokens is { } tokenObject)
        {
            if (TryReadJwtPayload(GetString(tokenObject, "id_token"), out var idPayload) &&
                GetNestedString(idPayload, "https://api.openai.com/auth", "chatgpt_user_id") is { Length: > 0 } idUserId)
            {
                return idUserId;
            }
            var accessToken = GetString(tokenObject, "access_token") ?? GetString(tokenObject, "accessToken");
            if (TryReadJwtPayload(accessToken, out var accessPayload) &&
                GetNestedString(accessPayload, "https://api.openai.com/auth", "chatgpt_user_id") is { Length: > 0 } accessUserId)
            {
                return accessUserId;
            }
            var tokenUserId = GetString(tokenObject, "user_id") ?? GetString(tokenObject, "userId");
            if (!string.IsNullOrWhiteSpace(tokenUserId)) return tokenUserId;
        }
        return GetString(root, "user_id") ?? GetString(root, "userId");
    }

    private static string? ExtractEmail(JsonElement root, JsonElement? tokens)
    {
        var email = GetString(root, "email")
            ?? (tokens.HasValue ? GetString(tokens.Value, "email") : null);

        if (tokens.HasValue)
        {
            if (email is null && TryReadJwtPayload(GetString(tokens.Value, "id_token"), out var idPayload))
                email = GetString(idPayload, "email");

            var accessToken = GetString(tokens.Value, "access_token") ?? GetString(tokens.Value, "accessToken");
            if (email is null && TryReadJwtPayload(accessToken, out var accessPayload))
                email = GetNestedString(accessPayload, "https://api.openai.com/profile", "email");
        }

        return email ?? GetNestedString(root, "account", "email");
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
            var plan = GetString(root, "plan_type") ?? GetString(root, "planType");

            if (tokens.HasValue)
            {
                if (TryReadJwtPayload(GetString(tokens.Value, "id_token"), out var idPayload))
                    plan ??= GetPlanFromClaims(idPayload);

                if (TryReadJwtPayload(GetString(tokens.Value, "access_token"), out var accessPayload))
                    plan ??= GetPlanFromClaims(accessPayload);
            }

            var email = ExtractEmail(root, tokens);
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
