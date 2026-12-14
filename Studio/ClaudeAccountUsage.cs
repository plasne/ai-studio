using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.Text.Json;
using AiStudio.Relay;
using static AiStudio.Input;
using static AiStudio.ProfileEditor;

namespace AiStudio;

internal sealed partial class LocalAccounts
{
    private static readonly ConcurrentDictionary<(string Command, string Config, string Credentials), ClaudeUsageCache> ClaudeUsage = new();
    private static readonly string[] ClaudeUsageArguments =
    [
        "--print", "--input-format", "stream-json", "--output-format", "stream-json", "--verbose",
        "--no-session-persistence", "--strict-mcp-config", "--restricted", "--tools", "",
        "--setting-sources", "user", "--settings", """{"disableAllHooks":true,"disableClaudeAiConnectors":true}"""
    ];
    private sealed class ClaudeUsageCache
    {
        public readonly SemaphoreSlim Gate = new(1);
        public DateTimeOffset ExpiresAt;
        public ProviderUsage? Usage;
    }

    private Task<ProviderUsage?> ReadClaudeUsageAsync(System.Text.Json.Nodes.JsonObject profile, CancellationToken ct)
    {
        var env = profile["env"];
        var info = StartInfo("claude", (string?)env?[DirectoryVariable("claude")],
            (string?)env?[ClaudeCredentialsDirectory], ClaudeUsageArguments);
        if ((string?)profile["command"] is { Length: > 0 } command) info.FileName = command;
        return ReadClaudeUsageAsync(info, ct);
    }

    internal static Task<ProviderUsage?> ReadClaudeUsageAsync(ProviderProfile account, CancellationToken ct)
    {
        if (CredentialVariables.Any(account.Environment.ContainsKey)) return Task.FromResult<ProviderUsage?>(null);
        var info = new ProcessStartInfo(account.Command ?? "claude")
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
        };
        info.Environment.Clear();
        foreach (var (key, value) in account.Environment) info.Environment[key] = value;
        foreach (var argument in ClaudeUsageArguments) info.ArgumentList.Add(argument);
        return ReadClaudeUsageAsync(info, ct);
    }

    private static async Task<ProviderUsage?> ReadClaudeUsageAsync(ProcessStartInfo info, CancellationToken ct)
    {
        var config = info.Environment.TryGetValue("CLAUDE_CONFIG_DIR", out var directory) ? directory : null;
        var credentials = info.Environment.TryGetValue(ClaudeCredentialsDirectory, out var storage) ? storage : null;
        var cache = ClaudeUsage.GetOrAdd((info.FileName, config ?? "", credentials ?? ""), _ => new ClaudeUsageCache());
        await cache.Gate.WaitAsync(ct);
        try
        {
            if (cache.ExpiresAt > DateTimeOffset.UtcNow) return cache.Usage;
            cache.Usage = await ProbeClaudeUsageAsync(info, ct);
            cache.ExpiresAt = DateTimeOffset.UtcNow.AddSeconds(cache.Usage is null ? 20 : 60);
            return cache.Usage;
        }
        finally { cache.Gate.Release(); }
    }

    private static async Task<ProviderUsage?> ProbeClaudeUsageAsync(ProcessStartInfo info, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        var token = timeout.Token;
        DirectoryInfo? workspace = null;
        try
        {
            // Claude Agent SDK's structured usage exchange. Send control messages only, without a user prompt.
            workspace = Directory.CreateTempSubdirectory("studio-claude-usage-");
            info.WorkingDirectory = workspace.FullName;
            info.Environment["ENABLE_CLAUDEAI_MCP_SERVERS"] = "false";
            info.Environment["CLAUDE_CODE_AUTO_CONNECT_IDE"] = "0";
            info.Environment["CLAUDE_CODE_IDE_SKIP_AUTO_INSTALL"] = "1";
            using var child = Process.Start(info);
            if (child is null) return null;
            using var stop = token.Register(() => GitWorkspace.StopProcess(child));
            var errors = child.StandardError.BaseStream.CopyToAsync(Stream.Null, token);
            try
            {
                var initialization = await RequestAsync("initialize", new { subtype = "initialize" });
                if (initialization.ValueKind != JsonValueKind.Object) return null;
                var snapshot = await RequestAsync("get_usage", new { subtype = "get_usage", skip_behaviors = true });
                var limits = snapshot.Property("rate_limits");
                if (snapshot.Property("rate_limits_available").ValueKind != JsonValueKind.True ||
                    limits.ValueKind != JsonValueKind.Object) return null;
                var windows = new List<UsageWindow>();
                Add("5-hour limit", limits.Property("five_hour"));
                Add("7-day limit", limits.Property("seven_day"));
                Add("7-day Sonnet limit", limits.Property("seven_day_sonnet"), "Sonnet");
                Add("7-day Opus limit", limits.Property("seven_day_opus"), "Opus");
                var scoped = limits.Property("model_scoped");
                if (scoped.ValueKind == JsonValueKind.Array)
                    foreach (var item in scoped.EnumerateArray().Take(10))
                        if (item.Property("display_name").Optional() is { Length: > 0 and <= 80 } model &&
                            !windows.Any(window => string.Equals(window.Model, model, StringComparison.OrdinalIgnoreCase)))
                            Add($"7-day {model} limit", item, model);
                return windows.Count == 0 ? null : new ProviderUsage(windows.ToArray(), null, DateTimeOffset.UtcNow);

                void Add(string label, JsonElement window, string? model = null)
                {
                    var used = Percentage(window.Property("utilization"), 1);
                    var precise = Percentage(window.Property("utilization_precise"), 1) ?? used;
                    if (precise is null) return;
                    long? reset = DateTimeOffset.TryParse(window.Property("resets_at").Optional(), CultureInfo.InvariantCulture,
                        DateTimeStyles.AssumeUniversal, out var time) ? time.ToUnixTimeSeconds() : null;
                    windows.Add(new(label, precise, reset, used >= 100 ? "rejected" : null, model));
                }

                async Task<JsonElement> RequestAsync(string id, object request)
                {
                    var message = JsonSerializer.Serialize(new { type = "control_request", request_id = id, request });
                    await child.StandardInput.WriteLineAsync(message.AsMemory(), token);
                    await child.StandardInput.FlushAsync(token);
                    while (await child.StandardOutput.ReadLineAsync(token) is { } line)
                    {
                        using var document = JsonDocument.Parse(line);
                        var root = document.RootElement;
                        var response = root.Property("response");
                        if (root.Property("type").Optional() == "control_response" && response.Property("request_id").Optional() == id)
                            return response.Property("subtype").Optional() == "success" ? response.Property("response").Clone() : default;
                    }
                    return default;
                }
            }
            finally
            {
                GitWorkspace.StopProcess(child);
                try { await errors; } catch (Exception error) when (error is IOException or OperationCanceledException) { }
            }
        }
        catch (Exception error) when (!ct.IsCancellationRequested &&
            error is OperationCanceledException or IOException or JsonException or ApiError or System.ComponentModel.Win32Exception)
        {
            return null;
        }
        finally
        {
            try { workspace?.Delete(recursive: true); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { }
        }
    }
}
