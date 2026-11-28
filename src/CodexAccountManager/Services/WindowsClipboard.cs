using System.Runtime.InteropServices;

namespace CodexAccountManager.Services;

/// <summary>
/// 使用 Win32 剪贴板 API 复制短文本，避免 WPF/OLE Flush 在剪贴板被占用时抛异常。
/// </summary>
public static class WindowsClipboard
{
    private const uint CfUnicodeText = 13;
    private const uint GmemMoveable = 0x0002;
    private const uint GmemZeroInit = 0x0040;

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool OpenClipboard(nint newOwner);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint format, nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint flags, nuint bytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalUnlock(nint memory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint memory);

    public static bool TrySetText(string text, int attempts = 20, int retryDelayMs = 50)
    {
        if (string.IsNullOrEmpty(text)) return false;
        var bytes = (nuint)((text.Length + 1) * sizeof(char));

        for (var attempt = 0; attempt < Math.Max(1, attempts); attempt++)
        {
            if (!OpenClipboard(nint.Zero))
            {
                Thread.Sleep(Math.Max(1, retryDelayMs));
                continue;
            }

            nint memory = nint.Zero;
            try
            {
                if (!EmptyClipboard()) return false;
                memory = GlobalAlloc(GmemMoveable | GmemZeroInit, bytes);
                if (memory == nint.Zero) return false;
                var locked = GlobalLock(memory);
                if (locked == nint.Zero) return false;
                try
                {
                    Marshal.Copy(text.ToCharArray(), 0, locked, text.Length);
                    Marshal.WriteInt16(locked, text.Length * sizeof(char), 0);
                }
                finally
                {
                    GlobalUnlock(memory);
                }

                if (SetClipboardData(CfUnicodeText, memory) == nint.Zero)
                    return false;

                // Ownership transfers to the system after SetClipboardData succeeds.
                memory = nint.Zero;
                return true;
            }
            finally
            {
                if (memory != nint.Zero) GlobalFree(memory);
                CloseClipboard();
            }
        }

        return false;
    }
}
