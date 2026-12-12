using System.Text.Json;
using Npgsql;
using static AiStudio.ActivityEngine;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class ActivityIntegrations
{
    private static Subject Evidence(string title, string reference, object data, object? checks = null) =>
        new(title.Length > 240 ? title[..240] : title, reference,
            JsonSerializer.SerializeToElement(data, Wire), JsonSerializer.SerializeToElement(checks ?? new { }, Wire));

    public static async Task<Guid?> AgentTeamAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, object? agent, CancellationToken ct) =>
        agent is Guid id
            ? (await OneAsync(conn, tx, "SELECT team_id FROM agents WHERE id=$1 AND company_id=$2", [id, company], ct))?.GetValueOrDefault("teamId") as Guid?
            : null;

    public static async Task TrackRunAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> work, Guid run, Guid runner, object? worker, CancellationToken ct)
    {
        if (await FindBoundAsync(conn, tx, Run, run, ct) is not null) return;
        var company = work.GuidValue("companyId");
        var team = await AgentTeamAsync(conn, tx, company, worker ?? work["agentId"], ct);
        await CreateAsync(conn, tx, company, team, Run,
            Evidence(work.TextValue("title") ?? "Work run", $"run:{run:D}",
                new { runId = run, workId = work["id"], runnerId = runner, repository = work["repository"] }), Run, run, ct);
    }

    public static async Task TrackRunReviewAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> work, Guid run, object? worker, string result, object? checkpoint, CancellationToken ct)
    {
        if (await FindBoundAsync(conn, tx, RunReview, run, ct) is not null) return;
        var company = work.GuidValue("companyId");
        var team = await AgentTeamAsync(conn, tx, company, worker ?? work["agentId"], ct);
        JsonElement checkpointData = checkpoint is JsonElement saved ? saved : default;
        await CreateAsync(conn, tx, company, team, RunReview,
            Evidence($"Review {work.TextValue("title")}", $"run:{run:D}", new
            {
                runId = run, workId = work["id"], repository = work["repository"],
                result = result.Length > 4000 ? result[..4000] : result,
                resultDigest = Digest(result),
                checkpointDigest = checkpointData.ValueKind == JsonValueKind.Object ? Digest(checkpointData.GetRawText()) : null,
                baseCommit = checkpointData.Property("baseCommit").Optional(),
                companyCommit = checkpointData.Property("companyBaseCommit").Optional()
            }, new { completed = true }), RunReview, run, ct);
    }

    public static async Task<Guid> TrackPolicyAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> proposal, Guid? team, CancellationToken ct)
    {
        var id = proposal.GuidValue("id");
        var bound = await FindBoundAsync(conn, tx, PolicyChange, id, ct);
        if (bound is not null) return bound.GuidValue("id");
        var replacement = proposal.TextValue("proposedBody")!;
        var activity = await CreateAsync(conn, tx, proposal.GuidValue("companyId"), team, PolicyChange,
            Evidence($"Policy change: {proposal.TextValue("title")}", $"policy-proposal:{id:D}", new
            {
                proposalId = id, contextId = proposal["contextId"], reason = proposal["reason"],
                replacement = replacement.Length > 6000 ? replacement[..6000] : replacement,
                changeDigest = Digest(replacement), baseDigest = proposal["baseDigest"]
            }), PolicyChange, id, ct);
        return activity.GuidValue("id");
    }

    public static async Task<object?> RequestApprovalAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid company, Guid agent, Guid sourceRun, JsonElement body, CancellationToken ct)
    {
        var team = await Organization.TeamForActionAsync(conn, tx, company, agent, body, ct);
        // A run can request a new approval for its assignment, with an existing configured workflow.
        Require(team is not null, 409, "Assign this worker to a team before requesting approval.");
        var kind = Kind(body.Property("kind"), generic: true);
        var template = await OneAsync(conn, tx, """
            SELECT id,steps FROM activity_workflows WHERE company_id=$1 AND kind=$2 AND active AND (team_id=$3 OR team_id IS NULL)
            ORDER BY (team_id IS NULL) LIMIT 1
            """, [company, kind, team], ct);
        Require(ParseSteps(template).Any(step => step.Type == "approval"), 409, "No approval workflow is configured for this activity type and team.");
        var subject = ReadSubject(body);
        var evidence = JsonSerializer.SerializeToElement(new { sourceRunId = sourceRun, requestedByAgent = agent, details = subject.Evidence }, Wire);
        return await CreateAsync(conn, tx, company, team, kind,
            subject with { Evidence = evidence, Checks = JsonSerializer.SerializeToElement(new { }) }, "generic", null, ct);
    }
}
