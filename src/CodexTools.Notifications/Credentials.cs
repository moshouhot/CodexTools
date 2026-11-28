using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace CodexTools.Notifications;

public static class Credentials
{
    [StructLayout(LayoutKind.Sequential)] private struct Blob { public uint Size; public IntPtr Data; }
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptProtectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("crypt32.dll", SetLastError = true)] private static extern bool CryptUnprotectData(ref Blob input, IntPtr description, IntPtr entropy, IntPtr reserved, IntPtr prompt, uint flags, out Blob output);
    [DllImport("kernel32.dll")] private static extern IntPtr LocalFree(IntPtr memory);
    public static byte[] Crypt(byte[] bytes, bool decrypt = false)
    {
        var buffer = Marshal.AllocHGlobal(bytes.Length);
        try
        {
            Marshal.Copy(bytes, 0, buffer, bytes.Length);
            var input = new Blob { Size = (uint)bytes.Length, Data = buffer };
            var success = decrypt ? CryptUnprotectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out var output)
                : CryptProtectData(ref input, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, 1, out output);
            if (!success) throw new InvalidDataException("DPAPI 无法处理凭据，请在原 Windows 用户下重新配置。");
            try { var result = new byte[output.Size]; Marshal.Copy(output.Data, result, 0, result.Length); return result; }
            finally { LocalFree(output.Data); }
        }
        finally { Marshal.FreeHGlobal(buffer); }
    }
    public static void Validate(string token, string chat)
    {
        if (string.IsNullOrEmpty(token) || !token.Contains(':') || token.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ':' and not '_' and not '-'))
            throw new DeliveryException("failed", "Bot Token 格式无效。");
        if (string.IsNullOrWhiteSpace(chat)) throw new DeliveryException("failed", "尚未配置 Telegram 凭据。");
    }
    public static void Save(StateStore store, string token, string chat)
    {
        Validate(token, chat);
        var plaintext = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new { bot_token = token, chat_id = chat.Trim() }));
        try
        {
            var cipher = Crypt(plaintext);
            using var hold = new StateLock(store.PathFor("credentials.lock"));
            StateJson.Write(store.PathFor("credentials.json"), new { version = 1, dpapi = Convert.ToBase64String(cipher) });
        }
        finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext); }
    }
    public static (string Token, string Chat) LoadStored(StateStore store)
    {
        if (!File.Exists(store.PathFor("credentials.json"))) return ("", "");
        byte[]? plaintext = null;
        try
        {
            var envelope = StateJson.Read(store.PathFor("credentials.json"));
            if (StateJson.Number(envelope, "version") != 1) throw new InvalidDataException();
            plaintext = Crypt(Convert.FromBase64String(StateJson.Text(envelope, "dpapi")!), true);
            var data = JsonNode.Parse(plaintext) ?? throw new InvalidDataException();
            return (StateJson.Text(data, "bot_token") ?? "", StateJson.Text(data, "chat_id") ?? "");
        }
        catch { throw new DeliveryException("failed", "本机凭据无法解密，请重新配置。"); }
        finally { if (plaintext is not null) System.Security.Cryptography.CryptographicOperations.ZeroMemory(plaintext); }
    }
    public static (string Token, string Chat) Get(StateStore store)
    {
        var token = Environment.GetEnvironmentVariable("CODEX_TG_BOT_TOKEN") ?? "";
        var chat = Environment.GetEnvironmentVariable("CODEX_TG_CHAT_ID") ?? "";
        if (token == "" && chat == "") (token, chat) = LoadStored(store);
        Validate(token, chat); return (token, chat);
    }
}
