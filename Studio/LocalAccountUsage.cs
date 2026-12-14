using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiStudio.Relay;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.ProfileEditor;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed partial class LocalAccounts
{
    internal sealed record UsageWindow(string Label, double? UsedPercent, long? ResetsAt, string? Status = null, string? Model = null);
    internal sealed record ProviderUsage(UsageWindow[] Windows, long? LifetimeTokens, DateTimeOffset CheckedAt);
    private sealed record CodexModel(string Id, string Name);
    private sealed record CodexCatalog(CodexModel[] Models);

    private const int RecentRunLimit = 10;

    public async Task<object> UsageAsync(NpgsqlDataSource database, Guid node, CancellationToken ct)
    {
        var profiles = Read(_profilePath)["profiles"]!.AsArray().OfType<JsonObject>()
            .Where(profile => profile["id"] is not null && (string?)profile["harness"] is "codex" or "claude" or "copilot").ToArray();
        List<Dictionary<string, object?>> history;
        Dictionary<string, JsonElement> reported;
        await using (var conn = await database.OpenConnectionAsync(ct))
        {
            var machines = await ManyAsync(conn, null, """
                SELECT profiles FROM runners WHERE built_in AND owner_node=$1 AND revoked_at IS NULL
                  AND last_seen > now()-interval '2 minutes' ORDER BY last_seen DESC
                """, [node], ct);
            reported = machines.SelectMany(machine => machine.JsonValue("profiles").EnumerateArray())
                .Where(profile => profile.Property("usage").ValueKind == JsonValueKind.Object)
                .GroupBy(profile => profile.Property("id").Text("Account"))
                .ToDictionary(group => group.Key, group => group.First().Property("usage"));
            history = await ManyAsync(conn, null, """
                WITH recent AS (
                    SELECT r.id, COALESCE(r.account_profile_id,r.profile_id) AS profile_id, r.created_at,
                        count(*) OVER (PARTITION BY COALESCE(r.account_profile_id,r.profile_id)) AS run_count,
                        row_number() OVER (PARTITION BY COALESCE(r.account_profile_id,r.profile_id) ORDER BY r.created_at DESC,r.id DESC) AS position
                    FROM runs r JOIN runners relay ON relay.id=r.runner_id
                    WHERE relay.built_in AND relay.owner_node=$1 AND COALESCE(r.account_profile_id,r.profile_id)=ANY($2::text[])
                      AND r.created_at>=now()-interval '30 days' AND r.status NOT IN ('queued','running')
                )
                SELECT recent.profile_id,recent.created_at,recent.run_count,r.logs FROM recent JOIN runs r ON r.id=recent.id
                WHERE recent.position<=$3 ORDER BY recent.profile_id,recent.position
                """, [node, profiles.Select(profile => (string)profile["id"]!).ToArray(), RecentRunLimit], ct);
        }
        var byProfile = history.ToLookup(row => row.TextValue("profileId"));
        using var concurrency = new SemaphoreSlim(4);
        var accounts = await Task.WhenAll(profiles.Select(async profile =>
        {
            var id = (string)profile["id"]!;
            var harness = (string)profile["harness"]!;
            var runs = byProfile[id].ToArray();
            var local = ReadRunUsage(runs, harness);
            ProviderUsage? provider = null;
            if (harness is "codex" or "claude" && !HasCredentialOverride(profile))
            {
                await concurrency.WaitAsync(ct);
                try
                {
                    provider = harness == "codex" ? await ReadCodexUsageAsync(profile, ct) : await ReadClaudeUsageAsync(profile, ct);
                }
                finally { concurrency.Release(); }
            }
            var observed = harness == "claude" && reported.TryGetValue(id, out var usage)
                ? usage.Deserialize<ProviderUsage>(new JsonSerializerOptions(JsonSerializerDefaults.Web)) : null;
            var currentWindows = observed?.Windows.Where(window => window.ResetsAt is null ||
                window.ResetsAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds()).ToArray();
            return new
            {
                id, harness, account = (string?)profile["account"] ?? id,
                windows = provider?.Windows ?? (currentWindows is { Length: > 0 } ? currentWindows : local.Windows),
                source = provider is not null ? "live" : currentWindows is { Length: > 0 } ? "provider_report"
                    : local.Windows.Length > 0 ? "recent_run" : null,
                checkedAt = provider?.CheckedAt ?? (currentWindows is { Length: > 0 } ? observed?.CheckedAt : local.ObservedAt),
                lifetimeTokens = provider?.LifetimeTokens,
                runsLast30Days = runs.FirstOrDefault()?.GetValueOrDefault("runCount") ?? 0L,
                local.ReportedTokens, local.MeasuredRuns, inspectedRuns = runs.Length
            };
        }));
        return new { accounts };
    }

    private static (UsageWindow[] Windows, DateTimeOffset? ObservedAt, long? ReportedTokens, int MeasuredRuns)
        ReadRunUsage(Dictionary<string, object?>[] runs, string harness)
    {
        var windows = new Dictionary<string, UsageWindow>();
        DateTimeOffset? observed = null;
        long total = 0;
        var measured = 0;
        foreach (var run in runs)
        {
            long? runTokens = null;
            var thisRun = new Dictionary<string, UsageWindow>();
            using var lines = new StringReader(run.TextValue("logs") ?? "");
            while (lines.ReadLine() is { } line)
            {
                if (!line.StartsWith('{')) continue;
                try
                {
                    using var document = JsonDocument.Parse(line);
                    var root = document.RootElement;
                    var type = root.Property("type").Optional();
                    if (harness == "codex" && type == "turn.completed" || harness == "claude" && type == "result")
                    {
                        var usage = root.Property("usage");
                        var input = NonnegativeInteger(usage.Property("input_tokens"));
                        var output = NonnegativeInteger(usage.Property("output_tokens"));
                        if (input is not null && output is not null)
                            runTokens = input + output + (harness == "claude"
                                ? (NonnegativeInteger(usage.Property("cache_creation_input_tokens")) ?? 0)
                                  + (NonnegativeInteger(usage.Property("cache_read_input_tokens")) ?? 0) : 0);
                    }
                    if (harness == "claude" && type == "rate_limit_event")
                    {
                        var info = root.Property("rate_limit_info");
                        var key = info.Property("rateLimitType").Optional() ?? "limit";
                        var percent = Percentage(info.Property("utilization"), 100);
                        var reset = NonnegativeInteger(info.Property("resetsAt"));
                        var status = info.Property("status").Optional();
                        if (percent is not null || reset is not null || status is not null)
                            thisRun[key] = new UsageWindow(ClaudeWindowLabel(key), percent, reset, status);
                    }
                }
                catch (JsonException) { }
                catch (ApiError) { }
            }
            if (runTokens is long count) { total += count; measured++; }
            if (thisRun.Count > 0 && observed is null)
            {
                observed = run["createdAt"] is DateTime created ? new DateTimeOffset(created) : null;
                foreach (var (key, window) in thisRun)
                    if (window.ResetsAt is null || window.ResetsAt > DateTimeOffset.UtcNow.ToUnixTimeSeconds())
                        windows[key] = window;
            }
        }
        return (windows.Values.ToArray(), windows.Count == 0 ? null : observed, measured == 0 ? null : total, measured);
    }

    internal static string ClaudeWindowLabel(string key) => key switch
    {
        "five_hour" => "5-hour limit", "seven_day" => "7-day limit",
        "seven_day_sonnet" => "7-day Sonnet limit", "seven_day_opus" => "7-day Opus limit",
        "overage" => "Extra usage", _ => "Reported limit"
    };

    public async Task<object> ModelsAsync(string accountId, CancellationToken ct)
    {
        var profile = Read(_profilePath)["profiles"]!.AsArray().OfType<JsonObject>()
            .FirstOrDefault(row => (string?)row["id"] == accountId) ?? throw new ApiError(404, "Account not found.");
        var harness = (string?)profile["harness"];
        if (harness == "claude")
            return new { models = new[] { new CodexModel("sonnet", "Sonnet"), new("opus", "Opus"), new("haiku", "Haiku") } };
        if (harness != "codex" || HasCredentialOverride(profile)) return new { models = Array.Empty<CodexModel>() };
        return await QueryCodexAsync<CodexCatalog>(CodexInfo(profile), async request =>
        {
            var response = await request(2, "model/list", new { limit = 100 });
            var models = response.Property("data");
            if (models.ValueKind != JsonValueKind.Array) return null;
            return new CodexCatalog(models.EnumerateArray().Where(row => row.Property("hidden").ValueKind != JsonValueKind.True)
                .Select(row => new CodexModel(row.Property("model").Optional() ?? "", row.Property("displayName").Optional() ?? ""))
                .Where(model => RoutingProfile.IsModel(model.Id)).DistinctBy(model => model.Id).ToArray());
        }, ct) ?? new CodexCatalog([]);
    }

    private ProcessStartInfo CodexInfo(JsonObject profile)
    {
        var info = StartInfo("codex", (string?)profile["env"]?[DirectoryVariable("codex")], null, ["app-server", "--listen", "stdio://"]);
        if ((string?)profile["command"] is { Length: > 0 } command) info.FileName = command;
        return info;
    }

    private Task<ProviderUsage?> ReadCodexUsageAsync(JsonObject profile, CancellationToken ct) =>
        ReadCodexUsageAsync(CodexInfo(profile), includeLifetime: true, ct);

    internal static Task<ProviderUsage?> ReadCodexUsageAsync(ProviderProfile account, CancellationToken ct)
    {
        var info = new ProcessStartInfo(account.Command ?? "codex")
        {
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        foreach (var (key, value) in account.Environment) info.Environment[key] = value;
        foreach (var argument in new[] { "app-server", "--listen", "stdio://" }) info.ArgumentList.Add(argument);
        return ReadCodexUsageAsync(info, includeLifetime: false, ct);
    }

    private static Task<ProviderUsage?> ReadCodexUsageAsync(ProcessStartInfo info, bool includeLifetime, CancellationToken ct) =>
        QueryCodexAsync<ProviderUsage>(info, async request =>
        {
            var limits = await request(2, "account/rateLimits/read", null);
            var windows = new List<UsageWindow>();
            var byBucket = limits.Property("rateLimitsByLimitId");
            if (byBucket.ValueKind == JsonValueKind.Object && byBucket.EnumerateObject().Any())
            {
                foreach (var bucket in byBucket.EnumerateObject()) AddWindows(bucket.Value, bucket.Name == "codex" ? null
                    : bucket.Value.Property("limitName").Optional() ?? bucket.Name);
            }
            else AddWindows(limits.Property("rateLimits"), null);
            long? lifetime = null;
            if (includeLifetime) try
            {
                lifetime = NonnegativeInteger((await request(3, "account/usage/read", null)).Property("summary").Property("lifetimeTokens"));
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            return windows.Count == 0 && lifetime is null ? null : new ProviderUsage(windows.ToArray(), lifetime, DateTimeOffset.UtcNow);

            void AddWindows(JsonElement bucket, string? name)
            {
                foreach (var key in new[] { "primary", "secondary" })
                {
                    var window = bucket.Property(key);
                    var percent = Percentage(window.Property("usedPercent"), 1);
                    if (percent is null) continue;
                    var minutes = NonnegativeInteger(window.Property("windowDurationMins"));
                    var duration = minutes switch
                    {
                        null or 0 => "Usage limit",
                        var value when value % 1440 == 0 => $"{value / 1440}-day limit",
                        var value when value % 60 == 0 => $"{value / 60}-hour limit",
                        var value => $"{value}-minute limit"
                    };
                    windows.Add(new(name is null ? duration : $"{name} · {duration}", percent,
                        NonnegativeInteger(window.Property("resetsAt"))));
                }
            }
        }, ct);

    private static async Task<T?> QueryCodexAsync<T>(ProcessStartInfo info,
        Func<Func<int, string, object?, Task<JsonElement>>, Task<T?>> read, CancellationToken ct) where T : class
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        var token = timeout.Token;
        try
        {
            using var child = Process.Start(info);
            if (child is null) return null;
            using var stop = token.Register(() => GitWorkspace.StopProcess(child));
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            try
            {
                if ((await RequestAsync(1, "initialize", new { clientInfo = new { name = "ai_studio", version = "1" } }))
                    .ValueKind != JsonValueKind.Object) return null;
                await SendAsync(new { method = "initialized" });
                return await read(RequestAsync);

                async Task SendAsync(object message)
                {
                    await child.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), token);
                    await child.StandardInput.FlushAsync(token);
                }

                async Task<JsonElement> RequestAsync(int id, string method, object? parameters)
                {
                    if (parameters is null) await SendAsync(new { id, method });
                    else await SendAsync(new { id, method, @params = parameters });
                    while (await child.StandardOutput.ReadLineAsync(token) is { } line)
                    {
                        using var message = JsonDocument.Parse(line);
                        var number = message.RootElement.Property("id");
                        if (number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var received) && received == id)
                        {
                            var result = message.RootElement.Property("result");
                            return result.ValueKind == JsonValueKind.Undefined ? result : result.Clone();
                        }
                    }
                    return default;
                }
            }
            finally
            {
                GitWorkspace.StopProcess(child);
                try { await errors; }
                catch (Exception error) when (error is IOException or OperationCanceledException) { }
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is OperationCanceledException or IOException or JsonException or ApiError or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }

    private static long? NonnegativeInteger(JsonElement value) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out var number) && number >= 0 ? number : null;

    private static double? Percentage(JsonElement value, int scale) =>
        value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number) && number >= 0
            ? number * scale : null;
}
