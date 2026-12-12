using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed class BusinessContext(ICompanyContextProvider provider, NpgsqlDataSource database)
{
    public async Task<object> RecordMemoryAsync(Guid company, Guid agent, Guid run, JsonElement body, CancellationToken ct)
    {
        Guid team;
        await using (var conn = await database.OpenConnectionAsync(ct))
        {
            team = await Organization.TeamForActionAsync(conn, null, company, agent, body, ct)
                ?? throw new ApiError(409, "Assign this agent to a team before it records shared memory.");
        }
        var id = body.Property("memoryId").OptionalId("Memory");
        var expected = body.Property("revision").Text("Current memory revision", 64, false);
        if (id is Guid memory)
        {
            var previous = await provider.GetAsync(new ContextScope(company, agent, false), memory, ct);
            Require(previous?.Kind == "memory" && previous.ScopeTeamId == team, 404, "Choose a memory belonging to your assigned team.");
            if (previous!.Revision is not null)
                Require(expected == previous.Revision, 409, "Read the current memory revision before updating it.");
        }
        var entry = new ContextEdit(null, "memory", body.Property("title").Text("Title", 180),
            body.Property("content").Text("Memory", 30000), body.Property("source").Text("Evidence source", 800, false) is { Length: > 0 } source
                ? source : $"AI Studio run {run:D}", ScopeTeamId: team, ExpectedRevision: expected.Length == 0 ? null : expected);
        // The worker capability controls scope. The local provider retains the same authorized write boundary for all edits.
        return await provider.SaveAsync(new ContextScope(company, agent, true), id, entry, ct);
    }

    public async Task<object?> ProposePolicyAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid company, Guid agent, Guid run, string? revision, JsonElement body, CancellationToken ct)
    {
        var id = Id(body.Property("policyId").Optional(), "Policy");
        var entry = await provider.GetAsync(new ContextScope(company, agent, false, revision), id, ct);
        Require(entry?.Kind == "policy", 404, "Choose an existing policy visible to your assignment.");
        var proposal = body.Property("replacement").Text("Proposed policy", 30000);
        Require(proposal != entry!.Body.Trim(), 400, "Describe an actual change to the policy.");
        var saved = (await OneAsync(conn, tx, """
            INSERT INTO context_policy_proposals(company_id,context_id,run_id,agent_id,title,proposed_body,reason,base_digest)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8)
            ON CONFLICT(run_id,context_id,md5(proposed_body)) DO UPDATE SET reason=context_policy_proposals.reason
            RETURNING *
            """, [company, id, run, agent, entry.Title, proposal,
            body.Property("reason").Text("Reason and supporting evidence", 4000), EntryDigest(entry)], ct))!;
        saved["activityId"] = await ActivityIntegrations.TrackPolicyAsync(conn, tx, saved, entry.ScopeTeamId, ct);
        return saved;
    }

    public static bool Matches(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is
        ["api", "companies", _, "context-proposals"] or ["api", "companies", _, "context-proposals", _];

    public async Task<object?> RouteAsync(Cluster cluster, string path, string method, JsonElement body, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var company = Id(parts[2]);
        await using var conn = await database.OpenConnectionAsync(ct);
        await Organization.RequireCompanyAsync(conn, company, ct);
        if (method == "GET" && parts.Length == 4)
            return await ManyAsync(conn, null, """
                SELECT p.*,a.name AS agent_name,activity.id AS activity_id,activity.status AS activity_status
                FROM context_policy_proposals p JOIN agents a ON a.id=p.agent_id
                LEFT JOIN activities activity ON activity.source_type='policy-change' AND activity.source_id=p.id
                WHERE p.company_id=$1 ORDER BY (p.status='pending') DESC,p.created_at DESC LIMIT 50
                """, [company], ct);
        Require(method == "POST" && parts.Length == 5, 405, "Use GET or POST.");
        var proposalId = Id(parts[4]);
        var decision = body.Property("decision").Choice("Decision", "apply", "dismiss");
        return await cluster.WriteAsync(async () =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            var proposal = await OneAsync(conn, tx, "SELECT * FROM context_policy_proposals WHERE id=$1 AND company_id=$2 FOR UPDATE",
                [proposalId, company], ct) ?? throw new ApiError(404, "Policy proposal not found.");
            Require(proposal.TextValue("status") == "pending", 409, "That proposal has already been decided.");
            if (decision == "apply")
            {
                await ActivityEngine.EnsureReadyAsync(conn, tx, ActivityEngine.PolicyChange, proposalId, ct);
                var scope = new ContextScope(company, null, true);
                var entry = await provider.GetAsync(scope, proposal.GuidValue("contextId"), ct);
                Require(entry?.Kind == "policy", 409, "The original policy is unavailable.");
                var replacement = proposal.TextValue("proposedBody")!;
                if (entry!.Body != replacement)
                {
                    Require(EntryDigest(entry) == proposal.TextValue("baseDigest"), 409,
                        "The original policy changed. Review the current text and ask for a revised proposal.");
                    await provider.SaveAsync(scope, entry.Id, new ContextEdit(entry.ScopeAgentId, entry.Kind, entry.Title,
                        replacement, entry.SourceRef, entry.ScopeDepartmentId, entry.ScopeTeamId, entry.ScopeRoleId, entry.Revision), ct);
                }
            }
            var result = await OneAsync(conn, tx, "UPDATE context_policy_proposals SET status=$2,decided_at=now() WHERE id=$1 RETURNING *",
                [proposalId, decision == "apply" ? "applied" : "dismissed"], ct);
            await ActivityEngine.SetBoundStateAsync(conn, tx, ActivityEngine.PolicyChange, proposalId,
                decision == "apply" ? "succeeded" : "canceled", new { decision }, ct);
            await tx.CommitAsync(ct);
            return result;
        });
    }

    private static string EntryDigest(ContextEntry entry) => Digest(JsonSerializer.Serialize(new
    {
        entry.Id, entry.Title, entry.Body, entry.Kind, entry.ScopeAgentId, entry.ScopeDepartmentId,
        entry.ScopeTeamId, entry.ScopeRoleId, entry.SourceRef
    }));
}
