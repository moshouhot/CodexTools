using System.Diagnostics.Eventing.Reader;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace CodexUpdateManager.Core.Services;

public sealed partial class StagedPackageEventProvider
{
    private const string LogName = "Microsoft-Windows-AppXDeploymentServer/Operational";
    private const int MaxEvents = 2500;

    [GeneratedRegex(@"^(?<full>OpenAI\.Codex_(?<version>\d+\.\d+\.\d+\.\d+)_x64__2p2nqsd0c76g0)$", RegexOptions.CultureInvariant)]
    private static partial Regex PackageRegex();

    public Task<(string? Version, string? PackageFullName)> FindHigherStagedAsync(
        string currentVersion,
        CancellationToken cancellationToken = default)
    {
        return Task.Run(() => FindHigherStaged(currentVersion, cancellationToken), cancellationToken);
    }

    private static (string? Version, string? PackageFullName) FindHigherStaged(
        string currentVersion,
        CancellationToken cancellationToken)
    {
        if (!Version.TryParse(currentVersion, out var current))
            throw new InvalidOperationException($"无法解析当前 Codex 版本：{currentVersion}");

        var latestKnownState = new Dictionary<string, bool>(StringComparer.OrdinalIgnoreCase);
        var versions = new Dictionary<string, Version>(StringComparer.OrdinalIgnoreCase);
        var query = new EventLogQuery(LogName, PathType.LogName, "*[System[(EventID=400)]]")
        {
            ReverseDirection = true,
        };

        using var reader = new EventLogReader(query);
        for (var count = 0; count < MaxEvents; count++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            using var record = reader.ReadEvent();
            if (record is null)
                break;

            string packageFullName;
            int deploymentOperation;
            try
            {
                var document = XDocument.Parse(record.ToXml());
                XNamespace ns = "http://schemas.microsoft.com/win/2004/08/events/event";
                var data = document.Descendants(ns + "Data")
                    .Where(item => item.Attribute("Name") is not null)
                    .ToDictionary(
                        item => item.Attribute("Name")!.Value,
                        item => item.Value,
                        StringComparer.OrdinalIgnoreCase);

                if (!data.TryGetValue("PackageFullName", out packageFullName!) ||
                    !data.TryGetValue("DeploymentOperation", out var operationText) ||
                    !int.TryParse(operationText, out deploymentOperation))
                {
                    continue;
                }
            }
            catch (Exception ex) when (ex is EventLogException or System.Xml.XmlException)
            {
                continue;
            }

            var match = PackageRegex().Match(packageFullName);
            if (!match.Success)
                continue;

            var fullName = match.Groups["full"].Value;
            if (latestKnownState.ContainsKey(fullName))
                continue;

            var isStage = deploymentOperation == 4;
            var isDeStage = deploymentOperation == 5;
            if (!isDeStage && !isStage)
                continue;

            latestKnownState[fullName] = isStage;
            if (Version.TryParse(match.Groups["version"].Value, out var version))
                versions[fullName] = version;
        }

        var candidate = latestKnownState
            .Where(pair => pair.Value && versions.TryGetValue(pair.Key, out var version) && version > current)
            .Select(pair => new { FullName = pair.Key, Version = versions[pair.Key] })
            .OrderByDescending(item => item.Version)
            .FirstOrDefault();

        return candidate is null
            ? (null, null)
            : (candidate.Version.ToString(), candidate.FullName);
    }
}
