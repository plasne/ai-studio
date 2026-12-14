using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed class StudioApi(NpgsqlDataSource database, IWorkTracker workTracker, IssueBrowser issueBrowser)
{
    internal const string RunnerFields = "id,name,profiles,repositories,last_seen,created_at,revoked_at,built_in,owner_node";
    internal const string RunFields = "id,work_id,runner_id,profile_id,status,cancel_requested,logs,checkpoint,result,error,created_at,worker_agent_id,company_repo_alias,company_repo_revision";

    public async Task<object?> RouteAsync(string method, string path, JsonElement body, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts is ["api", "companies"])
        {
            if (method == "GET") return await ManyAsync(conn, null, "SELECT * FROM companies ORDER BY created_at", [], ct);
            if (method == "POST") return await OneAsync(conn, null, "INSERT INTO companies(name) VALUES ($1) RETURNING *", [body.Property("name").Text("Name", 180)], ct);
        }
        if (parts is ["api", "companies", var chatCompany, "agents", var chatAgent, "conversation"])
            return await ConversationApi.RouteAsync(conn, Id(chatCompany), Id(chatAgent), method, body, ct);
        if (method == "GET" && parts is ["api", "companies", var labelCompany, "issue-labels"])
            return await issueBrowser.LabelsAsync(conn, Id(labelCompany), ct);
        if (parts is ["api", "companies", var trackerCompany, "tracked-issues", var repository])
        {
            var companyId = Id(trackerCompany);
            var trackerRepo = await TrackerRepositoryAsync(conn, companyId, repository, ct);
            if (method == "POST")
                return await TrackIssueExecutionAsync(conn, companyId, repository, trackerRepo, body, ct);
        }
        if (parts.Length is 3 or 4 && parts[1] == "companies")
        {
            var companyId = Id(parts[2]);
            var issueRepositories = parts.Length == 3 && method == "GET" ? await issueBrowser.RepositoriesAsync(conn, companyId, ct) : null;
            var company = await OneAsync(conn, null, "SELECT * FROM companies WHERE id=$1", [companyId], ct)
                ?? throw new ApiError(404, "Company not found.");
            if (parts.Length == 3 && method == "GET")
            {
                return new Dictionary<string, object?>
                {
                    ["company"] = company,
                    ["agents"] = await ManyAsync(conn, null, "SELECT * FROM agents WHERE company_id=$1 ORDER BY created_at", [companyId], ct),
                    ["repositories"] = await ManyAsync(conn, null,
                        "SELECT alias,sparse_paths,tracker_repository FROM company_work_repositories WHERE company_id=$1 ORDER BY alias", [companyId], ct),
                    ["issueRepositories"] = issueRepositories,
                    ["work"] = await ManyAsync(conn, null, "SELECT * FROM work WHERE company_id=$1 ORDER BY created_at DESC", [companyId], ct),
                    ["runners"] = await ManyAsync(conn, null, $"SELECT {RunnerFields} FROM runners WHERE company_id=$1 AND revoked_at IS NULL ORDER BY created_at", [companyId], ct),
                    ["messages"] = await ManyAsync(conn, null, "SELECT * FROM messages WHERE company_id=$1 ORDER BY created_at DESC LIMIT 250", [companyId], ct),
                };
            }
            if (parts.Length == 4 && method == "POST")
            {
                if (parts[3] == "agents")
                {
                    await using var tx = await conn.BeginTransactionAsync(ct);
                    var agent = await AddConfiguredAgentAsync(conn, tx, companyId, body, null, ct);
                    await tx.CommitAsync(CancellationToken.None);
                    return agent;
                }
                if (parts[3] == "work") return await AddWorkAsync(conn, null, companyId, body, ct: ct);
                if (parts[3] == "messages")
                {
                    await using var tx = await conn.BeginTransactionAsync(ct);
                    var message = await SendMessageAsync(conn, tx, companyId, "human", "operator", body, ct: ct);
                    await tx.CommitAsync(ct);
                    return message;
                }
                if (parts[3] == "runners")
                {
                    var token = Token();
                    var runner = (await OneAsync(conn, null, $"""
                        INSERT INTO runners(company_id,name,token_hash) VALUES ($1,$2,$3) RETURNING {RunnerFields}
                        """, [companyId, body.Property("name").Text("Name"), Digest(token)], ct))!;
                    runner["token"] = token;
                    return runner;
                }
            }
        }
        if (parts.Length is 3 or 4 && parts[1] == "work")
        {
            var id = Id(parts[2]);
            if (parts.Length == 3 && method == "GET")
                return new
                {
                    work = await WorkAsync(conn, null, id, false, ct),
                    runs = await ManyAsync(conn, null, $"SELECT {RunFields} FROM runs WHERE work_id=$1 ORDER BY created_at DESC,id DESC LIMIT 25", [id], ct),
                    schedules = await ManyAsync(conn, null, "SELECT * FROM schedules WHERE work_id=$1 AND enabled ORDER BY created_at", [id], ct),
                    reviews = await ManyAsync(conn, null, "SELECT * FROM reviews WHERE work_id=$1 ORDER BY created_at DESC", [id], ct)
                };
            if (parts.Length == 4 && method == "POST" && parts[3] == "refresh-issue")
                return await RefreshIssueAsync(conn, id, ct);
            if (parts.Length == 3 && method == "PATCH" ||
                parts.Length == 4 && method == "POST" && parts[3] is "run" or "review" or "cancel" or "schedules")
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                var result = await WorkActionAsync(conn, tx, id, parts.Length == 4 ? parts[3] : "", body, ct);
                await tx.CommitAsync(ct);
                return result;
            }
        }
        if (method == "DELETE" && parts is ["api", "schedules", var scheduleId])
        {
            Require(await ExecuteAsync(conn, null, "UPDATE schedules SET enabled=false WHERE id=$1", [Id(scheduleId)], ct) > 0, 404, "Schedule not found.");
            return new { ok = true };
        }
        if (method == "DELETE" && parts is ["api", "runners", var runnerId])
        {
            var id = Id(runnerId);
            await using var tx = await conn.BeginTransactionAsync(ct);
            var runner = await OneAsync(conn, tx, "SELECT built_in FROM runners WHERE id=$1 AND revoked_at IS NULL FOR UPDATE", [id], ct)
                ?? throw new ApiError(404, "Runner not found.");
            Require(runner["builtIn"] is false, 409, "The built-in runner is managed by AI Studio.");
            Require(await OneAsync(conn, tx, """
                SELECT id FROM runs WHERE runner_id=$1 AND status IN ('queued','running')
                UNION ALL SELECT id FROM schedules WHERE runner_id=$1 AND enabled
                UNION ALL SELECT id FROM conversation_turns WHERE runner_id=$1 AND status IN ('queued','running') LIMIT 1
                """, [id], ct) is null, 409, "Cancel active work and disable schedules for this runner first.");
            await ExecuteAsync(conn, tx, "UPDATE runners SET revoked_at=now() WHERE id=$1", [id], ct);
            await tx.CommitAsync(ct);
            return new { ok = true };
        }
        throw new ApiError(404, "Endpoint not found.");
    }

    internal Task<object> BrowseIssuesAsync(Guid company, JsonElement body, CancellationToken ct) =>
        issueBrowser.ReadAsync(company, body, ct);

    private async Task<string> TrackerRepositoryAsync(NpgsqlConnection conn, Guid company, string alias, CancellationToken ct)
    {
        var repositories = await issueBrowser.RepositoriesAsync(conn, company, ct, alias);
        return repositories.FirstOrDefault(repo => repo.Alias == alias)?.TrackerRepository ??
            throw new ApiError(404, "No GitHub remote was found. Link a checkout with a GitHub remote.");
    }

    private async Task<object?> TrackIssueExecutionAsync(NpgsqlConnection conn, Guid company, string alias,
        string trackerRepo, JsonElement body, CancellationToken ct)
    {
        var number = body.Property("number");
        Require(number.ValueKind == JsonValueKind.Number && number.TryGetInt32(out var count) && count > 0,
            400, "Choose an issue from this repository.");
        var issue = await workTracker.ReadIssueAsync(trackerRepo, number.GetInt32(), ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var settings = await OneAsync(conn, tx, "SELECT context_repo_alias FROM companies WHERE id=$1 FOR SHARE",
            [company], ct) ?? throw new ApiError(404, "Company not found.");
        Require(settings.TextValue("contextRepoAlias") == alias || await OneAsync(conn, tx, """
            SELECT id FROM company_work_repositories WHERE company_id=$1 AND alias=$2 AND tracker_repository=$3
            """, [company, alias, trackerRepo], ct) is not null, 409, "This repository's issue source changed. Refresh the issue list.");
        var prepared = await OneAsync(conn, tx, """
            INSERT INTO work(company_id,kind,title,description,repository,tracker,tracker_id,tracker_url,tracker_state)
            VALUES($1,'issue',$2,$3,NULLIF($4,''),$5,$6,$7,$8)
            ON CONFLICT(company_id,tracker,tracker_id) DO UPDATE
            SET title=EXCLUDED.title,description=EXCLUDED.description,tracker_url=EXCLUDED.tracker_url,tracker_state=EXCLUDED.tracker_state,
                repository=CASE WHEN work.repository IS NULL AND NOT EXISTS(SELECT 1 FROM runs WHERE work_id=work.id)
                    THEN EXCLUDED.repository ELSE work.repository END
            RETURNING *
            """, [company, issue.Title, issue.Body, alias, workTracker.Name, issue.Id, issue.Url, issue.State], ct);
        await tx.CommitAsync(ct);
        return prepared;
    }

    private async Task<object?> RefreshIssueAsync(NpgsqlConnection conn, Guid id, CancellationToken ct)
    {
        var work = await WorkAsync(conn, null, id, false, ct);
        Require(work.TextValue("tracker") == workTracker.Name && work.TextValue("trackerUrl") is not null,
            409, "This execution record has no linked issue.");
        var issue = await workTracker.ReadIssueAsync(work.TextValue("trackerUrl")!, ct);
        Require(issue.Id == work.TextValue("trackerId"), 409, "The issue URL now points to a different issue.");
        return await OneAsync(conn, null, """
            UPDATE work SET title=$2,description=$3,tracker_url=$4,tracker_state=$5 WHERE id=$1 RETURNING *
            """, [id, issue.Title, issue.Body, issue.Url, issue.State], ct);
    }

    internal static async Task<Dictionary<string, object?>> WorkAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid id, bool locked, CancellationToken ct) =>
        await OneAsync(conn, tx, "SELECT * FROM work WHERE id=$1" + (locked ? " FOR UPDATE" : ""), [id], ct)
        ?? throw new ApiError(404, "Work item not found.");

    private static async Task ValidateAgentAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid company, Guid? agent, CancellationToken ct)
    {
        if (agent is not null)
            Require(await OneAsync(conn, tx, "SELECT id FROM agents WHERE id=$1 AND company_id=$2", [agent, company], ct) is not null,
                400, "Choose an agent in this company.");
    }

    internal static async Task<Dictionary<string, object?>?> AddConfiguredAgentAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, JsonElement body, Guid? parent, CancellationToken ct)
    {
        var repository = await CompanyConfiguration.RequireCheckoutAsync(conn, tx, company, ct);
        var agent = await AddAgentAsync(conn, tx, company, body, parent, ct);
        await CompanyConfiguration.RecordAsync(conn, tx, company, repository, "add agent", ct);
        return agent;
    }

    private static async Task<Dictionary<string, object?>?> AddAgentAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid companyId, JsonElement body, Guid? forcedParent, CancellationToken ct)
    {
        var parent = forcedParent ?? body.Property("parentId").OptionalId("Parent agent");
        await ValidateAgentAsync(conn, tx, companyId, parent, ct);
        var assignment = await Organization.AgentAssignmentsAsync(conn, tx, companyId, body, parent, forcedParent, ct);
        return await OneAsync(conn, tx, """
            INSERT INTO agents(company_id,name,role,responsibilities,parent_id,team_id,role_id,team_ids,role_ids)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8::uuid[],$9::uuid[]) RETURNING *
            """, [companyId, body.Property("name").Text("Name"), assignment.RoleName ?? body.Property("role").Text("Role", 500, false),
            body.Property("responsibilities").Text("Responsibilities", 12000, false), parent, assignment.TeamId, assignment.RoleId,
            assignment.TeamIds, assignment.RoleIds], ct);
    }

    public static async Task<Dictionary<string, object?>?> AddWorkAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid companyId, JsonElement body, Guid? recordId = null, CancellationToken ct = default)
    {
        var agentId = body.Property("agentId").OptionalId("Agent");
        var parentId = body.Property("parentId").OptionalId("Parent work");
        await ValidateAgentAsync(conn, tx, companyId, agentId, ct);
        if (parentId is not null)
            Require(await OneAsync(conn, tx, "SELECT id FROM work WHERE id=$1 AND company_id=$2", [parentId, companyId], ct) is not null,
                400, "Choose parent work in this company.");
        var kind = body.Property("kind");
        return await OneAsync(conn, tx, """
            INSERT INTO work(company_id,kind,title,description,agent_id,parent_id,repository,id)
            VALUES ($1,$2,$3,$4,$5,$6,NULLIF($7,''),COALESCE($8,gen_random_uuid())) RETURNING *
            """, [companyId, kind.Optional() is null ? "task" : kind.Choice("Kind", "feature", "issue", "task", "experiment"),
            body.Property("title").Text("Title"), body.Property("description").Text("Description", 50000, false),
            agentId, parentId, body.Property("repository").Text("Repository", 120, false), recordId], ct);
    }

    public static async Task<Dictionary<string, object?>?> SendMessageAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid companyId, string fromType, string fromId, JsonElement body, Guid? recordId = null, CancellationToken ct = default)
    {
        var toType = body.Property("toType").Choice("Recipient type", "agent", "human");
        string toId;
        if (toType == "agent")
        {
            var agent = Id(body.Property("toId").Optional(), "Recipient");
            await ValidateAgentAsync(conn, tx, companyId, agent, ct);
            toId = agent.ToString();
        }
        else toId = body.Property("toId").Choice("Recipient", "operator");
        var message = await OneAsync(conn, tx, """
            INSERT INTO messages(company_id,from_type,from_id,to_type,to_id,body,id)
            VALUES ($1,$2,$3,$4,$5,$6,COALESCE($7,gen_random_uuid())) RETURNING *
            """, [companyId, fromType, fromId, toType, toId, body.Property("body").Text("Message", 20000), recordId], ct);
        if (toType == "agent")
            await ConversationApi.QueueAsync(conn, tx, companyId, Id(toId), ct);
        return message;
    }

    internal static async Task<Dictionary<string, object?>?> ScheduleAsync(
        NpgsqlConnection conn, NpgsqlTransaction tx, Guid workId, Guid runnerId, string profileId, JsonElement interval, CancellationToken ct)
    {
        if (interval.ValueKind != JsonValueKind.Number || !interval.TryGetInt32(out var minutes) || minutes is < 1 or > 43200)
            throw new ApiError(400, "Interval must be 1 to 43200 minutes.");
        return await OneAsync(conn, tx, """
            INSERT INTO schedules(work_id,runner_id,profile_id,interval_minutes,next_at)
            VALUES ($1,$2,$3,$4,now()+make_interval(mins=>$4)) RETURNING *
            """, [workId, runnerId, profileId, minutes], ct);
    }

    internal sealed record WorkerAssignment(Guid ParentAgentId, Guid RoleId, string RoleName, Guid? TeamId);

    internal static async Task<object?> EnqueueAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, Guid runner,
        string profile, bool inherit, CancellationToken ct, string? parentBrief = null, WorkerAssignment? workerAssignment = null,
        bool preserveDelegatedCheckpoint = false)
    {
        var previous = inherit ? await OneAsync(conn, tx, """
            SELECT checkpoint,company_repo_alias,company_repo_revision,parent_brief,worker_assignment
            FROM runs WHERE work_id=$1 ORDER BY created_at DESC,id DESC LIMIT 1
            """, [id], ct) : null;
        var work = await WorkAsync(conn, tx, id, false, ct);
        var previousAssignment = previous?.GetValueOrDefault("workerAssignment") is JsonElement stored
            ? stored.Deserialize<WorkerAssignment>() : null;
        if (!preserveDelegatedCheckpoint && (workerAssignment is not null && workerAssignment != previousAssignment ||
            previousAssignment is not null && !Equals(work["agentId"], previousAssignment.ParentAgentId)))
            previous = null;
        object? workerId = null;
        if (work["agentId"] is Guid assigned)
        {
            var agent = (await OneAsync(conn, tx, "SELECT * FROM agents WHERE id=$1", [assigned], ct))!;
            if (workerAssignment is null && previous is not null && previousAssignment?.ParentAgentId == assigned)
                workerAssignment = previousAssignment;
            if (workerAssignment is null && agent["executionWorker"] is false)
                await Organization.RequireEligibleInheritedRolesAsync(conn, tx, assigned, ct);
            var team = workerAssignment is null ? agent["teamId"] : workerAssignment.TeamId;
            var teams = workerAssignment is null ? agent["teamIds"] :
                workerAssignment.TeamId is Guid teamId ? new[] { teamId } : Array.Empty<Guid>();
            var role = workerAssignment is null ? agent["roleId"] : workerAssignment.RoleId;
            var roles = workerAssignment is null ? agent["roleIds"] : new[] { workerAssignment.RoleId };
            workerId = agent["executionWorker"] is true ? assigned :
                (await OneAsync(conn, tx, """
                    INSERT INTO agents(company_id,name,role,responsibilities,parent_id,execution_worker,execution_work_id,team_id,role_id,team_ids,role_ids)
                    VALUES ($1,$2,$3,$4,$5,true,$6,$7,$8,$9::uuid[],$10::uuid[])
                    ON CONFLICT (parent_id,execution_work_id) WHERE execution_worker AND execution_work_id IS NOT NULL
                    DO UPDATE SET name=EXCLUDED.name,role=EXCLUDED.role,responsibilities=EXCLUDED.responsibilities,
                        team_id=EXCLUDED.team_id,role_id=EXCLUDED.role_id,team_ids=EXCLUDED.team_ids,role_ids=EXCLUDED.role_ids
                    RETURNING id
                    """, [work["companyId"], $"{workerAssignment?.RoleName ?? agent.TextValue("name")} · {work.TextValue("title")}",
                    workerAssignment?.RoleName ?? agent.TextValue("role"), workerAssignment is null ? agent["responsibilities"] : "",
                    assigned, id, team, role, teams, roles], ct))?["id"];
        }
        var repository = await OneAsync(conn, tx, "SELECT context_repo_alias,context_repo_revision FROM companies WHERE id=$1",
            [work["companyId"]], ct);
        var alias = previous?.TextValue("companyRepoAlias") ?? repository?.TextValue("contextRepoAlias");
        var revision = previous?.TextValue("companyRepoRevision") ?? repository?.TextValue("contextRepoRevision");
        var run = await OneAsync(conn, tx, $"""
            INSERT INTO runs(work_id,runner_id,profile_id,checkpoint,worker_agent_id,company_repo_alias,company_repo_revision,parent_brief,worker_assignment)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9) RETURNING {RunFields}
            """, [id, runner, profile, previous?.GetValueOrDefault("checkpoint"), workerId, alias, revision,
                parentBrief ?? previous?.TextValue("parentBrief"), workerAssignment is null ? null : JsonSerializer.SerializeToElement(workerAssignment)], ct);
        await ActivityIntegrations.TrackRunAsync(conn, tx, work, run!.GuidValue("id"), runner, workerId, ct);
        await ExecuteAsync(conn, tx, "UPDATE work SET status='queued' WHERE id=$1", [id], ct);
        return run;
    }

    internal static async Task<object?> WorkActionAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id, string action, JsonElement body, CancellationToken ct)
    {
        if (action == "cancel")
        {
            var run = await OneAsync(conn, tx, "SELECT id,status FROM runs WHERE work_id=$1 AND status IN ('queued','running') FOR UPDATE", [id], ct)
                ?? throw new ApiError(409, "No active run to cancel.");
            if (run.TextValue("status") == "queued")
            {
                await ExecuteAsync(conn, tx, "UPDATE runs SET status='canceled',cancel_requested=true WHERE id=$1", [run["id"]], ct);
                await ExecuteAsync(conn, tx, "UPDATE work SET status='canceled' WHERE id=$1", [id], ct);
                await ActivityEngine.SetBoundStateAsync(conn, tx, ActivityEngine.Run, run.GuidValue("id"), "canceled", new { beforeStart = true }, ct);
            }
            else await ExecuteAsync(conn, tx, "UPDATE runs SET cancel_requested=true WHERE id=$1", [run["id"]], ct);
            return new { ok = true };
        }
        var work = await WorkAsync(conn, tx, id, true, ct);
        var status = work.TextValue("status");
        var company = work.GuidValue("companyId");
        var repository = work.TextValue("repository");
        if (action is "run" or "schedules")
        {
            if (action == "run") Require(status is "todo" or "blocked" or "canceled", 409, "Run work that is ready, blocked, or canceled.");
            var runnerId = Id(body.Property("runnerId").Optional(), "Runner");
            var profile = body.Property("profileId").Text("Profile", 100);
            var runner = await OneAsync(conn, tx, """
                SELECT profiles,repositories FROM runners WHERE id=$1 AND company_id=$2 AND revoked_at IS NULL FOR UPDATE
                """, [runnerId, company], ct);
            Require(runner is not null && runner.JsonValue("profiles").EnumerateArray().Any(p => p.Property("id").Optional() == profile && Relay.ModelRouting.IsRunnable(p)),
                400, "Choose a registered runner profile in this company.");
            Require(repository is null || runner!.JsonValue("repositories").EnumerateArray().Any(p => p.Optional() == repository),
                400, "That runner does not advertise this repository.");
            return action == "run"
                ? await EnqueueAsync(conn, tx, id, runnerId, profile, true, ct)
                : await ScheduleAsync(conn, tx, id, runnerId, profile, body.Property("intervalMinutes"), ct);
        }
        if (action == "review")
        {
            Require(status == "review", 409, "Work must be ready for review.");
            var decision = body.Property("decision").Choice("Decision", "approve", "changes");
            var latest = await OneAsync(conn, tx, "SELECT id FROM runs WHERE work_id=$1 AND status='succeeded' ORDER BY created_at DESC,id DESC LIMIT 1", [id], ct);
            if (decision == "approve" && latest is not null)
                await ActivityEngine.EnsureReadyAsync(conn, tx, ActivityEngine.RunReview, latest.GuidValue("id"), ct);
            var note = body.Property("note").Text("Review note", 20000, false);
            await ExecuteAsync(conn, tx, "INSERT INTO reviews(work_id,decision,note) VALUES ($1,$2,$3)", [id, decision, note], ct);
            if (latest is not null)
                await ActivityEngine.SetBoundStateAsync(conn, tx, ActivityEngine.RunReview, latest.GuidValue("id"),
                    decision == "approve" ? "succeeded" : "canceled", new { review = decision, note }, ct);
            return await OneAsync(conn, tx, "UPDATE work SET status=$2,review_note=$3 WHERE id=$1 RETURNING *",
                [id, decision == "approve" ? "done" : "blocked", note], ct);
        }
        Require(status is "todo" or "blocked" or "canceled", 409, "Edit work when it is ready, blocked, or canceled.");
        Require(work.TextValue("tracker") is null || !body.TryGetProperty("title", out _) && !body.TryGetProperty("description", out _),
            409, "Edit this issue in its work tracker, then refresh it in AI Studio.");
        var agent = body.TryGetProperty("agentId", out var agentField) ? agentField.OptionalId("Agent") : work["agentId"] as Guid?;
        await ValidateAgentAsync(conn, tx, company, agent, ct);
        var nextRepo = body.TryGetProperty("repository", out var repositoryField) ? repositoryField.Text("Repository", 120, false) : repository;
        if (nextRepo == "") nextRepo = null;
        if (nextRepo != repository)
            Require(await OneAsync(conn, tx, "SELECT id FROM runs WHERE work_id=$1 LIMIT 1", [id], ct) is null,
                409, "Create a new work item to switch repositories after a run.");
        return await OneAsync(conn, tx, """
            UPDATE work SET title=$2,description=$3,agent_id=$4,repository=$5 WHERE id=$1 RETURNING *
            """, [id,
            body.TryGetProperty("title", out var title) ? title.Text("Title") : work["title"],
            body.TryGetProperty("description", out var description) ? description.Text("Description", 50000, false) : work["description"],
            agent, nextRepo], ct);
    }

    public async Task MaintainAsync(CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        await ExecuteAsync(conn, tx, """
            UPDATE conversation_turns
            SET status=CASE WHEN chat_thread_id IS NULL AND tool_job_id IS NOT NULL AND tool_attempts<3
                  THEN 'queued' ELSE 'failed' END,
                error='Conversation connection expired.',lease_token=NULL,lease_until=NULL,
                reply_failure=CASE WHEN chat_thread_id IS NOT NULL THEN 'runner_disconnected' END
            WHERE status='running' AND lease_until<now()
            """, [], ct);
        var expired = await ManyAsync(conn, tx, """
            SELECT id,work_id,cancel_requested FROM runs WHERE status='running' AND lease_until<now() FOR UPDATE SKIP LOCKED
            """, [], ct);
        foreach (var run in expired)
        {
            var canceled = run["cancelRequested"] is true;
            await ExecuteAsync(conn, tx, "UPDATE runs SET status=$2,error=$3,lease_token=NULL WHERE id=$1",
                [run["id"], canceled ? "canceled" : "interrupted", "Runner lease expired. Start a new run to recover the last checkpoint."], ct);
            await ExecuteAsync(conn, tx, "UPDATE work SET status=$2 WHERE id=$1", [run["workId"], canceled ? "canceled" : "blocked"], ct);
            await ActivityEngine.SetBoundStateAsync(conn, tx, ActivityEngine.Run, run.GuidValue("id"),
                canceled ? "canceled" : "failed", new { reason = "Runner lease expired." }, ct);
        }
        var accountBound = await ManyAsync(conn, tx, """
            SELECT run.id,run.work_id FROM runs run JOIN runners runner ON runner.id=run.runner_id
            WHERE run.status='queued' AND EXISTS (
                SELECT 1 FROM jsonb_array_elements(runner.profiles) profile
                WHERE profile->>'id'=run.profile_id AND profile->>'harness' IN ('codex','claude','copilot')
            ) FOR UPDATE OF run SKIP LOCKED
            """, [], ct);
        foreach (var run in accountBound)
        {
            const string error = "Choose a runner profile and queue this work again.";
            await ExecuteAsync(conn, tx, "UPDATE runs SET status='failed',error=$2 WHERE id=$1", [run["id"], error], ct);
            await ExecuteAsync(conn, tx, "UPDATE work SET status='blocked' WHERE id=$1 AND status='queued'", [run["workId"]], ct);
            await ActivityEngine.SetBoundStateAsync(conn, tx, ActivityEngine.Run, run.GuidValue("id"), "failed", new { error }, ct);
        }
        var schedules = await ManyAsync(conn, tx, """
            SELECT s.* FROM schedules s JOIN runners r ON r.id=s.runner_id AND r.revoked_at IS NULL
            WHERE s.enabled AND s.next_at<=now() AND studio_runner_profile_available(r.profiles,s.profile_id,false)
            ORDER BY s.next_at LIMIT 25 FOR UPDATE OF s SKIP LOCKED
            """, [], ct);
        foreach (var schedule in schedules)
        {
            var template = await WorkAsync(conn, tx, schedule.GuidValue("workId"), false, ct);
            var occurrence = (await OneAsync(conn, tx, """
                INSERT INTO work (company_id,agent_id,parent_id,kind,title,description,repository)
                SELECT company_id,agent_id,id,kind,title,description,repository FROM work WHERE id=$1 RETURNING id
                """, [template["id"]], ct))!;
            await EnqueueAsync(conn, tx, occurrence.GuidValue("id"), schedule.GuidValue("runnerId"), schedule.TextValue("profileId")!, false, ct);
            await ExecuteAsync(conn, tx, "UPDATE schedules SET next_at=now()+make_interval(mins=>interval_minutes) WHERE id=$1", [schedule["id"]], ct);
        }
        await tx.CommitAsync(ct);
    }
}
