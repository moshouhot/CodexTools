using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed record CodexRateLimitQueryResult(
    RateLimitResponse Response,
    byte[]? UpdatedAuthBytes,
    DateTimeOffset? ResetCreditsUpdatedUtc = null,
    string? SourceFingerprint = null);

public sealed record ResetCreditsQueryResult(
    RateLimitResetCreditsSummary? Summary,
    DateTimeOffset QueriedUtc);

public sealed record CodexDetailsQueryResult(
    RateLimitResponse? RateLimits,
    UsageResponse? Usage,
    byte[]? UpdatedAuthBytes,
    DateTimeOffset? ResetCreditsUpdatedUtc = null,
    string? SourceFingerprint = null);

public sealed record LoginProgress(
    string Message,
    string? Url = null,
    string? UserCode = null,
    bool IsDeviceCode = false);

public sealed record LoginWorkflowResult(byte[] AuthBytes, AuthFileInfo AuthInfo, bool UsedDeviceCode);

public sealed class CodexService : ICodexService
{
    private readonly AppPaths _paths;
    private readonly AuthFileParser _parser;
    private readonly CodexCliLocator _locator;
    private readonly SafeLogger _logger;
    private readonly IResetCreditsClient _resetCreditsClient;

    public CodexService(
        AppPaths paths,
        AuthFileParser parser,
        CodexCliLocator locator,
        SafeLogger logger,
        IResetCreditsClient? resetCreditsClient = null)
    {
        _paths = paths;
        _parser = parser;
        _locator = locator;
        _logger = logger;
        _resetCreditsClient = resetCreditsClient ?? new ResetCreditsClient(parser, logger);
    }

    public CodexCliInfo DetectCli(string? configuredPath = null) => _locator.Detect(configuredPath);

    public async Task<CodexRateLimitQueryResult> QueryRateLimitsAsync(
        AccountRecord account,
        string codexPath,
        bool includeResetCredits = false,
        CancellationToken cancellationToken = default)
    {
        var sourceBytes = await File.ReadAllBytesAsync(account.AuthFilePath, cancellationToken);
        await using var scope = await TempHomeScope.CreateAsync(_paths, sourceBytes, cancellationToken);
        await using var client = await CodexAppServerClient.StartAsync(codexPath, scope.Directory, _logger, cancellationToken);
        var response = await client.ReadRateLimitsAsync(cancellationToken);
        await client.DisposeAsync();
        var updated = await ReadUpdatedAuthBytesAsync(scope, account.NormalizedEmail, sourceBytes, cancellationToken);
        var resetCreditsUpdatedUtc = includeResetCredits
            ? await MergeResetCreditsAsync(response, updated ?? sourceBytes, cancellationToken)
            : null;
        return new(response, updated, resetCreditsUpdatedUtc, scope.SourceFingerprint);
    }

    public async Task<ResetCreditsQueryResult> QueryResetCreditsAsync(
        AccountRecord account,
        CancellationToken cancellationToken = default)
    {
        var authBytes = await File.ReadAllBytesAsync(account.AuthFilePath, cancellationToken);
        ValidateResetCreditAccount(account, authBytes);
        var summary = await _resetCreditsClient.QueryAsync(authBytes, cancellationToken);
        return new(summary, DateTimeOffset.UtcNow);
    }

    public async Task<ResetCreditConsumeResult> ConsumeResetCreditAsync(
        AccountRecord account,
        string creditId,
        string redeemRequestId,
        CancellationToken cancellationToken = default)
    {
        var authBytes = await File.ReadAllBytesAsync(account.AuthFilePath, cancellationToken);
        ValidateResetCreditAccount(account, authBytes);
        return await _resetCreditsClient.ConsumeAsync(authBytes, creditId, redeemRequestId, cancellationToken);
    }

    private void ValidateResetCreditAccount(AccountRecord account, byte[] authBytes)
    {
        var auth = _parser.ParseBytes(authBytes);
        if (!auth.IsChatGpt || auth.NormalizedEmail != account.NormalizedEmail)
            throw new AuthDataException("认证文件与所选账号不一致，请重新登录后再使用重置券。");
    }

    public async Task<CodexDetailsQueryResult> QueryDetailsAsync(
        AccountRecord account,
        string codexPath,
        CancellationToken cancellationToken = default)
    {
        var sourceBytes = await File.ReadAllBytesAsync(account.AuthFilePath, cancellationToken);
        await using var scope = await TempHomeScope.CreateAsync(_paths, sourceBytes, cancellationToken);
        await using var client = await CodexAppServerClient.StartAsync(codexPath, scope.Directory, _logger, cancellationToken);
        var rateLimits = await client.ReadRateLimitsAsync(cancellationToken);
        var usage = await client.ReadUsageAsync(cancellationToken);
        await client.DisposeAsync();
        var updated = await ReadUpdatedAuthBytesAsync(scope, account.NormalizedEmail, sourceBytes, cancellationToken);
        var resetCreditsUpdatedUtc = rateLimits is null
            ? null
            : await MergeResetCreditsAsync(rateLimits, updated ?? sourceBytes, cancellationToken);
        return new(rateLimits, usage, updated, resetCreditsUpdatedUtc, scope.SourceFingerprint);
    }

