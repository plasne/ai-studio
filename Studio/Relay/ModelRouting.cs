using System.Collections.Concurrent;
using System.Text;
using System.Text.Json;
using static AiStudio.Input;

namespace AiStudio.Relay;

internal static class ModelRouting
{
    private static readonly ConcurrentDictionary<(string AccountScope, string Window), Quota> Observed = new();
    private sealed record Quota(double? Remaining, long ResetsAt, string? Status, DateTimeOffset ObservedAt)
    {
        public bool Rejected => Status == "rejected";
    }

    private static string Scope(ProviderProfile account) => account.Id + "\n" +
        account.Environment.GetValueOrDefault(account.Harness == "codex" ? "CODEX_HOME" : "CLAUDE_CONFIG_DIR");

    internal static LocalAccounts.ProviderUsage? ObservedClaudeUsage(ProviderProfile account)
    {
        var scope = Scope(account);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var readings = Observed.Where(row => row.Key.AccountScope == scope && row.Value.ResetsAt > now)
            .OrderBy(row => row.Key.Window).ToArray();
        if (readings.Length == 0) return null;
        return new(readings.Select(row => new LocalAccounts.UsageWindow(LocalAccounts.ClaudeWindowLabel(row.Key.Window),
            100 - row.Value.Remaining, row.Value.ResetsAt, row.Value.Status)).ToArray(),
            null, readings.Max(row => row.Value.ObservedAt));
    }

