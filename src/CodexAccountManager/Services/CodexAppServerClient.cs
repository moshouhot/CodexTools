using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

using CodexAccountManager.Models;

namespace CodexAccountManager.Services;

public sealed class CodexProtocolException : Exception
{
    public CodexProtocolException(
        string message,
        int? code = null,
        bool isRequestRateLimited = false,
        TimeSpan? retryAfter = null) : base(message)
    {
        Code = code;
        IsRequestRateLimited = isRequestRateLimited;
        RetryAfter = retryAfter;
    }

    public int? Code { get; }
    public bool IsRequestRateLimited { get; }
    public TimeSpan? RetryAfter { get; }
}

public sealed record CodexAccountInfo(string? Email, string? PlanType, string? Type);

public sealed record LoginStartInfo(
    string Type,
    string LoginId,
    string? AuthUrl,
    string? VerificationUrl,
    string? UserCode);

public sealed record LoginCompletion(string LoginId, bool Success, string? Error);

public sealed class CodexAppServerClient : IAsyncDisposable
{
    private static readonly TimeSpan DefaultRequestTimeout = TimeSpan.FromSeconds(90);
    private static readonly JsonSerializerOptions ProtocolJsonOptions = new(JsonStore.Options)
    {
        WriteIndented = false,
    };

    private readonly Process _process;
    private readonly SafeLogger _logger;
    private readonly StreamWriter _input;
    private readonly StreamReader _output;
    private readonly CancellationTokenSource _readerCancellation = new();
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pending = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<LoginCompletion>> _loginWaiters = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, LoginCompletion> _earlyLoginCompletions = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private readonly Task _readerTask;
    private readonly Task _stderrTask;
    private long _nextRequestId;
    private int _disposed;

    private CodexAppServerClient(Process process, SafeLogger logger)
    {
        _process = process;
        _logger = logger;
        _input = process.StandardInput;
        _output = process.StandardOutput;
        _readerTask = Task.Run(ReadLoopAsync);
        _stderrTask = Task.Run(DrainStderrAsync);
    }

    public bool IsRunning => !_process.HasExited && Volatile.Read(ref _disposed) == 0;

    public static async Task<CodexAppServerClient> StartAsync(
        string codexPath,
        string codexHome,
        SafeLogger logger,
        CancellationToken cancellationToken = default)
    {
        var startInfo = CodexCliLocator.CreateAppServerStartInfo(codexPath, codexHome);
        var process = new Process
        {
            StartInfo = startInfo,
            EnableRaisingEvents = true,
        };

        try
        {
            if (!process.Start())
                throw new InvalidOperationException("无法启动 Codex app-server。");

            var client = new CodexAppServerClient(process, logger);
            try
            {
                await client.InitializeAsync(cancellationToken);
                return client;
            }
            catch
            {
                await client.DisposeAsync();
                throw;
            }
        }
        catch
        {
            process.Dispose();
            throw;
        }
    }

    public async Task<CodexAccountInfo> ReadAccountAsync(CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("account/read", new { refreshToken = false }, cancellationToken);
        var account = result.TryGetProperty("account", out var accountElement) &&
                      accountElement.ValueKind == JsonValueKind.Object
            ? accountElement
            : default;
        if (account.ValueKind == JsonValueKind.Undefined)
            return new(null, null, null);

        return new(
            GetString(account, "email"),
            GetString(account, "planType"),
            GetString(account, "type"));
    }

    public async Task<RateLimitResponse> ReadRateLimitsAsync(CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("account/rateLimits/read", null, cancellationToken);
        var response = result.Deserialize<RateLimitResponse>(JsonStore.Options);
        return response ?? throw new CodexProtocolException("Codex 未返回额度数据。");
    }

    public async Task<UsageResponse> ReadUsageAsync(CancellationToken cancellationToken = default)
    {
        var result = await RequestAsync("account/usage/read", null, cancellationToken);
        var response = result.Deserialize<UsageResponse>(JsonStore.Options);
        return response ?? throw new CodexProtocolException("Codex 未返回用量数据。");
    }

