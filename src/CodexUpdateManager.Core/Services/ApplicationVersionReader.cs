using System.Text;
using System.Text.Json;

namespace CodexUpdateManager.Core.Services;

public static class ApplicationVersionReader
{
    // ASAR is a Chromium Pickle header followed by a file-data area. JSON alignment
    // padding belongs to headerSize; package offsets start at 8 + headerSize.
    public static string? Read(string installLocation)
    {
        try
        {
            using var file = File.Open(Path.Combine(installLocation, "app", "resources", "app.asar"),
                FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            return ReadArchive(file);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or
                                       InvalidDataException or ArgumentException or OverflowException or InvalidOperationException)
        {
            return null;
        }
    }

    public static string? ReadArchive(Stream archive)
    {
        using var reader = new BinaryReader(archive, Encoding.UTF8, leaveOpen: true);
        if (!archive.CanSeek || archive.Length < 16) throw new InvalidDataException("ASAR header is incomplete.");
        archive.Position = 0;
        if (reader.ReadUInt32() != 4) throw new InvalidDataException("ASAR size pickle is invalid.");
        var headerSize = reader.ReadUInt32();
        var payloadSize = reader.ReadUInt32();
        var jsonSize = reader.ReadUInt32();
        if (headerSize < 8 || payloadSize < 4 || jsonSize > payloadSize - 4 || jsonSize > 32 * 1024 * 1024 || payloadSize > headerSize - 4 ||
            jsonSize > headerSize - 8 || 8L + headerSize > archive.Length)
            throw new InvalidDataException("ASAR header bounds are invalid.");
        using var header = JsonDocument.Parse(reader.ReadBytes(checked((int)jsonSize)));
        if (!header.RootElement.TryGetProperty("files", out var files) ||
            !files.TryGetProperty("package.json", out var entry) ||
            entry.TryGetProperty("unpacked", out var unpacked) && unpacked.ValueKind == JsonValueKind.True)
            return null;
        if (!entry.TryGetProperty("offset", out var offsetElement) || offsetElement.ValueKind != JsonValueKind.String ||
            !entry.TryGetProperty("size", out var sizeElement) ||
            !long.TryParse(offsetElement.GetString(), out var offset) || offset < 0 ||
            !sizeElement.TryGetInt32(out var size) || size < 0 || size > 1024 * 1024)
            throw new InvalidDataException("ASAR package entry is invalid.");
        var position = checked(8L + headerSize + offset);
        if (position > archive.Length || size > archive.Length - position)
            throw new InvalidDataException("ASAR package entry exceeds the archive.");
        archive.Position = position;
        using var package = JsonDocument.Parse(reader.ReadBytes(size));
        if (!package.RootElement.TryGetProperty("version", out var versionElement) ||
            versionElement.ValueKind != JsonValueKind.String) return null;
        var version = versionElement.GetString();
        return Version.TryParse(version, out _) ? version : null;
    }
}