    internal static void RestoreClaudeUsage(ProviderProfile account, LocalAccounts.ProviderUsage usage)
    {
        var scope = Scope(account);
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var window in usage.Windows)
        {
            if (window.ResetsAt is not long reset || reset <= now) continue;
            var key = window.Label switch
            {
                "5-hour limit" => "five_hour",
                "7-day limit" => "seven_day",
                "7-day Sonnet limit" => "seven_day_sonnet",
                "7-day Opus limit" => "seven_day_opus",
                _ => "limit"
            };
            var restored = new Quota(100 - window.UsedPercent, reset, window.Status, usage.CheckedAt);
            Observed.AddOrUpdate((scope, key), restored,
                (_, current) => current.ObservedAt >= restored.ObservedAt ? current : restored);
        }
    }

    internal static string[] Arguments(ProviderProfile profile)
    {
        var arguments = new List<string>();
        if (profile.Model is { } model) arguments.AddRange(["--model", model]);
        if (profile.ReasoningEffort is { } effort)
        {
            if (profile.Harness == "codex") arguments.AddRange(["-c", $"model_reasoning_effort={Harness.TomlString(effort)}"]);
            if (profile.Harness is "claude" or "copilot") arguments.AddRange(["--effort", effort]);
        }
        return arguments.ToArray();
    }

    internal static bool IsRunnable(JsonElement profile) => profile.Property("harness").Optional() is "routing" or "demo";

    internal static bool SupportsConversation(JsonElement profile) => profile.Property("harness").Optional() switch
    {
        "routing" => profile.Property("supportsConversation").ValueKind == JsonValueKind.True,
        "demo" => true,
        _ => false
    };

    internal static string ConversationReplyMode(RelayConfig config, RoutingProfile route)
    {
        var modes = route.Entries.Select(entry => ConversationHarness.ReplyMode(config.Profiles[entry.AccountId])).ToArray();
        if (modes.Contains("incremental")) return "incremental";
        return modes.Contains("final_only") ? "final_only" : "unsupported";
    }

    internal static async Task<HarnessOutcome> ExecuteAsync(RelayConfig config, string profileId, JsonElement? preference,
        bool conversation, Func<ProviderProfile, Action<string>?, Task<HarnessOutcome>> execute, CancellationToken ct, bool requiresImages = false)
    {
        if (!config.RoutingProfiles.TryGetValue(profileId, out var route))
        {
            if (config.Profiles.TryGetValue(profileId, out var demo) && demo.Harness == "demo")
                return await execute(demo, null);
            throw new InvalidOperationException("Choose a profile configured on the runner.");
        }

        var replyMode = conversation ? ConversationReplyMode(config, route) : null;
        var saved = preference ?? default;
        var model = saved.Property("model").Optional();
        var effort = saved.Property("effort").Optional();
        var liveUsage = new Dictionary<string, LocalAccounts.ProviderUsage?>();
        var limitedAccounts = new HashSet<string>();
        var reasons = new List<string>();
        foreach (var entry in route.Entries.OrderByDescending(choice => model is not null && choice.Model == model)
            .ThenByDescending(choice => effort is not null && (model is null || choice.Model == model)
                && RoutingProfile.SupportsEffort(config.Profiles[choice.AccountId].Harness, effort)))
        {
            ct.ThrowIfCancellationRequested();
            var account = config.Profiles[entry.AccountId];
            if (conversation && (replyMode == "unsupported" || ConversationHarness.ReplyMode(account) != replyMode)) continue;
            if (requiresImages && !account.NativeChatImages) continue;
            if (limitedAccounts.Contains(account.Id)) continue;
            var scope = Scope(account);
            var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            var quota = Observed.Where(kv => kv.Key.AccountScope == scope && kv.Value.ResetsAt > now).Select(kv => kv.Value).ToArray();
            if (!liveUsage.TryGetValue(account.Id, out var usage))
            {
                usage = account.Harness switch
                {
                    "codex" => await LocalAccounts.ReadCodexUsageAsync(account, ct),
                    "claude" when entry.ReservePercent > 0 => await LocalAccounts.ReadClaudeUsageAsync(account, ct),
                    _ => null
                };
                liveUsage.Add(account.Id, usage);
            }
            var relevant = usage?.Windows.Where(window => (window.ResetsAt is null || window.ResetsAt > now) &&
                (window.Model is null || entry.Model.Contains(window.Model, StringComparison.OrdinalIgnoreCase))).ToArray();
            var remaining = relevant is null ? quota.Select(window => window.Remaining).Min() :
                relevant.Select(window => window.UsedPercent is double used ? 100 - Math.Ceiling(used) : (double?)null).Min();
            if (quota.Any(window => window.Rejected) || relevant?.Any(window => window.Status == "rejected") == true ||
                remaining <= entry.ReservePercent || remaining is null && entry.ReservePercent > 0)
            {
                reasons.Add($"{account.Account}: {(remaining is null ? "remaining capacity unavailable" : "at or below its reserve")}");
                continue;
            }

            var selectedEffort = (model is null || entry.Model == model) && RoutingProfile.SupportsEffort(account.Harness, effort)
                ? effort : null;
            var routed = account with
            {
                Model = entry.Model, ReasoningEffort = selectedEffort ?? entry.Effort ?? route.DefaultEffort,
                Security = route.Security,
                SandboxMode = account.Harness == "codex" ? route.Security switch
                {
                    "restricted" => "read-only",
                    "workspace" => ProviderProfile.WorkspaceSandbox,
                    "full-access" => ProviderProfile.FullAccess,
                    _ => account.SandboxMode
                } : null
            };
            var observation = new AttemptObservation(scope, account.Harness);
            var result = await execute(routed, observation.Append);
            observation.Complete();
            // Replay only a provider rejection received before the model produced output or invoked a tool.
            if (result.Status == "succeeded" || result.Status == "canceled" ||
                !(result.ChatAccountRejected || observation.BlockedBeforeWork)) return result;
            reasons.Add($"{account.Account}: {(result.ChatAccountRejected ? "sign-in rejected" : "provider limit reached")}");
            limitedAccounts.Add(account.Id);
        }
        var detail = reasons.Count == 0 ? "No compatible models are configured for this work."
            : string.Join(", ", reasons.Distinct());
        return new HarnessOutcome("failed", Error: $"No eligible model in {route.Name}. {detail}");
    }

    private sealed class AttemptObservation(string accountScope, string harness)
    {
        private const int MaxLine = 1_000_000;
        private readonly StringBuilder line = new();
        private bool activity;
        private bool blocked;
        private bool oversize;
        public bool BlockedBeforeWork => blocked && !activity;

        public void Append(string content)
        {
            foreach (var character in content)
            {
                if (character == '\n')
                {
                    Complete();
                    continue;
                }
                if (!oversize) line.Append(character);
                if (line.Length >= MaxLine)
                {
                    oversize = true;
                    activity = true;
                    line.Clear();
                }
            }
        }

        public void Complete()
        {
            var raw = line.ToString();
            line.Clear();
            var skip = oversize;
            oversize = false;
            if (skip || string.IsNullOrWhiteSpace(raw)) return;
            try
            {
                using var document = JsonDocument.Parse(raw);
                var item = document.RootElement;
                var type = item.Property("type").Optional();
                if (harness == "claude" && type == "rate_limit_event")
                {
                    var quota = item.Property("rate_limit_info");
                    var key = quota.Property("rateLimitType").Optional() ?? "default";
                    if (key == "overage") return;
                    var status = quota.Property("status").Optional();
                    var rejected = status == "rejected";
                    var fraction = quota.Property("utilization");
                    var remaining = fraction.ValueKind == JsonValueKind.Number && fraction.TryGetDouble(out var used)
                        && used is >= 0 and <= 1 ? 100 - 100 * used : (double?)null;
                    var reset = quota.Property("resetsAt");
                    var until = reset.ValueKind == JsonValueKind.Number && reset.TryGetInt64(out var value) ? value
                        : DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds();
                    Observed[(accountScope, key)] = new(remaining, until, status, DateTimeOffset.UtcNow);
                    blocked |= rejected;
                    return;
                }
                if (harness == "codex" && type is "error" or "turn.failed")
                {
                    var error = type == "error" ? item : item.Property("error");
                    var code = error.Property("codex_error_info");
                    if (code.ValueKind == JsonValueKind.Undefined) code = error.Property("codexErrorInfo");
                    if (code.ValueKind == JsonValueKind.String && code.GetString() is "usageLimitExceeded" or "usage_limit_exceeded" or "tooManyRequests")
                    {
                        blocked = true;
                        Observed[(accountScope, "rejected")] = new(0, DateTimeOffset.UtcNow.AddMinutes(1).ToUnixTimeSeconds(), "rejected", DateTimeOffset.UtcNow);
                    }
                    return;
                }
                if (harness == "claude")
                {
                    if (type == "result" && item.Property("is_error").ValueKind == JsonValueKind.True) return;
                    if (blocked && type == "assistant" && item.Property("is_api_error_message").ValueKind == JsonValueKind.True &&
                        item.Property("error").Optional() == "rate_limit") return;
                }
                activity |= type is not ("thread.started" or "turn.started" or "system");
            }
            catch (Exception error) when (error is JsonException or ApiError)
            {
                activity = true;
            }
        }
    }
}
