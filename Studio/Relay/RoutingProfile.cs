using System.Text.Json;
using System.Text.RegularExpressions;
using static AiStudio.Input;

namespace AiStudio.Relay;

internal sealed record RoutingEntry(string AccountId, string Model, string? Effort, int ReservePercent);
internal sealed record RoutingProfile(string Id, string Name, string Security, string? DefaultEffort, RoutingEntry[] Entries)
{
    internal static bool IsId(string value) => Regex.IsMatch(value, @"\A[a-zA-Z0-9_-]{1,64}\z");
    internal static bool IsModel(string value) => Regex.IsMatch(value, @"\A[a-zA-Z0-9][a-zA-Z0-9_.:/-]{0,119}(?:\[1m\])?\z");
    internal static string? Effort(JsonElement value) => value.Optional() is { Length: > 0 }
        ? value.Choice("Reasoning effort", "minimal", "low", "medium", "high", "xhigh", "max") : null;

    internal static bool SupportsEffort(string harness, string? effort) => effort is null || harness switch
    {
        "codex" => effort is "minimal" or "low" or "medium" or "high" or "xhigh",
        "claude" or "copilot" => effort is "low" or "medium" or "high" or "xhigh" or "max",
        _ => false
    };

    internal static RoutingProfile Read(JsonElement body, string id, IReadOnlyDictionary<string, string> accounts)
    {
        Require(IsId(id), 400, "Choose a valid runner profile ID.");
        var name = body.Property("name").Text("Profile name", 100);
        var security = body.Property("security").Choice("Execution permissions", "account-default", "restricted", "workspace", "full-access");
        var defaultEffort = Effort(body.Property("defaultEffort"));
        var entries = body.Property("entries");
        Require(entries.ValueKind == JsonValueKind.Array && entries.GetArrayLength() is > 0 and <= 30,
            400, "Add between one and 30 account and model choices.");
        var rows = entries.EnumerateArray().Select(entry =>
        {
            var account = entry.Property("accountId").Text("Account", 64);
            Require(accounts.TryGetValue(account, out var harness) && harness is "codex" or "claude" or "copilot",
                400, "Choose a configured account on this runner.");
            var model = entry.Property("model").Text("Model", 120);
            Require(IsModel(model), 400, "Provide a valid provider model name.");
            var effort = Effort(entry.Property("effort"));
            Require(SupportsEffort(harness!, effort ?? defaultEffort), 400, $"Choose a reasoning effort supported by {harness}.");
            Require(harness != "copilot" || security == "account-default", 400, "Copilot routing uses account-default permissions.");
            var reserve = entry.Property("reservePercent");
            Require(reserve.ValueKind == JsonValueKind.Number && reserve.TryGetInt32(out _) && reserve.GetInt32() is >= 0 and <= 100,
                400, "Reserve must be a whole percentage from 0 to 100.");
            return new RoutingEntry(account, model, effort, reserve.GetInt32());
        }).ToArray();
        Require(rows.DistinctBy(row => (row.AccountId, row.Model)).Count() == rows.Length,
            400, "Each account and model pair can appear once.");
        Require(rows.GroupBy(row => row.AccountId).All(group => group.Select(row => row.ReservePercent).Distinct().Count() == 1),
            400, "Use the same reserve for all models on an account.");
        return new(id, name, security, defaultEffort, rows);
    }
}
