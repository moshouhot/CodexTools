using System.Text;

namespace CodexAccountManager.Services;

public static class AtomicFile
{
    public static async Task WriteAllBytesAtomicAsync(
        string targetPath,
        ReadOnlyMemory<byte> content,
        CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(targetPath)
            ?? throw new ArgumentException("Target path has no directory.", nameof(targetPath));
        Directory.CreateDirectory(directory);
        var tempPath = Path.Combine(directory, $".{Path.GetFileName(targetPath)}.{Guid.NewGuid():N}.tmp");

        try
        {
            await using (var stream = new FileStream(
                tempPath,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 64 * 1024,
                options: FileOptions.Asynchronous | FileOptions.WriteThrough))
            {
                await stream.WriteAsync(content, cancellationToken);
                await stream.FlushAsync(cancellationToken);
                stream.Flush(flushToDisk: true);
            }

            ReplaceExistingFile(tempPath, targetPath);
        }
        finally
        {
            TryDelete(tempPath);
        }
    }

    public static void ReplaceExistingFile(string sourcePath, string targetPath)
    {
        if (File.Exists(targetPath))
        {
            try
            {
                File.Replace(sourcePath, targetPath, destinationBackupFileName: null, ignoreMetadataErrors: true);
                return;
            }
            catch (PlatformNotSupportedException)
            {
                // Fall through to Move on platforms/filesystems without Replace.
            }
            catch (IOException)
            {
                // Some user folders/filesystems do not support Replace. Move is still safer
                // than writing directly because sourcePath was already fully flushed.
            }
        }

        File.Move(sourcePath, targetPath, overwrite: true);
    }

    public static void TryDelete(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Cleanup must never hide the original operation failure.
        }
    }

    public static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return;
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch
        {
            // Cleanup must never hide the original operation failure.
        }
    }
}