    public async Task<LoginStartInfo> StartLoginAsync(
        bool useDeviceCode,
        CancellationToken cancellationToken = default)
    {
        object parameters = useDeviceCode
            ? new { type = "chatgptDeviceCode" }
            : new { type = "chatgpt", appBrand = "codex", useHostedLoginSuccessPage = false, codexStreamlinedLogin = false };
        var result = await RequestAsync("account/login/start", parameters, cancellationToken);
        var type = GetString(result, "type") ?? (useDeviceCode ? "chatgptDeviceCode" : "chatgpt");
        var loginId = GetString(result, "loginId");
        if (string.IsNullOrWhiteSpace(loginId))
            throw new CodexProtocolException("Codex 未返回登录会话标识。");

        return new(
            type,
            loginId,
            GetString(result, "authUrl"),
            GetString(result, "verificationUrl"),
            GetString(result, "userCode"));
    }

    public async Task<LoginCompletion> WaitForLoginCompletionAsync(
        string loginId,
        CancellationToken cancellationToken = default)
    {
        if (_earlyLoginCompletions.TryRemove(loginId, out var completed))
            return completed;

        var waiter = new TaskCompletionSource<LoginCompletion>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!_loginWaiters.TryAdd(loginId, waiter))
            throw new InvalidOperationException("登录会话已经在等待中。");

