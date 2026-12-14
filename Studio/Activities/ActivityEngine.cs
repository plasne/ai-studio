using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static partial class ActivityEngine
{
    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly JsonElement Empty = JsonSerializer.SerializeToElement(new { });
    internal const string Run = "run";
    internal const string RunReview = "run-review";
    internal const string PullRequestReview = "pull-request-review";
    internal const string PullRequestUpdate = "pull-request-update";
    internal const string PolicyChange = "policy-change";

    [GeneratedRegex(@"^[a-z][a-z0-9-]{0,59}$", RegexOptions.CultureInvariant)]
    private static partial Regex Identifier();

    internal sealed record Step(string Id, string Type, string Label, string? Key = null, Guid? RoleId = null);
    internal sealed record Subject(string Title, string? Reference, JsonElement Evidence, JsonElement Checks);

    internal static string Kind(JsonElement input, bool generic = false)
    {
        var value = input.Text("Activity type", 60);
        Require(Identifier().IsMatch(value), 400, "Use lowercase words and hyphens for the activity type.");
        Require(!generic || value is not (Run or RunReview or PolicyChange or PullRequestUpdate or PullRequestReview), 400, "That activity type is created by its built-in integration.");
        return value;
    }

    internal static Subject ReadSubject(JsonElement body, Dictionary<string, object?>? current = null)
    {
        var title = body.Property("title");
        var reference = body.Property("reference");
        var evidence = body.Property("evidence");
        var checks = body.Property("checks");
        if (evidence.ValueKind == JsonValueKind.Undefined) evidence = current?.JsonValue("evidence") ?? Empty;
        Require(evidence.ValueKind is JsonValueKind.Object or JsonValueKind.String && evidence.GetRawText().Length <= 32000,
            400, "Evidence must be text or a JSON object up to 32000 characters.");
        if (checks.ValueKind == JsonValueKind.Undefined) checks = current?.JsonValue("checks") ?? Empty;
        Require(checks.ValueKind == JsonValueKind.Object && checks.EnumerateObject().Take(33).Count() <= 32 &&
            checks.EnumerateObject().All(p => Identifier().IsMatch(p.Name) && p.Value.ValueKind is JsonValueKind.True or JsonValueKind.False),
            400, "Checks must be named true/false values.");
        var label = title.ValueKind == JsonValueKind.Undefined && current is not null ? current.TextValue("title")! : title.Text("Title", 240);
        var subject = reference.ValueKind == JsonValueKind.Undefined && current is not null
            ? current.TextValue("reference") : reference.Text("Reference", 1000, false);
        return new(label, string.IsNullOrEmpty(subject) ? null : subject, evidence, checks);
    }

    internal static async Task<Dictionary<string, object?>> CreateAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid company, Guid? team, string kind, Subject subject, string sourceType, Guid? sourceId, CancellationToken ct)
    {
        var workflow = kind is Run or PullRequestUpdate or PullRequestReview ? null : await OneAsync(conn, tx, """
            SELECT id,steps FROM activity_workflows WHERE company_id=$1 AND kind=$2 AND active AND
                (team_id=$3 OR team_id IS NULL)
            ORDER BY (team_id IS NULL) LIMIT 1
            """, [company, kind, team], ct);
        var steps = ParseSteps(workflow);
        var state = Advance(steps, subject.Checks, 0);
        var activity = (await OneAsync(conn, tx, """
            INSERT INTO activities(company_id,team_id,kind,title,source_type,source_id,workflow_id,reference,evidence,checks,step_index,status)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10,$11,$12) RETURNING *
            """, [company, team, kind, subject.Title, sourceType, sourceId, workflow?.GetValueOrDefault("id"),
                subject.Reference, subject.Evidence, subject.Checks, state.Index, state.Status], ct))!;
        await EventAsync(conn, tx, activity, "requested", new { subject.Reference }, ct);
        await ReadyEventAsync(conn, tx, activity, ct);
        return activity;
    }

    internal static async Task<Dictionary<string, object?>?> FindBoundAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        string sourceType, Guid sourceId, CancellationToken ct) =>
        await OneAsync(conn, tx, "SELECT * FROM activities WHERE source_type=$1 AND source_id=$2 FOR UPDATE", [sourceType, sourceId], ct);

    internal static async Task EnsureReadyAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sourceType, Guid sourceId, CancellationToken ct)
    {
        var activity = await FindBoundAsync(conn, tx, sourceType, sourceId, ct);
        Require(activity is null || activity.TextValue("status") == "ready", 409,
            "This activity still needs its configured checks or approvals. Review it under Activities.");
    }

    internal static async Task SetBoundStateAsync(NpgsqlConnection conn, NpgsqlTransaction tx, string sourceType, Guid sourceId,
        string status, object evidence, CancellationToken ct)
    {
        var activity = await FindBoundAsync(conn, tx, sourceType, sourceId, ct);
        if (activity is not null) await StateAsync(conn, tx, activity, status, evidence, ct);
    }

    internal static async Task<Dictionary<string, object?>> StateAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> activity, string status, object evidence, CancellationToken ct)
    {
        var updated = (await OneAsync(conn, tx, """
            UPDATE activities SET status=$2,started_at=CASE WHEN $2='running' THEN now() ELSE started_at END,
              finished_at=CASE WHEN $2 IN ('succeeded','failed','canceled','rejected') THEN now() ELSE NULL END
            WHERE id=$1 RETURNING *
            """, [activity["id"], status], ct))!;
        await EventAsync(conn, tx, updated, status == "running" ? "started" : status, evidence, ct);
        if (status is "succeeded" or "failed" or "canceled")
            await EventAsync(conn, tx, updated, "completed", new { outcome = status, details = evidence }, ct);
        return updated;
    }

    internal static async Task EventAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> activity, string type, object evidence, CancellationToken ct) =>
        await ExecuteAsync(conn, tx, """
            INSERT INTO activity_events(company_id,activity_id,revision,event_type,evidence)
            VALUES ($1,$2,$3,$4,$5)
            """, [activity["companyId"], activity["id"], activity["revision"], type, JsonSerializer.SerializeToElement(evidence, Wire)], ct);

    internal static Task ReadyEventAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> activity, CancellationToken ct) => activity.TextValue("status") switch
        {
            "awaiting_approval" => EventAsync(conn, tx, activity, "approval_requested", new { index = activity["stepIndex"] }, ct),
            "ready" => EventAsync(conn, tx, activity, "ready", new { }, ct),
            _ => Task.CompletedTask
        };

    internal static (int Index, string Status) Advance(Step[] steps, JsonElement checks, int index)
    {
        while (index < steps.Length)
        {
            var step = steps[index];
            if (step.Type == "approval") return (index, "awaiting_approval");
            if (step.Key is null || checks.Property(step.Key).ValueKind != JsonValueKind.True) return (index, "pending");
            index++;
        }
        return (index, "ready");
    }

    internal static Step[] ParseSteps(Dictionary<string, object?>? workflow) => workflow?.JsonValue("steps") is
        { ValueKind: JsonValueKind.Array } json ? json.Deserialize<Step[]>(Wire) ?? [] : [];

    internal static async Task<Dictionary<string, object?>?> WorkflowAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Dictionary<string, object?> activity, CancellationToken ct) => activity.GetValueOrDefault("workflowId") is Guid id
        ? await OneAsync(conn, tx, "SELECT * FROM activity_workflows WHERE id=$1", [id], ct) : null;

    internal static async Task ValidateTeamAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid company, Guid? team, CancellationToken ct)
    {
        if (team is not null)
            Require(await OneAsync(conn, tx, "SELECT id FROM teams WHERE company_id=$1 AND id=$2", [company, team], ct) is not null,
                400, "Choose a team in this company.");
    }

    internal static async Task ValidateRoleAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid company, Guid? team, Guid role, CancellationToken ct)
    {
        if (team is Guid teamId)
            await Organization.AssignmentAsync(conn, tx, company, JsonSerializer.SerializeToElement(new { teamId, roleId = role }), null, true, ct);
        else
            Require(await OneAsync(conn, tx, "SELECT id FROM roles WHERE company_id=$1 AND id=$2 AND department_id IS NULL",
                [company, role], ct) is not null, 400, "A company-wide approval requires a company-wide role.");
    }
}
