using System.Diagnostics;
using System.Security.Principal;
using System.Text.Json;
using CodexUpdateManager.Core.Models;

namespace CodexUpdateManager.Core.Services;

public sealed class CurrentPackageProvider
{
    public async Task<CodexPackageInfo> GetAsync(CancellationToken cancellationToken = default)
    {
        var packages = await ReadPackagesAsync(allUsers: false, cancellationToken).ConfigureAwait(false);
        if (packages.Count != 1)
            throw new InvalidOperationException("当前用户没有唯一的 OpenAI.Codex 安装，已停止检查。");
        return packages[0];
    }

    public Task<IReadOnlyList<CodexPackageInfo>> GetAllAsync(CancellationToken cancellationToken = default)
    {
        using var identity = WindowsIdentity.GetCurrent();
        if (!new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator))
            throw new UnauthorizedAccessException("暂存包的实时状态需要管理员权限核实。");
        return ReadPackagesAsync(allUsers: true, cancellationToken);
    }

    private static async Task<IReadOnlyList<CodexPackageInfo>> ReadPackagesAsync(bool allUsers, CancellationToken cancellationToken)
    {
        var script = "$ErrorActionPreference='Stop'; [Console]::OutputEncoding=New-Object System.Text.UTF8Encoding($false); " +
            "Get-AppxPackage " + (allUsers ? "-AllUsers " : "") + "-Name OpenAI.Codex | " +
            "Select-Object Name,Version,PackageFullName,PackageFamilyName,InstallLocation,Publisher," +
            "@{n='Status';e={$_.Status.ToString()}},@{n='Architecture';e={$_.Architecture.ToString()}}," +
            "@{n='SignatureKind';e={$_.SignatureKind.ToString()}} | ConvertTo-Json -Compress";
        var powershell = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
            "System32", "WindowsPowerShell", "v1.0", "powershell.exe");
        var startInfo = new ProcessStartInfo(powershell)
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true
        };
        startInfo.ArgumentList.Add("-NoProfile");
        startInfo.ArgumentList.Add("-NonInteractive");
        startInfo.ArgumentList.Add("-Command");
        startInfo.ArgumentList.Add(script);
        using var process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动 Windows PowerShell。");
        var stdoutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderrTask = process.StandardError.ReadToEndAsync(cancellationToken);
        try { await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false); }
        catch (OperationCanceledException)
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            throw;
        }
        var stdout = (await stdoutTask.ConfigureAwait(false)).Trim().TrimStart('\uFEFF');
        var stderr = (await stderrTask.ConfigureAwait(false)).Trim();
        if (process.ExitCode != 0)
            throw new InvalidOperationException(string.IsNullOrWhiteSpace(stderr) ? "读取 Codex 程序包信息失败。" : stderr);
        if (string.IsNullOrWhiteSpace(stdout)) return [];
        using var document = JsonDocument.Parse(stdout);
        var roots = document.RootElement.ValueKind == JsonValueKind.Array
            ? document.RootElement.EnumerateArray().ToArray() : [document.RootElement];
        string Text(JsonElement root, string property) => root.GetProperty(property).GetString() ?? "";
        return roots.Select(root =>
        {
            if (Text(root, "Name") != "OpenAI.Codex") throw new InvalidOperationException("程序包身份不是 OpenAI.Codex。");
            var location = Text(root, "InstallLocation");
            return new CodexPackageInfo(Text(root, "Name"), Text(root, "Version"), Text(root, "PackageFullName"),
                Text(root, "PackageFamilyName"), location, Text(root, "Publisher"), ApplicationVersionReader.Read(location),
                Text(root, "Status"), Text(root, "Architecture"), Text(root, "SignatureKind"));
        }).ToArray();
    }
}