        try
        {
            if (_earlyLoginCompletions.TryRemove(loginId, out completed))
            {
                waiter.TrySetResult(completed);
            }
            return await waiter.Task.WaitAsync(cancellationToken);
        }
        finally
        {
            _loginWaiters.TryRemove(loginId, out _);
        }
    }

    public async Task CancelLoginAsync(string loginId, CancellationToken cancellationToken = default)
    {
        try
        {
            await RequestAsync("account/login/cancel", new { loginId }, cancellationToken);
        }
        catch (Exception ex) when (ex is CodexProtocolException or TimeoutException or OperationCanceledException)
        {
            _logger.Warn($"取消登录会话失败：{ex.Message}");
        }
    }

    private async Task InitializeAsync(CancellationToken cancellationToken)
    {
        await RequestAsync(
            "initialize",
            new
            {
                clientInfo = new
                {
                    name = "codex-account-manager",
                    title = "Codex Account Manager",
                    version = "1.0.0",
                },
                capabilities = new
                {
                    experimentalApi = true,
                },
            },
            cancellationToken);
        await NotifyAsync("initialized", new { }, cancellationToken);
    }

    private async Task<JsonElement> RequestAsync(
        string method,
        object? parameters,
        CancellationToken cancellationToken)
    {
        ThrowIfDisposed();
        var requestId = Interlocked.Increment(ref _nextRequestId).ToString(System.Globalization.CultureInfo.InvariantCulture);
        var waiter = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[requestId] = waiter;

        try
        {
            await SendAsync(new
            {
                jsonrpc = "2.0",
                id = requestId,
                method,
                @params = parameters,
            }, cancellationToken);

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _readerCancellation.Token);
            timeout.CancelAfter(DefaultRequestTimeout);
            var response = await waiter.Task.WaitAsync(timeout.Token);
            if (response.TryGetProperty("error", out var error) && error.ValueKind == JsonValueKind.Object)
            {
                var code = error.TryGetProperty("code", out var codeElement) && codeElement.TryGetInt32(out var parsedCode)
                    ? parsedCode
                    : (int?)null;
                var message = GetString(error, "message") ?? "Codex app-server 请求失败。";
                var data = error.TryGetProperty("data", out var dataElement)
                    ? dataElement.Clone()
                    : (JsonElement?)null;
                var rateLimit = RateLimitClassifier.Classify(code, message, data);
                throw new CodexProtocolException(
                    SafeLogger.Redact(message),
                    code,
                    rateLimit.IsRequestRateLimited,
                    rateLimit.RetryAfter);
            }

            return response.TryGetProperty("result", out var result)
                ? result.Clone()
                : throw new CodexProtocolException("Codex app-server 返回了空响应。");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested && !_readerCancellation.IsCancellationRequested)
        {
            throw new TimeoutException($"Codex 请求超时：{method}");
        }
        finally
        {
            _pending.TryRemove(requestId, out _);
        }
    }

    private async Task NotifyAsync(string method, object? parameters, CancellationToken cancellationToken)
    {
        await SendAsync(new
        {
            jsonrpc = "2.0",
            method,
            @params = parameters,
        }, cancellationToken);
    }

    private async Task SendAsync(object message, CancellationToken cancellationToken)
    {
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            ThrowIfDisposed();
            var json = JsonSerializer.Serialize(message, ProtocolJsonOptions);
            // The request is a small JSON line. Synchronous WriteLine/Flush avoids a
            // Windows redirected-pipe quirk where the async StreamWriter overload can
            // complete before the bytes reach cmd.exe's child process.
            _input.WriteLine(json);
            _input.Flush();
            await Task.CompletedTask;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    private async Task ReadLoopAsync()
    {
        try
        {
            while (!_readerCancellation.IsCancellationRequested)
            {
                // Do not use the cancellation-token overload here: on some Windows
                // redirected streams it can wait without registering the pending read.
                var line = await _output.ReadLineAsync();
                if (line is null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    if (root.TryGetProperty("id", out var idElement) && idElement.ValueKind != JsonValueKind.Null)
                    {
                        var id = idElement.ToString();
                        if (_pending.TryGetValue(id, out var waiter))
                            waiter.TrySetResult(root.Clone());
                        else if (root.TryGetProperty("method", out var serverMethod))
                            await RespondToServerRequestAsync(root, serverMethod.GetString());
                        continue;
                    }

                    if (root.TryGetProperty("method", out var methodElement))
                    {
                        await HandleNotificationAsync(methodElement.GetString(), root);
                    }
                }
                catch (JsonException ex)
                {
                    _logger.Warn($"忽略无法解析的 app-server 消息：{ex.Message}");
                }
            }
        }
        catch (OperationCanceledException) when (_readerCancellation.IsCancellationRequested)
        {
        }
        catch (Exception ex) when (_readerCancellation.IsCancellationRequested && (ex is IOException or ObjectDisposedException))
        {
        }
        catch (Exception ex)
        {
            _logger.Error("读取 Codex app-server 消息失败", ex);
            FailPending(ex);
        }
        finally
        {
            if (!_readerCancellation.IsCancellationRequested)
                FailPending(new CodexProtocolException("Codex app-server 进程已结束。"));
        }
    }

    private async Task HandleNotificationAsync(string? method, JsonElement root)
    {
        if (!string.Equals(method, "account/login/completed", StringComparison.Ordinal)) return;
        if (!root.TryGetProperty("params", out var parameters) || parameters.ValueKind != JsonValueKind.Object) return;

        var loginId = GetString(parameters, "loginId");
        if (string.IsNullOrWhiteSpace(loginId)) return;
        var completion = new LoginCompletion(
            loginId,
            parameters.TryGetProperty("success", out var success) && success.ValueKind == JsonValueKind.True,
            GetString(parameters, "error"));

        if (_loginWaiters.TryGetValue(loginId, out var waiter))
            waiter.TrySetResult(completion);
        else
            _earlyLoginCompletions[loginId] = completion;

        await Task.CompletedTask;
    }

    private async Task RespondToServerRequestAsync(JsonElement request, string? method)
    {
        // Account management never accepts approvals or tool calls. Replying with an error
        // keeps the app-server from waiting indefinitely if a future CLI starts sending one.
        if (!request.TryGetProperty("id", out var id)) return;
        await SendAsync(new
        {
            jsonrpc = "2.0",
            id = id.Clone(),
            error = new { code = -32601, message = $"Unsupported server request: {method ?? "unknown"}" },
        }, CancellationToken.None);
    }

    private async Task DrainStderrAsync()
    {
        try
        {
            while (!_readerCancellation.IsCancellationRequested)
            {
                var line = await _process.StandardError.ReadLineAsync();
                if (line is null) break;
                // Do not persist CLI stderr: future versions might include credential material.
            }
        }
        catch (OperationCanceledException) when (_readerCancellation.IsCancellationRequested)
        {
        }
        catch
        {
            // stderr is diagnostic only; stdout request handling is authoritative.
        }
    }

    private void FailPending(Exception exception)
    {
        foreach (var pending in _pending.Values)
            pending.TrySetException(exception);
        foreach (var waiter in _loginWaiters.Values)
            waiter.TrySetException(exception);
    }

    private void ThrowIfDisposed()
    {
        if (Volatile.Read(ref _disposed) != 0)
            throw new ObjectDisposedException(nameof(CodexAppServerClient));
    }

    private static string? GetString(JsonElement element, string name)
    {
        return element.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _readerCancellation.Cancel();
        FailPending(new ObjectDisposedException(nameof(CodexAppServerClient)));

        try { _input.Close(); } catch { }
        try
        {
            if (!_process.HasExited)
                _process.Kill(entireProcessTree: true);
        }
        catch { }

        try { await _readerTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        try { await _stderrTask.WaitAsync(TimeSpan.FromSeconds(3)); } catch { }
        _process.Dispose();
        _readerCancellation.Dispose();
        _writeGate.Dispose();
    }
}
