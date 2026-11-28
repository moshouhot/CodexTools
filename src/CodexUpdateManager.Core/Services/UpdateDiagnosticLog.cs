using System.Diagnostics;
using System.Text;
using System.Text.Json;

namespace CodexUpdateManager.Core.Services;

public sealed class UpdateDiagnosticLog(string? directory = null)
{
    public string DirectoryPath { get; } = directory ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "CodexUpdateManager", "logs");
    public string NewOperation() => Guid.NewGuid().ToString("N");
    public string GetPath(string operationId)
    {
        if (!Guid.TryParseExact(operationId, "N", out _)) throw new ArgumentException("Invalid update operation ID.");
        return Path.Combine(DirectoryPath, operationId + ".jsonl");
    }
    public void Write(string operationId, string phase, string message)
    {
        try
        {
            Directory.CreateDirectory(DirectoryPath);
            File.AppendAllText(GetPath(operationId), JsonSerializer.Serialize(new
            {
                time = DateTimeOffset.Now, operation_id = operationId, process_id = Environment.ProcessId, phase, message
            }) + Environment.NewLine, new UTF8Encoding(false));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Debug.WriteLine("Update diagnostic log failed: " + ex.Message);
        }
    }
}
