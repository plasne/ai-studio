using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed class ConversationJobs(NpgsqlDataSource database, IWorkTracker tracker)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static async Task<object> ToolAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid turnId, Guid lease,
        string action, JsonElement body, CancellationToken ct)
    {
        var turn = await OneAsync(conn, tx, """
            SELECT c.agent_id,a.company_id,c.chat_thread_id,COALESCE(j.origin_turn_id,c.id) AS origin_turn_id
            FROM conversation_turns c JOIN agents a ON a.id=c.agent_id
            LEFT JOIN conversation_jobs j ON j.id=c.tool_job_id
            WHERE c.id=$1 AND c.lease_token=$2 AND c.status='running' AND c.lease_until>now() AND NOT a.execution_worker
            FOR UPDATE OF c
            """, [turnId, lease], ct) ?? throw new ApiError(409, "The conversation lease is no longer valid.");

        Require(body.GetRawText().Length <= 65000, 400, "The operation arguments are too large.");
        if (action == "worker_roles")
            return new { roles = await Organization.WorkerRolesAsync(conn, tx, turn.GuidValue("companyId"), turn.GuidValue("agentId"), ct) };
        if (action is "chat_directory" or "chat_list" or "chat_read" or "chat_start" or "chat_send")
        {
            var result = await ChatApi.AgentToolAsync(conn, tx, turn.GuidValue("companyId"), turn.GuidValue("agentId"), action, body, ct);
            // Unlike queued tools, these synchronous writes have no retry key.
            if (turn["chatThreadId"] is Guid && (action is "chat_start" or "chat_send"))
                await ExecuteAsync(conn, tx, "UPDATE conversation_turns SET reply_retry_blocked=true WHERE id=$1", [turnId], ct);
            return result;
        }

        if (action is "issue_create" or "issue_update" or "start_subagent")
        {
            Require(await OneAsync(conn, tx, """
                SELECT origin.id FROM conversation_turns origin WHERE origin.id=$1 AND (
                    EXISTS (SELECT 1 FROM chat_posts p WHERE p.id=origin.chat_post_id AND p.kind='human' AND p.author='operator')
                    OR origin.chat_thread_id IS NULL AND EXISTS (
                        SELECT 1 FROM messages m WHERE m.id=ANY(origin.message_ids) AND m.from_type='human' AND m.from_id='operator'
                    )
                )
                """, [turn["originTurnId"]], ct) is not null, 403, "An operator request is required to create or update issues or start work.");
        }

        // Validate operation shape before accepting it. The worker checks current repository and run permissions.
        switch (action)
        {
            case "issues":
                Require(body.Property("mode").Optional() is null or "count" or "list", 400, "Choose count or list.");
                break;
            case "issue_read":
                _ = Repository(body);
                _ = Number(body);
                break;
            case "issue_create":
                _ = Repository(body);
                _ = IssueFields(body, create: true);
                break;
            case "issue_update":
                _ = Repository(body);
                _ = Number(body);
                _ = IssueFields(body);
                break;
            case "start_subagent":
                _ = body.Property("title").Text("Task title");
                _ = body.Property("objective").Text("Objective", 4500);
                _ = body.Property("context").Text("Selected context", 6000, false);
                Require(body.Property("teamId").OptionalId("Worker team") is null ||
                    body.Property("roleId").OptionalId("Worker role") is not null, 400, "Choose a role when selecting a worker team.");
                _ = body.Property("roleId").OptionalId("Worker role");
                if (body.Property("number").ValueKind != JsonValueKind.Undefined)
                {
                    _ = Repository(body);
                    _ = Number(body);
                }
                break;
            default: throw new ApiError(404, "Conversation tool not found.");
        }

        var origin = turn.GuidValue("originTurnId");
        var existing = await OneAsync(conn, tx, """
            SELECT id,status FROM conversation_jobs
            WHERE origin_turn_id=$1 AND action=$2 AND fingerprint=md5(($3::jsonb)::text)
            """, [origin, action, body], ct);
        if (existing is not null) return existing;
        Require(await OneAsync(conn, tx, "SELECT id FROM conversation_jobs WHERE origin_turn_id=$1 OFFSET 15 LIMIT 1", [origin], ct) is null,
            429, "This request already started 16 background operations.");
        return (await OneAsync(conn, tx, """
            INSERT INTO conversation_jobs(origin_turn_id,action,arguments,fingerprint)
            VALUES($1,$2,$3,md5(($3::jsonb)::text))
            ON CONFLICT(origin_turn_id,action,fingerprint) DO UPDATE SET fingerprint=EXCLUDED.fingerprint
            RETURNING id,status
            """, [origin, action, body], ct))!;
    }

    public async Task RunAsync(Cluster cluster, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!cluster.IsLeader) continue;
            try
            {
                await cluster.WriteAsync(async () =>
                {
                    await ProcessOneAsync(ct);
                    return null;
                });
            }
            catch (ApiError error) when (error.Status == 409) { }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"Conversation background work: {error.Message}");
            }
        }
    }

    private async Task ProcessOneAsync(CancellationToken ct)
    {
        Dictionary<string, object?>? job;
        await using (var conn = await database.OpenConnectionAsync(ct))
            job = await OneAsync(conn, null, """
                WITH next AS (
                    SELECT j.id,j.status AS prior_status,a.company_id,c.agent_id,c.runner_id,c.profile_id
                    FROM conversation_jobs j JOIN conversation_turns c ON c.id=j.origin_turn_id
                    JOIN agents a ON a.id=c.agent_id
                    WHERE (j.status='pending' OR j.status='running' AND j.lease_until<now())
                      AND c.status IN ('succeeded','failed','canceled')
                    ORDER BY j.created_at LIMIT 1 FOR UPDATE OF j SKIP LOCKED
                )
                UPDATE conversation_jobs j SET status='running',lease_token=gen_random_uuid(),lease_until=now()+interval '3 minutes'
                FROM next WHERE j.id=next.id RETURNING j.*,next.company_id,next.agent_id,next.runner_id,next.profile_id,next.prior_status
                """, [], ct);
        if (job is null) return;

        var action = job.TextValue("action")!;
        var arguments = job.JsonValue("arguments");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(90));
        try
        {
            if (job.TextValue("priorStatus") == "running" && action == "issue_create")
                throw new ApiError(409, "The previous creation attempt was interrupted. Check GitHub for the issue before submitting it again.");
            if (job.TextValue("priorStatus") == "running" && action == "issue_update")
                throw new ApiError(409, "The previous update was interrupted. Read the current issue before retrying.");
            object? result = null;
            TrackedIssue? issue = null;
            if (action == "start_subagent")
            {
                if (arguments.Property("number").ValueKind != JsonValueKind.Undefined)
                    issue = await ReadConnectedIssueAsync(await ResolveAsync(job, arguments, timeout.Token), Number(arguments), timeout.Token);
            }
            else
                result = await ExecuteIssueAsync(job, action, arguments, timeout.Token);
            await CompleteAsync(job, result, issue, null, ct);
        }
        catch (ApiError error) { await CompleteAsync(job, null, null, error.Message, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await CompleteAsync(job, null, null, "The operation took too long. For an issue change, check GitHub before retrying.", ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Conversation job {job["id"]}: {error.Message}");
            await CompleteAsync(job, null, null, "The operation could not complete. For an issue change, check GitHub before retrying.", ct);
        }
    }

    private async Task<object> ExecuteIssueAsync(Dictionary<string, object?> job, string action, JsonElement arguments, CancellationToken ct)
    {
        var company = job.GuidValue("companyId");
        if (action == "issues")
        {
            var filters = arguments.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value, StringComparer.Ordinal);
            var count = arguments.Property("mode").Optional() == "count";
            filters["countOnly"] = count;
            if (count) filters.Remove("cursor");
            return await IssueBrowser.ReadAsync(database, tracker, company, JsonSerializer.SerializeToElement(filters), ct, compact: true);
        }

        var repository = await ResolveAsync(job, arguments, ct);
        if (action == "issue_create")
        {
            try { return await tracker.CreateIssueAsync(repository, IssueFields(arguments, create: true), ct); }
            catch (ApiError error) when (error.Status is 502 or 504)
            {
                throw new ApiError(error.Status, "GitHub did not confirm creation. Check the repository for the issue before submitting it again.");
            }
        }
        var number = Number(arguments);
        var issue = await ReadConnectedIssueAsync(repository, number, ct);
        if (action == "issue_read")
            return new { issue.Url, issue.Title, issue.State, body = Clip(issue.Body, 6500),
                issue.Labels, issue.Assignees };

        var changes = IssueFields(arguments);
        if (changes.Property("state").Optional() == "closed")
        {
            await using var conn = await database.OpenConnectionAsync(ct);
            Require(await OneAsync(conn, null, """
                SELECT w.id FROM work w WHERE w.company_id=$1 AND w.tracker=$2 AND w.tracker_id=$3
                  AND EXISTS(SELECT 1 FROM runs WHERE work_id=w.id) AND w.status<>'done'
                """, [company, tracker.Name, issue.Id], ct) is null, 409,
                "This issue has a tracked run awaiting completion and review. Close it after the run is approved.");
        }
        var result = await tracker.UpdateIssueAsync(repository, number, changes, ct);
        if (changes.Property("state").Optional() is string state)
        {
            await using var conn = await database.OpenConnectionAsync(ct);
            await ExecuteAsync(conn, null, """
                UPDATE work SET tracker_state=$4 WHERE company_id=$1 AND tracker=$2 AND tracker_id=$3
                """, [company, tracker.Name, issue.Id, state], ct);
        }
        return result;
    }

    private async Task CompleteAsync(Dictionary<string, object?> job, object? result, TrackedIssue? issue, string? error, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var id = job.GuidValue("id");
        if (await OneAsync(conn, tx, "SELECT id FROM conversation_jobs WHERE id=$1 AND lease_token=$2 FOR UPDATE",
                [id, job["leaseToken"]], ct) is null) return;
        if (error is null && job.TextValue("action") == "start_subagent")
            result = await StartSubagentAsync(conn, tx, job, issue, ct);

        var status = error is null ? "succeeded" : "failed";
        var payload = JsonSerializer.SerializeToElement(new { id, action = job["action"], status, result, error }, Json);
        await ExecuteAsync(conn, tx, """
            UPDATE conversation_jobs SET status=$2,result=$3,lease_token=NULL,lease_until=NULL WHERE id=$1
            """, [id, status, payload], ct);
        await QueueResultsAsync(conn, tx, job.GuidValue("agentId"), ct);
        await tx.CommitAsync(ct);
    }

    internal static Task<int> QueueResultsAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid agent, CancellationToken ct) =>
        ExecuteAsync(conn, tx, """
            INSERT INTO conversation_turns(agent_id,runner_id,profile_id,chat_thread_id,tool_job_id)
            SELECT c.agent_id,route.runner_id,route.profile_id,c.chat_thread_id,j.id
            FROM conversation_jobs j JOIN conversation_turns c ON c.id=j.origin_turn_id
            JOIN agent_chat_routes route ON route.id=c.agent_id
            JOIN runners runner ON runner.id=route.runner_id AND runner.revoked_at IS NULL
            WHERE c.agent_id=$1 AND j.status IN ('succeeded','failed')
            ON CONFLICT DO NOTHING
            """, [agent], ct);

    private async Task<object> StartSubagentAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> job, TrackedIssue? issue, CancellationToken ct)
    {
        var body = job.JsonValue("arguments");
        var company = job.GuidValue("companyId");
        var agent = job.GuidValue("agentId");
        var runnerId = job.GuidValue("runnerId");
        var alias = body.Property("repository").Text("Repository alias", 120, false);
        var profile = job.TextValue("profileId")!;
        var runner = await OneAsync(conn, tx, """
            SELECT profiles,repositories FROM runners WHERE id=$1 AND company_id=$2 AND revoked_at IS NULL
            """, [runnerId, company], ct);
        Require(runner is not null && runner.JsonValue("profiles").EnumerateArray().Any(p => p.Property("id").Optional() == profile),
            409, "The conversation's runner profile is unavailable.");
        Require(alias.Length == 0 || runner!.JsonValue("repositories").EnumerateArray().Any(p => p.Optional() == alias),
            409, "Map that repository on the conversation runner before starting work.");
        if (alias.Length > 0)
            Require(await OneAsync(conn, tx, """
                SELECT alias FROM company_work_repositories WHERE company_id=$1 AND alias=$2
                UNION SELECT context_repo_alias AS alias FROM companies WHERE id=$1 AND context_repo_alias=$2
                """, [company, alias], ct) is not null, 404, "That repository is outside this company.");

        var objective = body.Property("objective").Text("Objective", 4500);
        var context = body.Property("context").Text("Selected context", 6000, false);
        var brief = context.Length == 0 ? objective : $"{objective}\n\nContext selected by the parent agent\n{context}";
        StudioApi.WorkerAssignment? assignment = null;
        if (body.Property("roleId").OptionalId("Worker role") is Guid roleId)
        {
            var teamId = body.Property("teamId").OptionalId("Worker team");
            var roles = await Organization.WorkerRolesAsync(conn, tx, company, agent, ct);
            var choices = roles.Where(role => role.RoleId == roleId && (teamId is null || role.TeamId == teamId)).ToArray();
            Require(choices.Length > 0, 400, "Choose a worker role available to your team.");
            Require(choices.Length == 1, 400, "Choose a team for this worker role.");
            var selected = choices[0];
            assignment = new(agent, roleId, selected.RoleName, selected.TeamId);
        }
        Dictionary<string, object?> work;
        if (issue is null)
            work = (await StudioApi.AddWorkAsync(conn, tx, company, JsonSerializer.SerializeToElement(new
            {
                title = body.Property("title").Text("Task title"), agentId = agent, repository = alias
            }), ct: ct))!;
        else
        {
            Require(issue.State == "open", 409, "Choose an open issue for this run.");
            work = (await OneAsync(conn, tx, """
                INSERT INTO work(company_id,kind,title,description,repository,tracker,tracker_id,tracker_url,tracker_state,agent_id)
                VALUES($1,'issue',$2,$3,$4,$5,$6,$7,$8,$9)
                ON CONFLICT(company_id,tracker,tracker_id) DO UPDATE SET agent_id=EXCLUDED.agent_id,
                  title=EXCLUDED.title,description=EXCLUDED.description,tracker_state=EXCLUDED.tracker_state,
                  tracker_url=EXCLUDED.tracker_url,repository=COALESCE(work.repository,EXCLUDED.repository)
                WHERE work.status IN ('todo','blocked','canceled') AND (work.agent_id IS NULL OR work.agent_id=$9)
                  AND (work.repository IS NULL OR work.repository=$4)
                RETURNING *
                """, [company, issue.Title, issue.Body, alias, tracker.Name, issue.Id, issue.Url, issue.State, agent], ct))
                ?? throw new ApiError(409, "This issue is already assigned, running, awaiting review, or mapped elsewhere in AI Studio.");
        }
        var run = (Dictionary<string, object?>)(await StudioApi.EnqueueAsync(conn, tx, work.GuidValue("id"), runnerId, profile, true, ct, brief, assignment))!;
        return new { workId = work["id"], runId = run["id"], workerId = run["workerAgentId"],
            role = assignment?.RoleName, issue = issue?.Url, status = "queued" };
    }

    private async Task<TrackedIssue> ReadConnectedIssueAsync(string repository, int number, CancellationToken ct)
    {
        var issue = await tracker.ReadIssueAsync(repository, number, ct);
        Require(string.Equals(issue.Url.TrimEnd('/'), $"https://github.com/{repository}/issues/{number}", StringComparison.OrdinalIgnoreCase),
            409, "GitHub redirected this issue. Use its current connected repository and issue number.");
        return issue;
    }

    private async Task<string> ResolveAsync(Dictionary<string, object?> job, JsonElement body, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var alias = Repository(body);
        var repositories = await IssueBrowser.RepositoriesAsync(conn, job.GuidValue("companyId"), ct);
        return repositories.FirstOrDefault(source => source.Alias == alias)?.TrackerRepository
            ?? throw new ApiError(404, "Choose an issue repository connected to this company.");
    }

    private static string Repository(JsonElement body) => body.Property("repository").Text("Repository alias", 120);
    private static int Number(JsonElement body) =>
        body.Property("number") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value) && value > 0
            ? value : throw new ApiError(400, "Choose a positive GitHub issue number.");

    private static JsonElement IssueFields(JsonElement body, bool create = false)
    {
        var changes = new Dictionary<string, object>(StringComparer.Ordinal);
        foreach (var field in new[] { "title", "body", "state", "labels", "assignees" })
        {
            var value = body.Property(field);
            if (value.ValueKind == JsonValueKind.Undefined) continue;
            if (field is "labels" or "assignees")
            {
                Require(value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 100, 400, $"Provide up to 100 {field}.");
                changes[field] = value.EnumerateArray().Select(item => item.Text(field, 100)).ToArray();
            }
            else if (field == "state")
            {
                Require(!create, 400, "New issues start open.");
                changes[field] = value.Choice("Issue state", "open", "closed");
            }
            else if (field == "body")
            {
                Require(value.ValueKind == JsonValueKind.String && value.GetString()!.Length <= 50000, 400, "Provide issue body text.");
                changes[field] = value.GetString()!;
            }
            else changes[field] = value.Text("Issue title", 250);
        }
        if (create) Require(changes.ContainsKey("title"), 400, "Provide an issue title.");
        else Require(changes.Count > 0, 400, "Provide at least one issue field to update.");
        return JsonSerializer.SerializeToElement(changes);
    }

    internal static string Clip(string value, int length) =>
        value.Length <= length ? value : value[..(char.IsHighSurrogate(value[length - 1]) ? length - 1 : length)] + " [truncated]";
}
