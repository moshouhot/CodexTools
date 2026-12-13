using System.Net;
using System.Text.Json;
using CodexAccountManager.Models;
using CodexAccountManager.Services;
using CodexAccountManager.ViewModels;

internal static class QuotaEstimateTests
{
    private static void Check(bool ok, string message)
    {
        if (!ok) throw new InvalidOperationException("Quota estimate: " + message);
    }

    private sealed class RatesHandler : HttpMessageHandler
    {
        public int Count;
        public string Response = "{}";
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Check(request.Method == HttpMethod.Get && request.RequestUri?.Host == "raw.githubusercontent.com" &&
                request.RequestUri.Query == "" && request.Headers.Authorization == null && request.Content == null,
                "only the public price list should be requested");
            Count++;
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Response) });
        }
    }

    public static async Task RunAsync()
    {
        var root = Directory.CreateTempSubdirectory("codex-quota-");
        try
        {
            var paths = new AppPaths(Path.Combine(root.FullName, "data"), Path.Combine(root.FullName, "profile"));
            paths.EnsureDirectories();
            var handler = new RatesHandler();
            using var http = new HttpClient(handler);
            var now = DateTimeOffset.UtcNow;
            var end = now.AddDays(4).ToUnixTimeSeconds();
            var reset = now.AddHours(2).ToUnixTimeSeconds();
            AccountRecord Account(string id, string plan, long week)
            {
                var account = new AccountRecord(id + "@example.com", Path.Combine(paths.AccountsDirectory, id + ".json"));
                File.WriteAllText(account.AuthFilePath, JsonSerializer.Serialize(new
                    { email = account.Email, plan_type = plan, tokens = new { account_id = "org", user_id = id } }));
                account.Cache = new AccountCache { RateLimits = new() { RateLimits = new()
                {
                    LimitId = "codex", PlanType = plan,
                    Primary = new() { WindowDurationMins = 300, UsedPercent = 20, ResetsAt = reset },
                    Secondary = new() { WindowDurationMins = 10080, UsedPercent = 95, ResetsAt = week }
                } } };
                return account;
            }
            var a = Account("a", "team", end);
            var b = Account("b", "team", end + 500);
            var c = Account("c", "plus", end + 800);
            AccountRecord[] accounts = [a, b, c];
            var sessions = Directory.CreateDirectory(Path.Combine(paths.CodexHome, "sessions"));
            var file = Path.Combine(sessions.FullName, "rollout-1.jsonl");
            string Event(int step, int used, int weekly, long week) => JsonSerializer.Serialize(new
            {
                timestamp = now.AddMinutes(step - 10), type = "event_msg", payload = new
                {
                    type = "token_count",
                    info = new
                    {
                        total_token_usage = new { total_tokens = step * 120000 },
                        last_token_usage = new { input_tokens = 100000, cached_input_tokens = 50000,
                            output_tokens = 20000, reasoning_output_tokens = 10000, total_tokens = 120000 },
                        last_usage_includes_reasoning = true
                    },
                    rate_limits = new { limit_id = "codex", plan_type = "team",
                        primary = new { used_percent = used, window_minutes = 300, resets_at = reset },
                        secondary = new { used_percent = weekly, window_minutes = 10080, resets_at = week } }
                }
            }) + "\n";
            static string Tier(string tier) => JsonSerializer.Serialize(new
            {
                type = "event_msg", payload = new { type = "thread_settings_applied",
                    thread_settings = new { model = "gpt-test-new", service_tier = tier } }
            }) + "\n";
            File.WriteAllText(file, """
                {"type":"session_meta","payload":{"creator_account_id":"org","creator_user_id":"a"}}
                {"type":"turn_context","payload":{"model":"gpt-test-new"}}
                {"type":"response_item","payload":{"text":"do-not-retain"}}
                """ + "\n" + Event(1, 10, 10, end) + Tier("priority") +
                Event(2, 20, 12, end + 1) + Event(2, 20, 12, end + 1));
            var service = new QuotaEstimateService(paths, http);
            var results = await service.RefreshAsync(accounts, now, default);
            Check(handler.Count == 1 && results[a].Short == null && results[a].Note != null, "unknown model");
            var history = await JsonStore.ReadAsync<CalibrationHistory>(Path.Combine(paths.DataRoot, "quota-estimates.json"));
            Check(history!.Files.Values.Single().Points.Last().Tier == "priority", "retain raw Fast history");
            handler.Response = """
                {"gpt-test-new":{"litellm_provider":"openai","input_cost_per_token":0.000004,
                "cache_read_input_token_cost":0.000002,"output_cost_per_token":0.00001}}
                """;
            results = await service.RefreshAsync(accounts, now.AddMinutes(31), default);
            Check(handler.Count == 2 && results[a].Short?.Full == 5 && results[a].Week == null,
                "newly listed model should automatically reprice old observations");
            Check(results[b].Short is { Peer: true, Full: 5 } && results[c].Short == null, "same-plan reference");
            var next = Tier("default") + Event(3, 30, 15, end);
            File.AppendAllText(file, next[..^1]);
            results = await service.RefreshAsync(accounts, now.AddMinutes(32), default);
            Check(results[a].Week == null, "incomplete final record should not advance the committed cursor");
            File.AppendAllText(file, "\n" + Event(4, 50, 20, end + 500) + Event(5, 70, 40, end + 500));
            results = await new QuotaEstimateService(paths, http).RefreshAsync(accounts, now.AddHours(1), default);
            Check(handler.Count == 2 && results[a].Short is { Samples: 1, Full: 5 } && results[a].Week?.Full == 20 &&
                results[b].Short is { Peer: true, Full: 5 } && results[b].Week is { Peer: true, Full: 20 },
                "mixed Fast and Standard history must use Standard prices after restart for both accounts");
            var vm = new QuotaEstimateViewModel();
            vm.Update(a, results[a]);
            Check(vm.ShortText == "$5.0/5h" && vm.WeekText == "$20.0/1w" &&
                vm.Details.Contains("满额 $5.00　剩余 $1.00"), "weekly cap");
            Check(!File.ReadAllText(Path.Combine(paths.DataRoot, "quota-estimates.json")).Contains("do-not-retain"), "privacy");
            handler.Response = "{broken";
            results = await new QuotaEstimateService(paths, http).RefreshAsync(accounts, now.AddDays(2), default);
            Check(handler.Count == 3 && results[a].Week?.Full == 20, "invalid update must keep last good rates");
            var t3 = Directory.CreateDirectory(Path.Combine(paths.UserProfile, ".t3", "userdata"));
            File.WriteAllText(Path.Combine(t3.FullName, "usage-model-rates.json"), JsonSerializer.Serialize(new
            {
                fetchedAtMs = now.AddDays(3).ToUnixTimeMilliseconds(),
                document = new { future = new { litellm_provider = "openai", input_cost_per_token = 1e-6,
                    cache_read_input_token_cost = 5e-8, output_cost_per_token = 1e-5, input_cost_per_token_priority = 2e-6,
                    cache_read_input_token_cost_priority = 1e-7, output_cost_per_token_priority = 2e-5 } }
            }));
            var rates = new ModelPricingService(paths, http);
            await rates.UpdateAsync(now.AddDays(3), default);
            var sample = new UsagePoint(0, "team", 0, 0, 0, 0, "future", "priority", 100000, 50000, 0, 10000, 110000);
            Check(handler.Count == 3, "reuse T3 price cache");
            foreach (var tier in new[] { "standard", "default", "", "priority", "fast" })
            {
                var point = sample with { Tier = tier };
                Check(rates.Cost(point, out var cachedBuiltin) == .1525m && !cachedBuiltin,
                    $"T3 Standard price for tier '{tier}' even when priority prices are available");
                Check(rates.Cost(point with { Model = "gpt-6.3-astra" }, out var builtin) == .82m && builtin,
                    $"offline Standard price for tier '{tier}'");
            }
            var series = new QuotaEstimateService.Series();
            var at = now.ToUnixTimeMilliseconds();
            series.Add(at, reset, 50, 1, 300);
            series.Add(at, reset, 60, 1, 300);
            series.Add(at, reset + 1000, 0, 100, 300);
            series.Add(at, reset + 1000, 20, 4, 300);
            Check(series.Result() is { Samples: 2 } value && Math.Abs(value.Full - 16.66667m) < .0001m,
                "reset baseline and weighted calibration");
            var gaps = new QuotaEstimateService.Series();
            gaps.Add(at, reset, 20, 1, 300);
            gaps.Add(at, reset, 40, null, 300);
            gaps.Add(at, reset, 60, 1, 300);
            gaps.Add(at, reset, 10, 1, 300);
            gaps.Add(at, reset, 14, 1, 300);
            Check(gaps.Result() == null, "unpriced gap, rollback and small changes must not create a sample");
            Console.WriteLine("Quota estimates and automatic pricing passed.");
        }
        finally { root.Delete(true); }
    }
}
