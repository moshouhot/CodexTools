using CodexUpdateManager.Core.Models;

namespace CodexUpdateManager.Core.Services;

public interface IUpdateCheckService
{
    Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default);
}

public sealed class UpdateCheckService(
    CurrentPackageProvider currentPackageProvider,
    StagedPackageEventProvider stagedPackageEventProvider) : IUpdateCheckService
{
    public async Task<UpdateCheckResult> CheckAsync(CancellationToken cancellationToken = default)
    {
        var current = await currentPackageProvider.GetAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var packages = await currentPackageProvider.GetAllAsync(cancellationToken).ConfigureAwait(false);
            return Evaluate(current, packages, DateTimeOffset.Now);
        }
        catch (UnauthorizedAccessException)
        {
            // History is discovery only. Normal users still pass live identity, status
            // and manifest checks in the elevated installer before any shutdown.
            var staged = await stagedPackageEventProvider.FindHigherStagedAsync(current.Version, cancellationToken).ConfigureAwait(false);
            CodexPackageInfo? target = null;
            if (staged.PackageFullName is not null)
            {
                var location = Path.Combine(Environment.GetEnvironmentVariable("ProgramW6432") ??
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "WindowsApps", staged.PackageFullName);
                target = new CodexPackageInfo("OpenAI.Codex", staged.Version!, staged.PackageFullName, "", location, "",
                    ApplicationVersionReader.Read(location));
            }
            return new UpdateCheckResult(current, staged.Version, staged.PackageFullName, DateTimeOffset.Now,
                target, RequiresElevation: true);
        }
    }

    public static UpdateCheckResult Evaluate(CodexPackageInfo current, IEnumerable<CodexPackageInfo> packages, DateTimeOffset checkedAt)
    {
        if (!Version.TryParse(current.Version, out var installed))
            throw new InvalidOperationException("当前 Windows 包版本无法解析：" + current.Version);
        var target = packages.Where(package => package.Name == "OpenAI.Codex" &&
                package.PackageFamilyName == current.PackageFamilyName && package.Publisher == current.Publisher &&
                string.Equals(package.Architecture, current.Architecture, StringComparison.OrdinalIgnoreCase) &&
                package.SignatureKind == "Store" &&
                package.PackageFullName == $"OpenAI.Codex_{package.Version}_x64__2p2nqsd0c76g0" &&
                Version.TryParse(package.Version, out var version) && version > installed)
            .OrderByDescending(package => Version.Parse(package.Version)).FirstOrDefault();
        return new UpdateCheckResult(current, target?.Version, target?.PackageFullName, checkedAt, target);
    }
}
