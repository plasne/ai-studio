using System.Text.Json;
using AiStudio.Relay;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

public sealed class RelayApi(NpgsqlDataSource database, ICompanyContextProvider contextProvider)
{
    private readonly BusinessContext _businessContext = new(contextProvider, database);
    public async Task<Dictionary<string, object?>> RunnerAsync(string token, CancellationToken ct)
    {
        Require(!string.IsNullOrEmpty(token), 401, "Runner token is required.");
        await using var conn = await database.OpenConnectionAsync(ct);
        return await OneAsync(conn, null, "SELECT * FROM runners WHERE token_hash=$1 AND revoked_at IS NULL", [Digest(token)], ct)
            ?? throw new ApiError(401, "Runner token is invalid.");
    }

    public async Task<object?> RouteAsync(string path, string token, JsonElement body, CancellationToken ct)
    {
        var runner = await RunnerAsync(token, ct);
        await using var conn = await database.OpenConnectionAsync(ct);
        if (path == "/api/relay/heartbeat")
        {
            var profiles = body.Property("profiles");
            var repositories = body.Property("repositories");
            Require(profiles.ValueKind == JsonValueKind.Array && profiles.GetArrayLength() <= 100 &&
                repositories.ValueKind == JsonValueKind.Array && repositories.GetArrayLength() <= 200, 400,
                "Send up to 100 profiles and 200 repository aliases.");
            var entries = profiles.EnumerateArray().Select(profile => new
            {
                id = profile.Property("id").Text("Profile", 100),
                harness = profile.Property("harness").Text("Harness", 100),
                nativeChatImages = profile.Property("harness").Optional() == "codex" &&
                    profile.Property("nativeChatImages").ValueKind == JsonValueKind.True,
                chatReplyMode = profile.Property("chatReplyMode").Optional() switch
                {
                    "incremental" or "final_only" or "unsupported" => profile.Property("chatReplyMode").GetString(),
                    _ => "unknown",
                },
                account = (profile.Property("account").Optional() is null ? profile.Property("id") : profile.Property("account")).Text("Account", 140),
            }).ToArray();
            Require(entries.DistinctBy(profile => profile.id).Count() == entries.Length, 400, "Profile IDs must be unique.");
            var aliases = repositories.EnumerateArray().Select(alias => alias.Text("Repository alias", 120)).ToArray();
            await ExecuteAsync(conn, null, """
                UPDATE runners SET profiles=$2,repositories=$3,last_seen=now() WHERE id=$1 AND revoked_at IS NULL
                """, [runner["id"], JsonSerializer.SerializeToElement(entries), JsonSerializer.SerializeToElement(aliases)], ct);
            return new { ok = true, claimLanes = true };
        }

        await using var tx = await conn.BeginTransactionAsync(ct);
        object? result;
        if (path == "/api/relay/claim")
        {
            result = await ClaimAsync(conn, tx, runner, body.Property("lane").Optional(), ct);
        }
        else
        {
            var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts is ["api", "relay", "conversations", var turnId, var turnAction])
                result = await ConversationApi.UpdateAsync(conn, tx, runner.GuidValue("id"), Id(turnId), turnAction, body, ct);
            else if (parts is ["api", "relay", "runs", var runId, var runAction])
            {
                var run = await ActiveRunAsync(conn, tx, Id(runId), Id(body.Property("leaseToken").Optional(), "Lease token"), runner.GuidValue("id"), ct);
                result = await RunActionAsync(conn, tx, run, runAction, body, ct);
            }
            else throw new ApiError(404, "Runner endpoint not found.");
        }
        await tx.CommitAsync(ct);
        return result;
    }

    public async Task<object?> ToolAsync(string path, string token, JsonElement body, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts is ["api", "run-tools", "conversation", var turn, var conversationTool])
        {
            Require(token.Length > 0, 401, "Conversation credential is required.");
            await using var session = await database.OpenConnectionAsync(ct);
            await using var transaction = await session.BeginTransactionAsync(ct);
            var response = await ConversationJobs.ToolAsync(session, transaction, Id(turn), Id(token, "Conversation credential"),
                conversationTool, body, ct);
            await transaction.CommitAsync(ct);
            return response;
        }
        if (parts is not ["api", "run-tools", var id, var action]) throw new ApiError(404, "Run tool not found.");
        Require(token.Length > 0, 401, "Run credential is required.");
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var run = await ActiveRunAsync(conn, tx, Id(id), Id(token, "Run credential"), null, ct);
        var result = await MessageActionAsync(conn, tx, run, action, body, ct);
        await tx.CommitAsync(action == "subagents" ? CancellationToken.None : ct);
        return result;
    }

    private async Task<object> ClaimAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Dictionary<string, object?> runner, string? lane, CancellationToken ct)
    {
        Require(lane is null or "work" or "chat", 400, "Unknown runner lane.");
        var profiles = runner.JsonValue("profiles").EnumerateArray().Select(p => p.Property("id").Text("Profile")).ToArray();
        var aliases = runner.JsonValue("repositories").EnumerateArray().Select(p => p.Text("Repository")).ToArray();
        var next = lane == "chat" ? null : await OneAsync(conn, tx, """
            SELECT r.id FROM runs r JOIN work w ON w.id=r.work_id
            WHERE r.runner_id=$1 AND r.status='queued' AND r.profile_id=ANY($2::text[])
              AND (w.repository IS NULL OR w.repository=ANY($3::text[]))
            ORDER BY r.created_at LIMIT 1 FOR UPDATE OF r SKIP LOCKED
            """, [runner["id"], profiles, aliases], ct);
        if (next is null)
        {
            if (lane == "work") return new { run = (object?)null, conversation = (object?)null };
            var conversationProfiles = runner.JsonValue("profiles").EnumerateArray()
                .Where(p => ConversationHarness.Supports(p.Property("harness").Optional()))
                .Select(p => p.Property("id").Text("Profile")).ToArray();
            var conversation = await ConversationApi.ClaimAsync(conn, tx, runner.GuidValue("id"), conversationProfiles, contextProvider, ct);
            return new { run = (object?)null, conversation };
        }
        var run = (await OneAsync(conn, tx, """
            UPDATE runs SET status='running',lease_token=gen_random_uuid(),lease_until=now()+interval '45 seconds'
            WHERE id=$1 RETURNING id,work_id,profile_id,lease_token,checkpoint,worker_agent_id,company_repo_alias,company_repo_revision,parent_brief
            """, [next["id"]], ct))!;
        var work = (await OneAsync(conn, tx, "UPDATE work SET status='running' WHERE id=$1 RETURNING *", [run["workId"]], ct))!;
        var agentId = (run.GetValueOrDefault("workerAgentId") ?? work["agentId"]) as Guid?;
        await ActivityIntegrations.TrackRunAsync(conn, tx, work, run.GuidValue("id"), runner.GuidValue("id"), agentId, ct);
        await ActivityEngine.SetBoundStateAsync(conn, tx, ActivityEngine.Run, run.GuidValue("id"), "running",
            new { runnerId = runner["id"], profileId = run["profileId"] }, ct);
        run["work"] = work;
        if (work.TextValue("repository") is string workAlias)
        {
            var repository = await OneAsync(conn, tx, """
                SELECT sparse_paths FROM company_work_repositories WHERE company_id=$1 AND alias=$2
                """, [work.GuidValue("companyId"), workAlias], ct);
            run["sparsePaths"] = repository?.GetValueOrDefault("sparsePaths");
        }
        if (run.TextValue("companyRepoAlias") is string alias)
            run["companyRepository"] = new { alias, revision = run.TextValue("companyRepoRevision"),
                skillDirectories = agentId is Guid owner ? await Organization.SkillDirectoriesAsync(conn, tx, owner, ct) : [] };
        var assignment = agentId is Guid id ? await Organization.DescribeAgentAsync(conn, tx, id, ct) : null;
        run["agent"] = assignment;
        if (assignment is not null)
            run["instructions"] = await contextProvider.InstructionsAsync(
                new(work.GuidValue("companyId"), agentId, false, run.TextValue("companyRepoRevision")),
                Organization.DepartmentOrder(assignment), ct);
        run["messages"] = await UnreadAsync(conn, tx, work.GuidValue("companyId"), agentId, ct);
        return new { run };
    }

    private static async Task<Dictionary<string, object?>> ActiveRunAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid lease, Guid? runner, CancellationToken ct) =>
        await OneAsync(conn, tx, """
            SELECT * FROM runs WHERE id=$1 AND lease_token=$2 AND ($3::uuid IS NULL OR runner_id=$3)
            AND status='running' AND lease_until>now() FOR UPDATE
            """, [id, lease, runner], ct) ?? throw new ApiError(409, "The run lease is no longer valid.");

    private async Task<object?> RunActionAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Dictionary<string, object?> run, string action, JsonElement body, CancellationToken ct)
    {
        var id = run.GuidValue("id");
        if (action == "renew")
        {
            await ExecuteAsync(conn, tx, "UPDATE runs SET lease_until=now()+interval '45 seconds' WHERE id=$1", [id], ct);
            return new { cancelRequested = run["cancelRequested"] is true };
        }
        if (action == "log")
        {
            var log = body.Property("text").Optional();
            Require(log is not null && log.Length <= 250000, 400, "Send up to 250000 log characters.");
            await ExecuteAsync(conn, tx, "UPDATE runs SET logs=right(logs || $2,150000) WHERE id=$1", [id, log!.Replace("\0", "")], ct);
            return new { ok = true };
        }
        if (action == "checkpoint")
        {
            var checkpoint = ReadCheckpoint(body);
            Require(checkpoint is not null, 400, "Checkpoint is required.");
            await ExecuteAsync(conn, tx, "UPDATE runs SET checkpoint=$2 WHERE id=$1", [id, checkpoint], ct);
            return new { ok = true };
        }
        if (action == "finish")
        {
            var requested = body.Property("status").Choice("Status", "succeeded", "failed", "canceled");
            var status = run["cancelRequested"] is true ? "canceled" : requested;
            var work = await StudioApi.WorkAsync(conn, tx, run.GuidValue("workId"), false, ct);
            var acknowledged = body.Property("acknowledgedIds");
            if (status == "succeeded" && acknowledged.ValueKind != JsonValueKind.Undefined &&
                (run["workerAgentId"] ?? work["agentId"]) is Guid agentId)
                await AcknowledgeAsync(conn, tx, work.GuidValue("companyId"), agentId, acknowledged, ct);
            var result = body.Property("result").Text("Result", 300000, false);
            var error = body.Property("error").Text("Error", 20000, false);
            var checkpoint = ReadCheckpoint(body);
            await ExecuteAsync(conn, tx, """
                UPDATE runs SET status=$2,result=$3,error=$4,checkpoint=COALESCE($5::jsonb,checkpoint),lease_token=NULL,lease_until=NULL WHERE id=$1
                """, [id, status, result, error, checkpoint], ct);
            await ActivityEngine.SetBoundStateAsync(conn, tx, ActivityEngine.Run, id, status,
                new { error = error.Length <= 1500 ? error : error[..1500], resultDigest = Digest(result) }, ct);
            if (status == "succeeded")
                await ActivityIntegrations.TrackRunReviewAsync(conn, tx, work, id, run["workerAgentId"], result,
                    checkpoint is { } finalCheckpoint ? finalCheckpoint : run["checkpoint"], ct);
            await ExecuteAsync(conn, tx, "UPDATE work SET status=$2 WHERE id=$1",
                [work["id"], status == "succeeded" ? "review" : status == "failed" ? "blocked" : "canceled"], ct);
            return new { ok = true };
        }
        if (action is "inbox" or "ack" or "messages") return await MessageActionAsync(conn, tx, run, action, body, ct);
        throw new ApiError(404, "Runner endpoint not found.");
    }

    private static JsonElement? ReadCheckpoint(JsonElement body)
    {
        var checkpoint = body.Property("checkpoint");
        if (checkpoint.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        Require(checkpoint.ValueKind == JsonValueKind.Object, 400, "Checkpoint must be an object.");
        checkpoint.Property("handoff").Text("Handoff", 300000, false);
        _ = checkpoint.Property("patch").Optional();
        return checkpoint;
    }

    private async Task<object?> MessageActionAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Dictionary<string, object?> run, string action, JsonElement body, CancellationToken ct)
    {
        var work = await StudioApi.WorkAsync(conn, tx, run.GuidValue("workId"), false, ct);
        var company = work.GuidValue("companyId");
        var agent = (run["workerAgentId"] ?? work["agentId"]) as Guid?;
        if (action == "inbox") return new { messages = await UnreadAsync(conn, tx, company, agent, ct) };
        Require(agent.HasValue, 409, "Assign an agent before using its company tools.");
        if (action is "chat_directory" or "chat_list" or "chat_read" or "chat_start" or "chat_send")
        {
            if (action is "chat_start" or "chat_send") Require(run["cancelRequested"] is false, 409, "The run is being canceled.");
            return await ChatApi.AgentToolAsync(conn, tx, company, agent!.Value, action, body, ct);
        }
        if (action is "context_index" or "context_search" or "context_get")
        {
            var scope = new ContextScope(company, agent, false, run.TextValue("companyRepoRevision"));
            if (action == "context_get")
                return await contextProvider.GetAsync(scope, Id(body.Property("id").Optional(), "Context entry"), ct)
                    ?? throw new ApiError(404, "Context entry is outside your scope or no longer exists.");
            var query = body.Property("query").Text("Query", 500, false);
            var entries = await contextProvider.SearchAsync(scope, query, ct, limit: action == "context_index" ? 5000 : 50);
            if (action == "context_index")
            {
                var assignment = await Organization.DescribeAgentAsync(conn, tx, agent!.Value, ct);
                return new
                {
                    assignment,
                    repository = run.TextValue("companyRepoAlias"),
                    revision = scope.Revision,
                    workRepository = work.TextValue("repository"),
                    workRepositories = await contextProvider.WorkRepositoriesAsync(scope, ct),
                    requiredPolicies = (await contextProvider.RequiredPoliciesAsync(scope, ct)).Select(entry => new
                    {
                        entry.Id, entry.Title, entry.ScopeAgentId, entry.ScopeDepartmentId, entry.ScopeTeamId,
                        entry.ScopeRoleId, entry.GitPath, entry.SourceRef, entry.Revision
                    }),
                    pageLimit = 50,
                    entries = entries.Where(entry => entry.Kind != "policy").Take(50).Select(entry => new
                    {
                        entry.Id, entry.Title, entry.Kind, entry.ScopeAgentId, entry.ScopeDepartmentId,
                        entry.ScopeTeamId, entry.ScopeRoleId, entry.GitPath, entry.SourceRef, entry.Revision
                    })
                };
            }
            return new { entries = entries.Take(15).Select(entry => new { entry.Id, entry.Title, entry.Kind, entry.ScopeAgentId, entry.ScopeDepartmentId, entry.ScopeTeamId, entry.ScopeRoleId, entry.Revision,
                entry.GitPath, entry.SourceRef, entry.UpdatedAt, excerpt = entry.Body[..Math.Min(entry.Body.Length, 350)] }) };
        }
        if (action == "ack")
        {
            await AcknowledgeAsync(conn, tx, company, agent!.Value, body.Property("ids"), ct);
            return new { ok = true };
        }
        Require(run["cancelRequested"] is false, 409, "The run is being canceled.");
        if (action == "request_approval")
            return await ActivityIntegrations.RequestApprovalAsync(conn, tx, company, agent!.Value, run.GuidValue("id"), body, ct);
        if (action == "record_memory")
            return await _businessContext.RecordMemoryAsync(company, agent!.Value, run.GuidValue("id"), body, ct);
        if (action == "propose_policy_change")
            return await _businessContext.ProposePolicyAsync(conn, tx, company, agent!.Value, run.GuidValue("id"),
                run.TextValue("companyRepoRevision"), body, ct);
        if (action == "messages") return await StudioApi.SendMessageAsync(conn, tx, company, "agent", agent.ToString()!, body, ct: ct);
        if (action == "directory") return new { agents = await ManyAsync(conn, tx,
            "SELECT id,name,role,parent_id,execution_worker FROM agents WHERE company_id=$1 ORDER BY created_at", [company], ct) };
        if (action == "subagents") return await StudioApi.AddConfiguredAgentAsync(conn, tx, company, body, agent, ct);
        if (action == "delegate")
        {
            var fields = body.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal);
            fields["parentId"] = work.GuidValue("id");
            if (!fields.ContainsKey("repository")) fields["repository"] = work["repository"];
            return await StudioApi.AddWorkAsync(conn, tx, company, JsonSerializer.SerializeToElement(fields), ct: ct);
        }
        if (action == "schedule") return await StudioApi.ScheduleAsync(conn, tx, work.GuidValue("id"), run.GuidValue("runnerId"),
            run.TextValue("profileId")!, body.Property("intervalMinutes"), ct);
        throw new ApiError(404, "Run tool not found.");
    }

    private static Task<List<Dictionary<string, object?>>> UnreadAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, Guid? agent, CancellationToken ct) =>
        agent is null ? Task.FromResult(new List<Dictionary<string, object?>>()) : ManyAsync(conn, tx, """
            SELECT id,body,from_type,from_id,created_at FROM messages
            WHERE company_id=$1 AND to_type='agent' AND to_id=$2 AND delivered_at IS NULL ORDER BY created_at LIMIT 100
            """, [company, agent.ToString()], ct);

    private static async Task AcknowledgeAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, Guid agent, JsonElement ids, CancellationToken ct)
    {
        Require(ids.ValueKind == JsonValueKind.Array && ids.GetArrayLength() <= 100, 400, "Send up to 100 message IDs.");
        await ExecuteAsync(conn, tx, """
            UPDATE messages SET delivered_at=COALESCE(delivered_at,now())
            WHERE id=ANY($1::uuid[]) AND company_id=$2 AND to_type='agent' AND to_id=$3
            """, [ids.EnumerateArray().Select(id => Id(id.Optional())).ToArray(), company, agent.ToString()], ct);
    }
}
