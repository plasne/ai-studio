using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class WorkContinuation
{
    internal const string Action = "continue_work";
    internal sealed record Target(TrackedIssue Issue, string Alias);

    internal static async Task NotifyFinishedAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runId,
        string state, string summary, string error, CancellationToken ct)
    {
        var job = await OneAsync(conn, tx, """
            SELECT j.origin_turn_id,c.agent_id,w.tracker_url
            FROM conversation_jobs j
            JOIN conversation_turns c ON c.id=j.origin_turn_id
            JOIN runs r ON r.id=$1
            JOIN work w ON w.id=r.work_id
            WHERE (j.action='continue_work' OR j.action='start_subagent' AND j.arguments->>'notifyOnFinish'='true')
                AND j.status='succeeded'
                AND j.result->'result'->>'runId'=$1::uuid::text
                AND COALESCE(j.result->'result'->>'alreadyActive','false')='false'
            ORDER BY j.created_at LIMIT 1
            """, [runId], ct);
        if (job is null) return;
        await ExecuteAsync(conn, tx, """
            INSERT INTO conversation_jobs(origin_turn_id,action,arguments,fingerprint,status,result)
            VALUES ($1,'work_finished','{}'::jsonb,$2,'succeeded',
                jsonb_build_object('action','work_finished','status','succeeded','result',
                    jsonb_build_object('runId',$3::uuid,'runStatus',$4::text,'issue',$5::text,'summary',$6::text,'error',$7::text)
                    || COALESCE((
                        SELECT jsonb_build_object('verification',jsonb_build_object(
                            'prUrl',evidence->>'prUrl','headCommit',evidence->>'headCommit','outcome',evidence->>'outcome'))
                        FROM activities WHERE source_type=$8 AND source_id=$3
                    ),'{}'::jsonb)))
            ON CONFLICT(origin_turn_id,action,fingerprint) DO NOTHING
            """, [job["originTurnId"], runId.ToString("D"), runId, state, job.TextValue("trackerUrl"),
                  ConversationJobs.Clip(summary, 4000), ConversationJobs.Clip(error, 2000),
                  PullRequestVerification.Source], ct);
        await ConversationJobs.QueueResultsAsync(conn, tx, job.GuidValue("agentId"), ct);
    }

    internal static async Task<object> QueueAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> job, Target target, CancellationToken ct)
    {
        var company = job.GuidValue("companyId");
        var caller = job.GuidValue("agentId");
        var args = job.JsonValue("arguments");
        var work = await OneAsync(conn, tx, """
            SELECT * FROM work WHERE company_id=$1 AND tracker='github' AND tracker_id=$2 AND repository=$3 FOR UPDATE
            """, [company, target.Issue.Id, target.Alias], ct)
            ?? throw new ApiError(409, "No tracked work exists for this issue. If it was handed to you, use start_subagent for the first run. Otherwise use delegate_work.");
        Require(work["agentId"] is Guid, 409, "Delegate this work to a standing owner first.");
        var owner = work.GuidValue("agentId");
        if (!await ConversationJobs.IsOperatorRequestAsync(conn, tx, job.GuidValue("originTurnId"), ct))
        {
            var handoff = await WorkDelegation.LoadAsync(conn, tx, job.GuidValue("originTurnId"), caller, ct);
            Require(caller == owner && handoff is not null && handoff["canAct"] is true &&
                WorkDelegation.Authorizes(handoff.JsonValue("scope"), "start_subagent", args), 403,
                "Continue from an operator request or your authorized handoff for this issue.");
        }

        var workId = work.GuidValue("id");
        var previous = await OneAsync(conn, tx, """
            SELECT id,status,worker_agent_id FROM runs WHERE work_id=$1 ORDER BY created_at DESC,id DESC LIMIT 1
            """, [workId], ct);
        if (previous?.TextValue("status") is "running" or "queued")
            return new { workId, ownerId = owner, runId = previous["id"], status = previous["status"], alreadyActive = true };
        Require(work.TextValue("status") is "todo" or "blocked" or "canceled" or "review",
            409, "The current work state does not allow a continuation.");
        var route = await OneAsync(conn, tx, """
            SELECT r.id AS runner_id,c.profile_id FROM agent_chat_routes c
            JOIN runners r ON r.id=c.runner_id AND r.company_id=$2 AND r.revoked_at IS NULL
            WHERE c.id=$1 AND studio_runner_profile_available(r.profiles,c.profile_id,false)
              AND r.repositories ? $3
            """, [owner, company, target.Alias], ct)
            ?? throw new ApiError(409, "The work owner's runner needs a valid profile and the linked repository checkout.");
        var objective = args.Property("objective").Text("Remaining work", 4500);
        var run = (Dictionary<string, object?>)(await StudioApi.EnqueueAsync(conn, tx, workId,
            route.GuidValue("runnerId"), route.TextValue("profileId")!, true, ct, objective))!;
        if (work.TextValue("status") == "review" && previous is not null)
        {
            var review = await ActivityEngine.FindBoundAsync(conn, tx, ActivityEngine.RunReview, previous.GuidValue("id"), ct);
            if (review is not null)
                await ActivityEngine.StateAsync(conn, tx, review, "canceled", new { continuedByRunId = run["id"] }, ct);
        }
        return new { workId, ownerId = owner, runId = run["id"], status = "queued", alreadyActive = false };
    }
}
