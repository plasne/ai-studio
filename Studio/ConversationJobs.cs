using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed class ConversationJobs(NpgsqlDataSource database, IWorkTracker tracker, IssueBrowser issueBrowser, PullRequestWatches pullRequests, IPullRequestTracker publicationTracker)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly string[] BackgroundReads =
        ["issues", "issue_read", RepositorySourceRequest.Action, "pr_list", "pr_read", PullRequestChanges.Files, PullRequestChanges.FileRead];
    private sealed record WorkerSource(TrackedIssue? Issue, string? Alias);
    private sealed record WatchSource(PullRequestWatches.Observation Observation, string Alias);

    public static async Task<object> ToolAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid turnId, Guid lease,
        string action, JsonElement body, CancellationToken ct)
    {
        var turn = await OneAsync(conn, tx, """
            SELECT c.agent_id,c.runner_id,c.profile_id,a.company_id,c.chat_thread_id,COALESCE(j.origin_turn_id,c.id) AS origin_turn_id
            FROM conversation_turns c JOIN agents a ON a.id=c.agent_id
            LEFT JOIN conversation_jobs j ON j.id=c.tool_job_id
            WHERE c.id=$1 AND c.lease_token=$2 AND c.status='running' AND c.lease_until>now() AND NOT a.execution_worker
            FOR UPDATE OF c
            """, [turnId, lease], ct) ?? throw new ApiError(409, "The conversation lease is no longer valid.");

        Require(body.GetRawText().Length <= 65000, 400, "The operation arguments are too large.");
        if (action is "model_options" or "model_select")
            return await ModelPreferenceTool.ExecuteAsync(conn, tx, turn.GuidValue("agentId"), turn.GuidValue("runnerId"),
                turn.TextValue("profileId")!, action, body, ct, conversation: true);
        if (action == "work_status")
            return await WorkStatusAsync(conn, tx, turn.GuidValue("companyId"), turn.GuidValue("agentId"), body, ct);
        if (action == "worker_roles")
            return new { roles = await Organization.WorkerRolesAsync(conn, tx, turn.GuidValue("companyId"), turn.GuidValue("agentId"), ct) };
        if (action is "company_directory" or "chat_directory")
            return await Organization.DirectoryAsync(conn, tx, turn.GuidValue("companyId"), ct);
        if (action is "chat_list" or "chat_read" or "chat_start" or "chat_send")
        {
            var result = await ChatApi.AgentToolAsync(conn, tx, turn.GuidValue("companyId"), turn.GuidValue("agentId"), action, body, ct);
            // Unlike queued tools, these synchronous writes have no retry key.
            if (turn["chatThreadId"] is Guid && (action is "chat_start" or "chat_send"))
                await ExecuteAsync(conn, tx, "UPDATE conversation_turns SET reply_retry_blocked=true WHERE id=$1", [turnId], ct);
            return result;
        }

        if (action == WorkDelegation.Action)
        {
            Require(body.Property("reviewRevisionWorkId").ValueKind == JsonValueKind.Undefined, 400,
                "Revision authorization comes from the review thread.");
            var employee = body.Property("agentId").OptionalId("Employee");
            var role = body.Property("roleId").OptionalId("Worker role");
            Require((employee is null) != (role is null), 400, "Choose one standing employee or temporary worker role.");
            if (role is not null)
            {
                var arguments = body.EnumerateObject().ToDictionary(property => property.Name, property => (object?)property.Value);
                arguments.TryAdd("title", $"Work on issue #{Number(body)}");
                arguments.TryAdd("notifyOnFinish", true);
                body = JsonSerializer.SerializeToElement(arguments, Json);
                action = "start_subagent";
            }
        }

        if (action is "issue_create" or "issue_update" or "start_subagent" or PullRequestPublication.Action or WorkDelegation.Action or PullRequestChanges.Review or PullRequestChanges.Merge or WorkContinuation.Action)
        {
            var operatorRequest = await IsOperatorRequestAsync(conn, tx, turn.GuidValue("originTurnId"), ct);
            if (action == PullRequestChanges.Merge)
            {
                Require(operatorRequest, 403, "Use an authorized operator request to merge a pull request.");
                _ = Repository(body);
                _ = Number(body);
                _ = PullRequestChanges.Head(body.Property("headCommit"));
                return await EnqueueAsync(conn, tx, turn.GuidValue("originTurnId"), action, body, ct);
            }
            if (action == WorkContinuation.Action)
            {
                _ = Repository(body);
                _ = Number(body);
                _ = body.Property("objective").Text("Remaining work", 4500);
                if (!operatorRequest)
                {
                    var scope = await WorkDelegation.LoadAsync(conn, tx, turn.GuidValue("originTurnId"), turn.GuidValue("agentId"), ct);
                    Require(scope is not null && scope["canAct"] is true &&
                        WorkDelegation.Authorizes(scope.JsonValue("scope"), "start_subagent", body), 403,
                        "Continue from an operator request or your authorized handoff for this issue.");
                }
                return await EnqueueAsync(conn, tx, turn.GuidValue("originTurnId"), action, body, ct);
            }
            if (action == PullRequestChanges.Review)
            {
                var repository = Repository(body);
                var number = Number(body);
                _ = PullRequestChanges.Head(body.Property("headCommit"));
                _ = PullRequestChanges.ReviewEvent(body);
                _ = body.Property("body").Text("Review body", 8000);
                Require(operatorRequest || await PullRequestChanges.IsReviewerAsync(conn, tx, turn.GuidValue("originTurnId"),
                    turn.GuidValue("companyId"), turn.GuidValue("agentId"), repository, number, ct),
                    403, "Use an operator request or the AI Studio review thread assigned to you for this pull request.");
                return await EnqueueAsync(conn, tx, turn.GuidValue("originTurnId"), action, body, ct);
            }
            if (action == WorkDelegation.Action)
            {
                _ = body.Property("agentId").OptionalId("Employee") ?? throw new ApiError(400, "Choose a standing agent.");
                _ = Repository(body);
                _ = Number(body);
                _ = body.Property("objective").Text("Objective", 4500);
                _ = body.Property("context").Text("Selected context", 6000, false);
                if (!operatorRequest)
                {
                    var revisionWork = await WorkDelegation.ReviewRevisionWorkAsync(conn, tx, turn, body, ct)
                        ?? throw new ApiError(403, "Use an operator request to delegate work, or return revisions on the linked issue to its owner from the PR review thread.");
                    var arguments = body.EnumerateObject().ToDictionary(p => p.Name, p => (object?)p.Value);
                    arguments.Add("reviewRevisionWorkId", revisionWork);
                    body = JsonSerializer.SerializeToElement(arguments, Json);
                }
                return await EnqueueAsync(conn, tx, turn.GuidValue("originTurnId"), action, body, ct);
            }
            if (!operatorRequest)
            {
                var delegation = await WorkDelegation.LoadAsync(conn, tx, turn.GuidValue("originTurnId"), turn.GuidValue("agentId"), ct);
                Require(delegation is not null && delegation["canAct"] is true &&
                    WorkDelegation.Authorizes(delegation.JsonValue("scope"), action, body),
                    403, "Use an operator request or a work handoff for this linked issue.");
            }
        }

        if (action == "pr_unwatch")
            return await PullRequestWatches.StopAsync(conn, tx, turnId, Id(body.Property("watchId").Text("PR watch ID")), ct);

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
            case RepositorySourceRequest.Action:
                _ = Repository(body);
                _ = RepositorySourceRequest.Parse(body);
                break;
            case PullRequestPublication.Action:
                Require(body.Property("workerId").ValueKind == JsonValueKind.Undefined &&
                    body.Property("runId").ValueKind == JsonValueKind.Undefined &&
                    body.Property("authorId").ValueKind == JsonValueKind.Undefined &&
                    body.Property("ownerId").ValueKind == JsonValueKind.Undefined, 400, "Worker and run identity come from the execution run.");
                await PullRequestPublication.ValidateReviewerAsync(conn, tx, turn.GuidValue("companyId"), PullRequestPublication.Parse(body), ct);
                break;
            case PullRequestChanges.Files:
                _ = Repository(body);
                _ = Number(body);
                var page = PullRequestChanges.Integer(body.Property("page"), "page", 1,
                    PullRequestChanges.MaximumFiles / PullRequestChanges.PageSize, 1);
                _ = PullRequestChanges.Head(body.Property("headCommit"), required: page > 1);
                break;
            case PullRequestChanges.FileRead:
                _ = Repository(body);
                _ = Number(body);
                _ = PullRequestChanges.ReadFileSelection(body);
                break;
            case "pr_list":
                _ = Repository(body);
                _ = PullRequestFilter(body);
                break;
            case "pr_read":
            case "pr_watch":
                _ = Repository(body);
                _ = Number(body);
                if (action == "pr_read") _ = PullRequestWatches.ReadCursor(body.Property("cursor"));
                else _ = PullRequestWatches.Interval(body);
                break;
            case "issue_create":
                _ = Repository(body);
                _ = IssueFields(body, create: true);
                _ = body.Property("workKey").Text("Work key", 120, false);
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

        return await EnqueueAsync(conn, tx, turn.GuidValue("originTurnId"), action, body, ct);
    }

    internal static async Task<bool> IsOperatorRequestAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid origin, CancellationToken ct) =>
        await OneAsync(conn, tx, """
            SELECT origin.id FROM conversation_turns origin WHERE origin.id=$1 AND (
                EXISTS (SELECT 1 FROM chat_posts p WHERE p.id=origin.chat_post_id AND p.kind='human' AND p.author='operator')
                OR origin.chat_thread_id IS NULL AND EXISTS (
                    SELECT 1 FROM messages m WHERE m.id=ANY(origin.message_ids) AND m.from_type='human' AND m.from_id='operator'
                )
            )
            """, [origin], ct) is not null;

    internal static async Task<object> QueueWorkerPublicationAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> run, Dictionary<string, object?> work, Guid worker, JsonElement body, CancellationToken ct)
    {
        Require(body.GetRawText().Length <= 65000, 400, "The operation arguments are too large.");
        var alias = work.TextValue("repository");
        Require(!string.IsNullOrEmpty(alias), 409, "The run needs a linked work repository.");
        Require(body.Property("repository").ValueKind == JsonValueKind.Undefined, 400, "The execution run supplies the repository.");
        var request = PullRequestPublication.Parse(body, alias);
        await PullRequestPublication.ValidateReviewerAsync(conn, tx, work.GuidValue("companyId"), request, ct);
        var origin = await OneAsync(conn, tx, """
            SELECT origin_turn_id FROM conversation_jobs
            WHERE status='succeeded' AND result->'result'->>'workId'=$1::text
              AND (action='start_subagent' OR action='continue_work' AND result->'result'->>'runId'=$2::text)
            ORDER BY created_at DESC LIMIT 1
            """, [work["id"], run["id"]], ct);
        Require(origin is not null, 409, "Ask the requesting agent to open the PR from an operator-authorized conversation.");
        var arguments = JsonSerializer.SerializeToElement(new
        {
            request.Repository, request.Head, request.Base, request.Title, request.Body,
            reviewer = body.Property("reviewer"), workerId = worker, runId = run["id"], ownerId = work["agentId"],
            authorId = run.JsonValue("workerAssignment").ValueKind == JsonValueKind.Object ? worker : work["agentId"]
        }, Json);
        return await EnqueueAsync(conn, tx, origin!.GuidValue("originTurnId"), PullRequestPublication.Action, arguments, ct,
            publishingRun: run.GuidValue("id"));
    }

    private static async Task<object> EnqueueAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid origin,
        string action, JsonElement body, CancellationToken ct, Guid? publishingRun = null)
    {
        var existing = await OneAsync(conn, tx, """
            SELECT id,status FROM conversation_jobs
            WHERE origin_turn_id=$1 AND action=$2 AND fingerprint=md5(($3::jsonb)::text)
            """, [origin, action, body], ct);
        if (existing is not null) return existing;
        var isRead = BackgroundReads.Contains(action, StringComparer.Ordinal);
        var limit = isRead ? 64 : 16;
        Require(await OneAsync(conn, tx, """
            SELECT id FROM conversation_jobs WHERE origin_turn_id=$1 AND action NOT IN ('pr_changed','work_finished')
              AND (action=ANY($2::text[]))=$3
              AND CASE WHEN $5::uuid IS NULL THEN NOT (action='pr_create' AND arguments ? 'runId')
                  ELSE action='pr_create' AND arguments->>'runId'=$5::uuid::text END
            OFFSET $4 LIMIT 1
            """, [origin, BackgroundReads, isRead, limit - 1, publishingRun], ct) is null,
            429, $"This request reached its limit of {limit} background {(isRead ? "reads" : "actions")}.");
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
            if (job.TextValue("priorStatus") == "running" && action == PullRequestChanges.Review)
                throw new ApiError(409, "The prior review submission was interrupted. Check existing GitHub reviews before retrying.");
            object? result = null;
            if (action == "start_subagent")
            {
                var hasIssue = arguments.Property("number").ValueKind != JsonValueKind.Undefined;
                var reference = arguments.Property("repository").Text("Repository", 300, false);
                var source = hasIssue || reference.Contains('/') ? await ResolveAsync(job, arguments, timeout.Token) : null;
                var issue = hasIssue
                    ? await ReadConnectedIssueAsync(source!.TrackerRepository, Number(arguments), timeout.Token) : null;
                result = new WorkerSource(issue, source?.Alias);
            }
            else
                result = await ExecuteIssueAsync(job, action, arguments, timeout.Token);
            await CompleteAsync(job, result, null, ct);
        }
        catch (ApiError error) { await CompleteAsync(job, null, error.Message, ct); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            await CompleteAsync(job, null, "The operation took too long. For an issue change, check GitHub before retrying.", ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            Console.Error.WriteLine($"Conversation job {job["id"]}: {error.Message}");
            await CompleteAsync(job, null, "The operation could not complete. For an issue change, check GitHub before retrying.", ct);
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
            return await issueBrowser.ReadAsync(company, JsonSerializer.SerializeToElement(filters), ct, compact: true);
        }

        var source = await ResolveAsync(job, arguments, ct);
        var repository = source.TrackerRepository;
        if (action == RepositorySourceRequest.Action)
            return await tracker.ReadRepositorySourceAsync(repository, RepositorySourceRequest.Parse(arguments), ct);
        if (action == WorkContinuation.Action)
        {
            var tracked = await ReadConnectedIssueAsync(repository, Number(arguments), ct);
            Require(tracked.State == "open", 409, "The GitHub issue must be open to continue work.");
            return new WorkContinuation.Target(tracked, source.Alias);
        }
        if (action == WorkDelegation.Action)
        {
            var delegatedIssue = await ReadConnectedIssueAsync(repository, Number(arguments), ct);
            Require(delegatedIssue.State == "open", 409, "Choose an open issue to delegate.");
            return delegatedIssue;
        }
        if (action == PullRequestPublication.Action)
        {
            var request = PullRequestPublication.Parse(arguments);
            await using var conn = await database.OpenConnectionAsync(ct);
            await PullRequestPublication.ValidateReviewerAsync(conn, null, company, request, ct);
            if (request.ReviewerAgentId is Guid reviewer)
            {
                var submitter = job.GuidValue("agentId");
                var author = arguments.Property("authorId").OptionalId("Author") ??
                    arguments.Property("ownerId").OptionalId("Work owner") ?? submitter;
                Require(reviewer != author && reviewer != (arguments.Property("workerId").OptionalId("Worker") ?? submitter),
                    409, "Choose a different AI Studio agent to review the work.");
            }
            if (arguments.Property("runId").OptionalId("Run") is Guid run)
                Require(await OneAsync(conn, null, """
                    SELECT id FROM runs WHERE id=$1 AND status IN ('running','succeeded') AND NOT cancel_requested
                    """, [run], ct) is not null, 409, "The requesting execution run was canceled or failed.");
            return await PullRequestPublication.OpenAsync(publicationTracker, pullRequests, source, request,
                arguments.Property("workerId").OptionalId("Worker"), ct);
        }
        if (action == PullRequestChanges.Files)
            return await publicationTracker.ReadFilesAsync(repository, Number(arguments),
                PullRequestChanges.Integer(arguments.Property("page"), "page", 1, PullRequestChanges.MaximumFiles / PullRequestChanges.PageSize, 1),
                PullRequestChanges.Head(arguments.Property("headCommit"), required: false), ct);
        if (action == PullRequestChanges.FileRead)
        {
            var selection = PullRequestChanges.ReadFileSelection(arguments);
            return await publicationTracker.ReadChangedFileAsync(repository, Number(arguments), selection.FileIndex,
                selection.Head, selection.Offset, ct);
        }
        if (action == PullRequestChanges.Review)
        {
            await using var conn = await database.OpenConnectionAsync(ct);
            var pullNumber = Number(arguments);
            var decision = PullRequestChanges.ReviewEvent(arguments);
            var independentReviewer = await PullRequestChanges.IsReviewerAsync(conn, null, job.GuidValue("originTurnId"),
                company, job.GuidValue("agentId"), repository, pullNumber, ct, anyThread: true);
            if (decision == "approve" && !independentReviewer)
                Require(await OneAsync(conn, null, """
                    SELECT publication.id FROM conversation_jobs publication
                    JOIN conversation_turns submission ON submission.id=publication.origin_turn_id
                    JOIN agents author ON author.id=submission.agent_id AND author.company_id=$1
                    WHERE publication.action='pr_create' AND publication.status='succeeded'
                      AND lower(publication.result->'result'->'pullRequest'->>'url')=$2
                    LIMIT 1
                    """, [company, $"https://github.com/{repository}/pull/{pullNumber}".ToLowerInvariant()], ct) is null, 409,
                    "This pull request requires an assigned AI Studio reviewer distinct from the submitter and work owner.");
            return await publicationTracker.SubmitReviewAsync(repository, pullNumber,
                PullRequestChanges.Head(arguments.Property("headCommit"))!, decision,
                arguments.Property("body").Text("Review body", 8000), independentReviewer, ct);
        }
        if (action == PullRequestChanges.Merge)
        {
            var pullNumber = Number(arguments);
            var head = PullRequestChanges.Head(arguments.Property("headCommit"))!;
            await using var conn = await database.OpenConnectionAsync(ct);
            var url = $"https://github.com/{repository}/pull/{pullNumber}";
            var review = await PullRequestChanges.ReadStudioReviewAsync(conn, company, url, head, ct);
            Require(review?.TextValue("decision") == "approve", 409,
                "The current commit needs an approval from the assigned AI Studio reviewer before merging.");
            await PullRequestVerification.RequirePassAsync(conn, company, url, head, ct);
            return await publicationTracker.MergePullRequestAsync(repository, pullNumber, head, ct);
        }
        if (action == "pr_list")
        {
            var filter = PullRequestFilter(arguments);
            return await publicationTracker.ListPullRequestsAsync(repository, filter.Status, filter.Head, filter.Page, ct);
        }
        if (action == "pr_read")
        {
            var page = await pullRequests.ReadAsync(repository, Number(arguments),
                PullRequestWatches.ReadCursor(arguments.Property("cursor")), ct);
            await using var conn = await database.OpenConnectionAsync(ct);
            var studioReview = await PullRequestChanges.ReadStudioReviewAsync(conn, company, page.PullRequest.Url,
                page.PullRequest.HeadCommit, ct);
            return PullRequestWatches.Describe(page, studioReview);
        }
        if (action == "pr_watch")
            return new WatchSource(await pullRequests.ObserveAsync(repository, Number(arguments), ct), source.Alias);
        if (action == "issue_create")
        {
            var fields = IssueFields(arguments, create: true);
            var prior = await FindOpenedIssueAsync(job, repository, fields.Property("title").GetString()!,
                arguments.Property("workKey").Optional(), ct);
            if (prior is not null) return prior;
            try { return await tracker.CreateIssueAsync(repository, fields, ct); }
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

    private async Task<object?> FindOpenedIssueAsync(Dictionary<string, object?> job, string repository, string title,
        string? workKey, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var prior = await OneAsync(conn, null, """
            SELECT earlier.result->'result'->>'number' AS number,
                   $4 IS NOT NULL AND lower(earlier.arguments->>'workKey')=lower($4) AS same_key
            FROM conversation_turns current_turn
            JOIN conversation_turns prior_turn ON prior_turn.chat_thread_id=current_turn.chat_thread_id
            JOIN conversation_jobs earlier ON earlier.origin_turn_id=prior_turn.id
            WHERE current_turn.id=$1 AND earlier.action='issue_create' AND earlier.status='succeeded'
              AND (lower(earlier.result->'result'->>'title')=lower($2) OR lower(earlier.arguments->>'workKey')=lower($4))
              AND left(lower(earlier.result->'result'->>'url'),length($3))=$3
            ORDER BY same_key DESC NULLS LAST,earlier.created_at DESC LIMIT 1
            """, [job["originTurnId"], title, $"https://github.com/{repository.ToLowerInvariant()}/issues/", workKey], ct);
        if (!int.TryParse(prior?.TextValue("number"), out var number)) return null;
        var issue = await ReadConnectedIssueAsync(repository, number, ct);
        if (issue.State != "open" ||
            prior!["sameKey"] is not true && !string.Equals(issue.Title, title, StringComparison.OrdinalIgnoreCase)) return null;
        return new { number, issue.Url, issue.Title, issue.State, issue.Labels, issue.Assignees, alreadyExists = true };
    }

    private async Task CompleteAsync(Dictionary<string, object?> job, object? result, string? error, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var id = job.GuidValue("id");
        if (await OneAsync(conn, tx, "SELECT id FROM conversation_jobs WHERE id=$1 AND lease_token=$2 FOR UPDATE",
                [id, job["leaseToken"]], ct) is null) return;
        if (error is null && job.TextValue("action") == WorkDelegation.Action)
            result = await WorkDelegation.SendAsync(conn, tx, job, job.JsonValue("arguments"), (TrackedIssue)result!, ct);

        if (result is WorkContinuation.Target target)
            result = await WorkContinuation.QueueAsync(conn, tx, job, target, ct);

        if (result is WorkerSource worker)
            result = await StartSubagentAsync(conn, tx, job, worker, ct);

        if (result is PullRequestPublication.Publication publication)
            result = await PullRequestPublication.FinishAsync(conn, tx, job, publication, ct);

        if (result is WatchSource watch)
        {
            var arguments = job.JsonValue("arguments");
            result = await PullRequestWatches.StartAsync(conn, tx, job, watch.Alias, watch.Observation,
                PullRequestWatches.Interval(arguments), ct);
        }

        if (result is SubmittedPullRequestReview review)
        {
            var company = job.GuidValue("companyId");
            var team = await ActivityIntegrations.AgentTeamAsync(conn, tx, company, job.GuidValue("agentId"), ct);
            var ownerNotified = await WorkDelegation.RelayReviewFeedbackAsync(conn, tx, job, review, ct);
            result = new { review.Url, review.State, review.HeadCommit, review.RequestedDecision,
                review.SubmittedDecision, review.FallbackReason, review.StudioDecision, ownerNotified,
                reviewerAgentId = job["agentId"], prUrl = review.Url.Split('#', 2)[0] };
            var evidence = JsonSerializer.SerializeToElement(result, Json);
            var activity = await ActivityEngine.CreateAsync(conn, tx, company, team, ActivityEngine.PullRequestReview,
                new ActivityEngine.Subject(review.StudioDecision == "approve" ? "Pull request approved in AI Studio" :
                    $"Pull request review submitted · {review.State.ToLowerInvariant().Replace('_', ' ')}",
                    review.Url, evidence, JsonSerializer.SerializeToElement(new { })), "pull-request-review-submission", id, ct);
            await ActivityEngine.StateAsync(conn, tx, activity, "succeeded", evidence, ct);
        }
        if (result is MergedPullRequest merge)
        {
            var company = job.GuidValue("companyId");
            await PullRequestVerification.CompleteMergedWorkAsync(conn, tx, company, merge, ct);
            if (!merge.AlreadyMerged)
            {
                var team = await ActivityIntegrations.AgentTeamAsync(conn, tx, company, job.GuidValue("agentId"), ct);
                var evidence = JsonSerializer.SerializeToElement(merge, Json);
                var activity = await ActivityEngine.CreateAsync(conn, tx, company, team, ActivityEngine.PullRequestUpdate,
                    new ActivityEngine.Subject("Pull request merged", merge.Url, evidence, JsonSerializer.SerializeToElement(new { })),
                    "pull-request-merge", id, ct);
                await ActivityEngine.StateAsync(conn, tx, activity, "succeeded", evidence, ct);
            }
        }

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
                AND studio_runner_profile_available(runner.profiles,route.profile_id,true)
            ON CONFLICT DO NOTHING
            """, [agent], ct);

    private async Task<object> StartSubagentAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> job, WorkerSource source, CancellationToken ct)
    {
        var body = job.JsonValue("arguments");
        var company = job.GuidValue("companyId");
        var agent = job.GuidValue("agentId");
        var runnerId = job.GuidValue("runnerId");
        var alias = source.Alias ?? body.Property("repository").Text("Repository", 300, false);
        var issue = source.Issue;
        var profile = job.TextValue("profileId")!;
        var runner = await OneAsync(conn, tx, """
            SELECT profiles,repositories FROM runners WHERE id=$1 AND company_id=$2 AND revoked_at IS NULL
            """, [runnerId, company], ct);
        Require(runner is not null && runner.JsonValue("profiles").EnumerateArray().Any(p => p.Property("id").Optional() == profile && Relay.ModelRouting.IsRunnable(p)),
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
                WHERE work.status IN ('todo','blocked','canceled','review') AND (work.agent_id IS NULL OR work.agent_id=$9)
                  AND (work.status<>'review' OR work.agent_id=$9) AND (work.repository IS NULL OR work.repository=$4)
                RETURNING *
                """, [company, issue.Title, issue.Body, alias, tracker.Name, issue.Id, issue.Url, issue.State, agent], ct))
                ?? await FindActiveWorkAsync(conn, tx, company, agent, alias, issue, ct);
            if (work.GetValueOrDefault("activeRunId") is Guid active)
                return new { workId = work["id"], runId = active, workerId = work["activeWorkerId"],
                    issue = issue.Url, status = work.TextValue("activeRunStatus"), alreadyActive = true };
        }
        var handoff = await WorkDelegation.LoadAsync(conn, tx, job.GuidValue("originTurnId"), agent, ct);
        var delegatedContinuation = handoff?.JsonValue("scope").Property("transferredWorkId").OptionalId("Prior work") == work.GuidValue("id");
        Guid? priorRunId = null;
        if (work.TextValue("status") == "review")
        {
            var previous = await OneAsync(conn, tx, """
                SELECT id,worker_assignment FROM runs WHERE work_id=$1 AND status='succeeded'
                ORDER BY created_at DESC,id DESC LIMIT 1
                """, [work["id"]], ct) ?? throw new ApiError(409, "The prior run is unavailable for continuation.");
            priorRunId = previous.GuidValue("id");
            var priorAssignment = previous.JsonValue("workerAssignment");
            var savedAssignment = priorAssignment.ValueKind == JsonValueKind.Object
                ? priorAssignment.Deserialize<StudioApi.WorkerAssignment>() : null;
            Require(assignment is null || savedAssignment == assignment ||
                delegatedContinuation && savedAssignment?.RoleId == assignment.RoleId && savedAssignment.TeamId == assignment.TeamId,
                409, "Continue this run with its prior worker role and team.");
        }
        var run = (Dictionary<string, object?>)(await StudioApi.EnqueueAsync(conn, tx, work.GuidValue("id"), runnerId, profile, true, ct, brief, assignment, preserveDelegatedCheckpoint: delegatedContinuation))!;
        if (priorRunId is Guid prior)
        {
            var review = await ActivityEngine.FindBoundAsync(conn, tx, ActivityEngine.RunReview, prior, ct);
            if (review is not null)
                await ActivityEngine.StateAsync(conn, tx, review, "canceled", new { continuedByRunId = run["id"] }, ct);
        }
        return new { workId = work["id"], runId = run["id"], workerId = run["workerAgentId"],
            role = assignment?.RoleName, issue = issue?.Url, status = "queued", continuedFromRunId = priorRunId };
    }

    private async Task<Dictionary<string, object?>> FindActiveWorkAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid company, Guid agent, string alias, TrackedIssue issue, CancellationToken ct) =>
        await OneAsync(conn, tx, """
            SELECT w.id,r.id AS active_run_id,r.worker_agent_id AS active_worker_id,r.status AS active_run_status
            FROM work w JOIN runs r ON r.work_id=w.id AND r.status IN ('queued','running')
            WHERE w.company_id=$1 AND w.tracker=$2 AND w.tracker_id=$3 AND w.agent_id=$4 AND w.repository=$5
            """, [company, tracker.Name, issue.Id, agent, alias], ct)
        ?? throw new ApiError(409, "This issue is complete, assigned elsewhere, or mapped to another repository in AI Studio.");

    private async Task<TrackedIssue> ReadConnectedIssueAsync(string repository, int number, CancellationToken ct)
    {
        var issue = await tracker.ReadIssueAsync(repository, number, ct);
        Require(string.Equals(issue.Url.TrimEnd('/'), $"https://github.com/{repository}/issues/{number}", StringComparison.OrdinalIgnoreCase),
            409, "GitHub redirected this issue. Use its current connected repository and issue number.");
        return issue;
    }

    private async Task<IssueBrowser.Repository> ResolveAsync(Dictionary<string, object?> job, JsonElement body, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var reference = Repository(body);
        var repositories = await issueBrowser.RepositoriesAsync(conn, job.GuidValue("companyId"), ct, reference);
        var repository = repositories.FirstOrDefault() ?? throw IssueBrowser.RepositoryUnavailable(reference);
        if (job.TextValue("action") is "issue_update" or "start_subagent" or PullRequestPublication.Action)
        {
            var delegation = await WorkDelegation.LoadAsync(conn, null, job.GuidValue("originTurnId"), job.GuidValue("agentId"), ct);
            Require(delegation is null || delegation["canAct"] is true, 409, "This issue is now owned by another agent.");
            Require(delegation is null || repository.TrackerRepository.Equals(
                delegation.JsonValue("scope").Property("github").Optional(), StringComparison.OrdinalIgnoreCase),
                409, "The delegated issue's GitHub repository mapping changed.");
        }
        return repository;
    }

    private static async Task<object> WorkStatusAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        Guid caller, JsonElement body, CancellationToken ct)
    {
        var reference = Repository(body);
        var number = Number(body);
        var qualified = reference.Contains('/') ? GitHubWorkTracker.RepositoryName(reference) : null;
        var work = await OneAsync(conn, tx, """
            SELECT w.id AS work_id,w.title,w.status AS work_status,w.tracker_url AS issue,
                owner.name AS owner,owner.id AS owner_id, handoff.thread_id AS handoff_thread_id,
                run.id AS run_id,run.status AS run_status,worker.name AS worker,
                run.created_at AS queued_at,run.error,COALESCE(NULLIF(run.result,''),run.checkpoint->>'handoff') AS summary
            FROM work w
            LEFT JOIN agents owner ON owner.id=w.agent_id
            LEFT JOIN LATERAL (
                SELECT r.id,r.status,r.worker_agent_id,r.created_at,r.error,r.result,r.checkpoint FROM runs r
                WHERE r.work_id=w.id ORDER BY r.created_at DESC,r.id DESC LIMIT 1
            ) run ON true
            LEFT JOIN agents worker ON worker.id=run.worker_agent_id
            LEFT JOIN LATERAL (
                SELECT p.thread_id FROM chat_posts p
                JOIN chat_threads t ON t.id=p.thread_id AND t.company_id=w.company_id
                JOIN chat_members m ON m.thread_id=t.id AND m.kind='agent' AND m.participant=$5::uuid::text
                WHERE p.work_delegation->>'recipient'=w.agent_id::text
                  AND lower(w.tracker_url)=lower('https://github.com/' || (p.work_delegation->>'github')
                      || '/issues/' || (p.work_delegation->>'number'))
                ORDER BY p.created_at DESC,p.id DESC LIMIT 1
            ) handoff ON true
            WHERE w.company_id=$1 AND w.tracker='github'
              AND ($2::text IS NOT NULL AND lower(w.tracker_url)=lower('https://github.com/'||$2||'/issues/'||$4::text)
                   OR $2::text IS NULL AND w.repository=$3 AND w.tracker_url LIKE '%/issues/'||$4::text)
            ORDER BY run.created_at DESC NULLS LAST,w.id LIMIT 1
            """, [company, qualified, reference, number, caller], ct);
        if (work is null) return new { found = false, repository = reference, number };
        work["found"] = true;
        work["summary"] = work.TextValue("summary") is string summary ? Clip(summary, 4000) : null;
        return work;
    }

    private static (string Status, string? Head, int Page) PullRequestFilter(JsonElement body)
    {
        var status = body.Property("status").Optional() is null ? "open" : body.Property("status").Choice("PR status", "open", "closed", "all");
        var head = body.Property("head").Text("Head branch", 1024, false);
        var pageValue = body.Property("page");
        if (pageValue.ValueKind == JsonValueKind.Undefined) return (status, head.Length == 0 ? null : head, 1);
        Require(pageValue.ValueKind == JsonValueKind.Number && pageValue.TryGetInt32(out _) &&
            pageValue.GetInt32() is >= 1 and < int.MaxValue, 400, "Choose a positive PR page number.");
        return (status, head.Length == 0 ? null : head, pageValue.GetInt32());
    }

    private static string Repository(JsonElement body) => body.Property("repository").Text("Repository", 300);
    private static int Number(JsonElement body) =>
        body.Property("number") is { ValueKind: JsonValueKind.Number } number && number.TryGetInt32(out var value) && value > 0
            ? value : throw new ApiError(400, "Choose a positive GitHub issue or pull request number.");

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
