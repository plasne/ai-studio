using System.Text.Json;
using AiStudio.Relay;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class ModelPreferenceTool
{
    internal sealed record Choice(string Model, string Harness, string AccountId, string Account, string? Effort, int ReservePercent);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static Choice[]? ReadChoices(JsonElement profile)
    {
        if (profile.Property("harness").Optional() != "routing") return null;
        var choices = profile.Property("choices");
        Require(choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() is > 0 and <= 30,
            400, "Provide between one and 30 routing choices.");
        return choices.EnumerateArray().Select(choice =>
        {
            var model = choice.Property("model").Text("Model", 120);
            Require(RoutingProfile.IsModel(model), 400, "Provide a valid provider model name.");
            var harness = choice.Property("harness").Choice("Harness", "codex", "claude", "copilot");
            var reserve = choice.Property("reservePercent");
            Require(reserve.ValueKind == JsonValueKind.Number && reserve.TryGetInt32(out _) && reserve.GetInt32() is >= 0 and <= 100,
                400, "Reserve must be a whole percentage from 0 to 100.");
            return new Choice(model, harness, choice.Property("accountId").Text("Account ID", 64),
                choice.Property("account").Text("Account", 140), RoutingProfile.Effort(choice.Property("effort")), reserve.GetInt32());
        }).ToArray();
    }

    internal static string Key(Guid runner, string profile) => $"{runner:D}/{profile}";

    internal static async Task<object> ExecuteAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid agent, Guid runner,
        string profileId, string action, JsonElement body, CancellationToken ct, bool conversation = false)
    {
        var machine = await OneAsync(conn, tx, "SELECT profiles FROM runners WHERE id=$1 AND revoked_at IS NULL", [runner], ct)
            ?? throw new ApiError(409, "This runner is unavailable.");
        var profile = machine.JsonValue("profiles").EnumerateArray().FirstOrDefault(p => p.Property("id").Optional() == profileId);
        var choices = (ReadChoices(profile) ?? []).Where(choice => !conversation || ConversationHarness.Supports(choice.Harness)).ToArray();
        var key = Key(runner, profileId);
        if (action == "model_options")
        {
            var current = await OneAsync(conn, tx, "SELECT model_preferences FROM agents WHERE id=$1", [agent], ct);
            var preference = current?.JsonValue("modelPreferences").Property(key) ?? default;
            var efforts = new[] { "minimal", "low", "medium", "high", "xhigh", "max" };
            return new
            {
                profileId, defaultEffort = profile.Property("defaultEffort").Optional(), canSelect = choices.Length > 0,
                preference = preference.ValueKind == JsonValueKind.Undefined ? (JsonElement?)null : preference,
                choices = choices.Select(choice => new
                {
                    choice.Model, choice.Harness, choice.Account, choice.ReservePercent,
                    defaultEffort = choice.Effort ?? profile.Property("defaultEffort").Optional(),
                    reasoningEfforts = efforts.Where(effort => RoutingProfile.SupportsEffort(choice.Harness, effort))
                })
            };
        }
        Require(choices.Length > 0, 409, "Choose a routing profile on this runner to select models.");
        var model = body.Property("model").Optional();
        var requestedEffort = RoutingProfile.Effort(body.Property("effort"));
        var reset = body.Property("reset").ValueKind == JsonValueKind.True;
        Require(reset ? model is null && requestedEffort is null : model is not null || requestedEffort is not null,
            400, "Select a model or effort, or reset the preference.");
        Require(reset || choices.Any(choice => (model is null || choice.Model == model)
            && RoutingProfile.SupportsEffort(choice.Harness, requestedEffort)), 400,
            "Choose an allowed model and reasoning effort from model_options.");
        if (reset)
            await Sql.ExecuteAsync(conn, tx, "UPDATE agents SET model_preferences=model_preferences-$2::text WHERE id=$1", [agent, key], ct);
        else
            await Sql.ExecuteAsync(conn, tx, """
                UPDATE agents SET model_preferences=jsonb_set(model_preferences,ARRAY[$2::text],$3::jsonb)
                WHERE id=$1
                """, [agent, key, JsonSerializer.SerializeToElement(new { model, effort = requestedEffort }, Json)], ct);
        return new { model, effort = requestedEffort, reset, applies = "next invocation on this runner and profile" };
    }
}
