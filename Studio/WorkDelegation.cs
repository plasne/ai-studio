using System.Globalization;
using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class WorkDelegation
{
    internal const string Action = "delegate_work";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private const string HandoffScope = """
        SELECT p.work_delegation AS scope FROM chat_posts p
        WHERE p.thread_id=origin_post.thread_id
          AND (p.created_at,p.id)<=(origin_post.created_at,origin_post.id)
          AND p.work_delegation->>'recipient'=origin_turn.agent_id::text
        ORDER BY p.created_at DESC,p.id DESC LIMIT 1
        """;

    internal static async Task<Guid?> ReviewRevisionWorkAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> turn, JsonElement body, CancellationToken ct)
    {
        var recipient = Id(body.Property("agentId").Optional(), "Employee");
        if (recipient == turn.GuidValue("agentId")) return null;
        var repository = body.Property("repository").Text("Repository", 300);
        var github = repository.Contains('/') ? GitHubWorkTracker.RepositoryName(repository) : null;
        var result = await OneAsync(conn, tx, $"""
            SELECT w.id FROM conversation_turns review
            JOIN chat_threads thread ON thread.id=review.chat_thread_id AND thread.company_id=$2
            JOIN conversation_jobs publication ON publication.status='succeeded' AND publication.action='pr_create'
                AND publication.result->'result'->>'reviewThread'=thread.id::text
                AND publication.result->'result'->>'reviewerAgentId'=review.agent_id::text
            JOIN conversation_turns origin_turn ON origin_turn.id=publication.origin_turn_id
                AND COALESCE(publication.arguments->>'ownerId',origin_turn.agent_id::text)=$3::uuid::text
            LEFT JOIN chat_posts origin_post ON origin_post.id=origin_turn.chat_post_id
            LEFT JOIN LATERAL ({HandoffScope}) request ON true
            JOIN company_work_repositories repo ON repo.company_id=thread.company_id
                AND (repo.alias=$4 OR lower(repo.tracker_repository)=$5)
                AND (repo.alias=publication.arguments->>'repository'
                    OR lower(repo.tracker_repository)=lower(publication.arguments->>'repository'))
            JOIN work w ON w.company_id=thread.company_id AND w.repository=repo.alias
                AND w.agent_id=$3 AND w.status<>'done' AND w.tracker='github'
                AND lower(w.tracker_url)=lower('https://github.com/' || repo.tracker_repository || '/issues/' || $6::int::text)
            WHERE review.id=$1 AND (
                request.scope @> jsonb_build_object('recipient',$3::uuid,'repository',repo.alias,
                    'github',repo.tracker_repository,'number',$6::int)
                OR EXISTS (
                    SELECT 1 FROM runs r JOIN conversation_jobs dispatch ON dispatch.origin_turn_id=origin_turn.id
                        AND dispatch.action IN ('start_subagent','continue_work') AND dispatch.status='succeeded'
                        AND dispatch.result->'result'->>'workId'=r.work_id::text
                    WHERE r.id::text=publication.arguments->>'runId' AND r.work_id=w.id
                        AND r.worker_agent_id::text=publication.arguments->>'workerId'
                )
            )
            LIMIT 1
            """, [turn["originTurnId"], turn["companyId"], recipient, repository, github, PositiveNumber(body)], ct);
        return result?.GuidValue("id");
    }

    internal static async Task<bool> RelayReviewFeedbackAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> job, SubmittedPullRequestReview review, CancellationToken ct)
    {
        if (review.RequestedDecision != "request_changes") return false;
        var reviewer = job.GuidValue("agentId");
        var company = job.GuidValue("companyId");
        var prUrl = review.Url.Split('#', 2)[0];
        var target = await OneAsync(conn, tx, """
            SELECT thread.id AS thread_id, w.id AS work_id, w.agent_id AS owner_id, w.tracker_url,
                repo.alias, repo.tracker_repository
            FROM conversation_jobs publication
            JOIN chat_threads thread ON thread.id::text=publication.result->'result'->>'reviewThread' AND thread.company_id=$2
            JOIN runs r ON r.id::text=publication.arguments->>'runId'
                AND r.worker_agent_id::text=publication.arguments->>'workerId'
            JOIN work w ON w.id=r.work_id AND w.company_id=thread.company_id AND w.tracker='github'
                AND w.agent_id::text=publication.arguments->>'ownerId' AND w.status<>'done'
            JOIN company_work_repositories repo ON repo.company_id=w.company_id AND repo.alias=w.repository
            WHERE publication.action='pr_create' AND publication.status='succeeded'
                AND publication.result->'result'->'pullRequest'->>'url'=$1
                AND publication.result->'result'->>'reviewerAgentId'=$3::uuid::text AND w.agent_id<>$3
            ORDER BY publication.created_at DESC LIMIT 1
            """, [prUrl, company, reviewer], ct);
        if (target is null || !int.TryParse(target.TextValue("trackerUrl")?.Split('/').LastOrDefault(), out var issueNumber))
            return false;
        var owner = target.GuidValue("ownerId");
        var posted = await ChatApi.RequestAgentAsync(conn, tx, company, reviewer, reviewer, owner, "Pull request review feedback",
            $"Changes were requested on {prUrl} at commit {review.HeadCommit}. Read the feedback at {review.Url} and continue the linked issue {target.TextValue("trackerUrl")}. Keep the discussion on the pull request.",
            ct, target.GuidValue("threadId"));
        var scope = JsonSerializer.SerializeToElement(new
        {
            originTurnId = job.GuidValue("originTurnId"), recipient = owner, repository = target["alias"],
            github = target["trackerRepository"], number = issueNumber,
            transferredWorkId = target["workId"], revisionOnly = true
        }, Json);
        await ExecuteAsync(conn, tx, "UPDATE chat_posts SET work_delegation=$2 WHERE id=$1", [posted.Post, scope], ct);
        return true;
    }

    internal static async Task<object> SendAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> turn, JsonElement body, TrackedIssue issue, CancellationToken ct)
    {
        var company = turn.GuidValue("companyId");
        var sender = turn.GuidValue("agentId");
        var origin = turn.GuidValue("originTurnId");
        var recipient = Id(body.Property("agentId").Optional(), "Employee");
        Require(recipient != sender, 400, "Choose another standing agent as the employee who will own this work.");
        var employee = await OneAsync(conn, tx, """
            SELECT id,name FROM agents WHERE company_id=$1 AND id=$2 AND NOT execution_worker
            """, [company, recipient], ct) ?? throw new ApiError(404, "Choose a standing agent in this company.");
        var reference = body.Property("repository").Text("Repository", 300);
        var qualified = reference.Contains('/') ? GitHubWorkTracker.RepositoryName(reference) : null;
        var repository = await OneAsync(conn, tx, """
            SELECT alias,tracker_repository FROM company_work_repositories WHERE company_id=$1 AND tracker_repository IS NOT NULL
              AND (alias=$2 OR lower(tracker_repository)=$3) ORDER BY alias LIMIT 1
            """, [company, reference, qualified], ct) ?? throw IssueBrowser.RepositoryUnavailable(reference);
        var alias = repository.TextValue("alias")!;
        var github = repository.TextValue("trackerRepository")!;
        var number = PositiveNumber(body);
        var objective = body.Property("objective").Text("Objective", 4500);
        var context = body.Property("context").Text("Selected context", 6000, false);
        var url = $"https://github.com/{github}/issues/{number}";
        var existing = await OneAsync(conn, tx, """
            SELECT p.thread_id FROM chat_posts p JOIN chat_threads t ON t.id=p.thread_id
            WHERE t.company_id=$1 AND p.work_delegation @> $2::jsonb LIMIT 1
            """, [company, JsonSerializer.SerializeToElement(new { originTurnId = origin, recipient, repository = alias, number }, Json)], ct);
        if (existing is not null)
            return new { threadId = existing["threadId"], agentId = recipient, issue = url, status = "already_delegated" };

        var revisionWork = body.Property("reviewRevisionWorkId").OptionalId("Revision work");
        if (revisionWork is not null)
            Require(revisionWork == await ReviewRevisionWorkAsync(conn, tx, turn, body, ct), 409,
                "The linked work is no longer available for revision by this employee.");
        var workId = revisionWork;
        if (workId is null)
        {
            var work = await OneAsync(conn, tx, """
                INSERT INTO work(company_id,kind,title,description,repository,tracker,tracker_id,tracker_url,tracker_state,agent_id)
                VALUES($1,'issue',$2,$3,$4,'github',$5,$6,$7,$8)
                ON CONFLICT(company_id,tracker,tracker_id) DO UPDATE SET agent_id=EXCLUDED.agent_id
                WHERE work.agent_id=EXCLUDED.agent_id OR
                  (work.status IN ('todo','blocked','canceled','review') AND (work.agent_id IS NULL OR work.agent_id=$9))
                RETURNING id
                """, [company, issue.Title, issue.Body, alias, issue.Id, issue.Url, issue.State, recipient, sender], ct)
                ?? throw new ApiError(409, "Another owner already has this issue or its run is active.");
            workId = work.GuidValue("id");
        }
        var title = revisionWork is null ? $"Work handoff · {alias} #{number}" : $"Review revisions · {alias} #{number}";
        var message = revisionWork is null ? $"Please own this work on {url}. Use repository alias {alias} and issue number {number}.\n\n{objective}"
            : $"Please continue the existing work on {url} to address the review revisions. Use repository alias {alias} and issue number {number}.\n\n{objective}";
        if (context.Length > 0) message += $"\n\nContext\n{context}";
        var posted = await ChatApi.RequestAgentAsync(conn, tx, company, sender, sender, recipient, title, message, ct);
        var scope = JsonSerializer.SerializeToElement(new
        {
            originTurnId = origin, recipient, repository = alias, github, number,
            transferredWorkId = workId,
            revisionOnly = revisionWork is not null
        }, Json);
        await ExecuteAsync(conn, tx, "UPDATE chat_posts SET work_delegation=$2 WHERE id=$1", [posted.Post, scope], ct);
        return new { threadId = posted.Thread, workId, agentId = recipient, agentName = employee.TextValue("name"), issue = url, status = "delegated" };
    }

    internal static Task<Dictionary<string, object?>?> LoadAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid origin,
        Guid agent, CancellationToken ct) => OneAsync(conn, tx, $"""
            SELECT handoff.scope, NOT EXISTS (
                SELECT 1 FROM work w
                WHERE w.company_id=t.company_id AND w.tracker='github' AND w.agent_id IS NOT NULL
                  AND w.agent_id<>origin_turn.agent_id AND (
                      w.id::text=handoff.scope->>'transferredWorkId'
                      OR lower(w.tracker_url)=lower('https://github.com/' || (handoff.scope->>'github')
                          || '/issues/' || (handoff.scope->>'number'))
                  )
            ) AS can_act
            FROM conversation_turns origin_turn
            JOIN chat_posts origin_post ON origin_post.id=origin_turn.chat_post_id
            JOIN chat_threads t ON t.id=origin_post.thread_id AND t.id=origin_turn.chat_thread_id
            JOIN LATERAL ({HandoffScope}) handoff ON true
            WHERE origin_turn.id=$1 AND origin_turn.agent_id=$2
            """, [origin, agent], ct);

    internal static bool Authorizes(JsonElement scope, string action, JsonElement body)
    {
        if (scope.Property("revisionOnly").ValueKind == JsonValueKind.True && action != "start_subagent") return false;
        var repository = body.Property("repository").Optional();
        var alias = scope.Property("repository").Optional();
        var github = scope.Property("github").Optional();
        if (repository is null || !repository.Equals(alias, StringComparison.Ordinal) &&
            !repository.Equals(github, StringComparison.OrdinalIgnoreCase)) return false;
        var number = scope.GetProperty("number").GetInt32();
        if (action is "start_subagent" or "issue_update") return PositiveNumber(body) == number;
        if (action == PullRequestPublication.Action)
        {
            var issueUrl = $"https://github.com/{github}/issues/{number.ToString(CultureInfo.InvariantCulture)}";
            return body.Property("body").Optional()?.Split([' ', '\n', '\r', '\t', '(', ')', '<', '>'],
                StringSplitOptions.RemoveEmptyEntries).Contains(issueUrl, StringComparer.OrdinalIgnoreCase) == true;
        }
        return false;
    }

    private static int PositiveNumber(JsonElement body) =>
        body.Property("number") is { ValueKind: JsonValueKind.Number } value && value.TryGetInt32(out var number) && number > 0
            ? number : throw new ApiError(400, "Choose a positive GitHub issue number.");
}