    public async Task<LoginWorkflowResult> LoginAsync(
        string codexPath,
        string? expectedEmail,
        IProgress<LoginProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        await using var scope = await TempHomeScope.CreateAsync(_paths, null, cancellationToken);
        await using var client = await CodexAppServerClient.StartAsync(codexPath, scope.Directory, _logger, cancellationToken);

        LoginStartInfo? start = null;
        var usedDeviceCode = false;
        try
        {
            try
            {
                progress?.Report(new("正在准备浏览器登录…"));
                start = await client.StartLoginAsync(useDeviceCode: false, cancellationToken);
                if (string.IsNullOrWhiteSpace(start.AuthUrl))
                    throw new CodexProtocolException("Codex 没有返回浏览器登录地址。");

                progress?.Report(new("登录链接已生成，请点击“打开登录页”完成授权。", start.AuthUrl));
            }
            catch (Exception ex) when (ex is CodexProtocolException or InvalidOperationException or System.ComponentModel.Win32Exception)
            {
                _logger.Warn($"浏览器登录入口失败，改用设备码：{ex.Message}");
                if (start is not null)
                    await client.CancelLoginAsync(start.LoginId, cancellationToken);
                usedDeviceCode = true;
                progress?.Report(new("浏览器入口不可用，正在准备设备码登录…"));
                start = await client.StartLoginAsync(useDeviceCode: true, cancellationToken);
                var deviceUrl = start.VerificationUrl ?? start.AuthUrl;
                if (string.IsNullOrWhiteSpace(deviceUrl) || string.IsNullOrWhiteSpace(start.UserCode))
                    throw new CodexProtocolException("Codex 没有返回完整的设备码登录信息。");
                progress?.Report(new("设备码登录链接已生成，请点击“打开登录页”并输入下方代码。", deviceUrl, start.UserCode, true));
            }

            if (start is null)
                throw new CodexProtocolException("未能创建登录会话。");

            using var loginTimeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            loginTimeout.CancelAfter(TimeSpan.FromMinutes(10));
            var completion = await client.WaitForLoginCompletionAsync(start.LoginId, loginTimeout.Token);
            if (!completion.Success && !usedDeviceCode)
            {
                // If the browser flow was started but cannot complete, expose the
                // protocol's supported Device Code fallback instead of inventing a web request.
                usedDeviceCode = true;
                progress?.Report(new("浏览器登录未完成，正在准备设备码备用入口…"));
                start = await client.StartLoginAsync(useDeviceCode: true, cancellationToken);
                var deviceUrl = start.VerificationUrl ?? start.AuthUrl;
                if (string.IsNullOrWhiteSpace(deviceUrl) || string.IsNullOrWhiteSpace(start.UserCode))
                    throw new CodexProtocolException("Codex 没有返回完整的设备码登录信息。");
                progress?.Report(new("设备码登录链接已生成，请点击“打开登录页”并输入下方代码。", deviceUrl, start.UserCode, true));
                completion = await client.WaitForLoginCompletionAsync(start.LoginId, loginTimeout.Token);
            }
            if (!completion.Success)
            {
                var message = string.IsNullOrWhiteSpace(completion.Error)
                    ? "登录未完成。"
                    : completion.Error;
                throw new CodexProtocolException(SafeLogger.Redact(message));
            }

            progress?.Report(new("登录已完成，正在校验并保存账号…"));
            var bytes = await scope.ReadAuthBytesWhenStableAsync(
                TimeSpan.FromSeconds(30),
                _parser,
                expectedEmail: null,
                cancellationToken);
            var info = _parser.ParseBytes(bytes);
            if (!info.IsChatGpt)
                throw new AuthDataException(info.Error ?? "登录结果不是可识别的 ChatGPT 账号。");

            return new(bytes, info, usedDeviceCode);
        }
        catch (OperationCanceledException)
        {
            if (start is not null)
                await client.CancelLoginAsync(start.LoginId);
            throw;
        }
        catch
        {
            if (start is not null)
                await client.CancelLoginAsync(start.LoginId);
            throw;
        }
    }

    private async Task<DateTimeOffset?> MergeResetCreditsAsync(
        RateLimitResponse response,
        ReadOnlyMemory<byte> authBytes,
        CancellationToken cancellationToken)
    {
        var resetCredits = await _resetCreditsClient.QueryAsync(authBytes, cancellationToken);
        if (resetCredits is null) return null;
        response.RateLimitResetCredits = resetCredits;
        return DateTimeOffset.UtcNow;
    }

    private async Task<byte[]?> ReadUpdatedAuthBytesAsync(
        TempHomeScope scope,
        string expectedEmail,
        byte[] originalBytes,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(scope.AuthFilePath)) return null;
        try
        {
            var bytes = await File.ReadAllBytesAsync(scope.AuthFilePath, cancellationToken);
            var info = _parser.ParseBytes(bytes);
            if (info.IsChatGpt && info.NormalizedEmail == expectedEmail && !bytes.AsSpan().SequenceEqual(originalBytes))
                return bytes;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.Warn($"读取隔离目录中的最新认证文件失败：{ex.Message}");
        }
        return null;
    }

}
