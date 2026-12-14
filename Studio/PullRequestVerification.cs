using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class PullRequestVerification
{
    internal const string Action = "pr_report_verification";
    internal const string Source = "pull-request-verification";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static async Task<object> ReportAsync(NpgsqlConnection conn, NpgsqlTransaction tx, IWorkTracker tracker,
        Dictionary<string, object?> run, Dictionary<string, object?> work, Guid worker, JsonElement body, CancellationToken ct)
    {
        var number = PullRequestChanges.Integer(body.Property("number"), "pull request number", 1, int.MaxValue);
        var head = PullRequestChanges.Head(body.Property("headCommit"))!;
        var outcome = body.Property("outcome").Choice("Verification outcome", "pass", "fail");
        var notes = body.Property("evidence").Text("Verification evidence", 8000);
        var company = work.GuidValue("companyId");
        var repository = await OneAsync(conn, tx, """
            SELECT tracker_repository FROM company_work_repositories WHERE company_id=$1 AND alias=$2
            """, [company, work.TextValue("repository")], ct);
        var repositoryName = repository?.TextValue("trackerRepository");
        var issueUrl = work.TextValue("trackerUrl");
        Require(repositoryName is not null && issueUrl is not null &&
            issueUrl.StartsWith($"https://github.com/{repositoryName}/issues/", StringComparison.OrdinalIgnoreCase) &&
            work.TextValue("tracker") == tracker.Name,
            409, "Use a linked GitHub verification issue.");
        var url = $"https://github.com/{repositoryName}/pull/{number}";
        var issue = await tracker.ReadIssueAsync(issueUrl!, ct);
        Require(issue.Id == work.TextValue("trackerId"), 409, "The linked verification issue no longer matches this run.");
        var description = issue.Body;
        var mentionsPull = description.Contains(url, StringComparison.OrdinalIgnoreCase) ||
            Regex.IsMatch(description, $@"\b(?:PR|pull request)\s+#{number}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Require(mentionsPull &&
            description.Contains(head, StringComparison.OrdinalIgnoreCase), 409,
            "The verification issue must identify this pull request and full commit.");
        var publication = await PublicationAsync(conn, tx, company, url, head, ct);
        var assignment = run.JsonValue("workerAssignment");
        var verifier = assignment.ValueKind == JsonValueKind.Object ? assignment.Deserialize<StudioApi.WorkerAssignment>() : null;
        Require(publication is not null && publication["workId"] is Guid submittedWork &&
            submittedWork != work.GuidValue("id") && publication.TextValue("authorId") != worker.ToString("D") &&
            publication["authorRoleId"] is Guid authorRole && verifier is not null && verifier.RoleId != authorRole,
            403, "Use an independent verification run in a different role from the pull request author.");
        var runId = run.GuidValue("id");
        var evidence = JsonSerializer.SerializeToElement(new
        {
            prUrl = url, headCommit = head, outcome, notes, verifierAgentId = worker, issue = work.TextValue("trackerUrl")
        }, Json);
        var activity = await ActivityEngine.FindBoundAsync(conn, tx, Source, runId, ct);
        if (activity is null)
        {
            var team = await ActivityIntegrations.AgentTeamAsync(conn, tx, company, worker, ct);
            activity = await ActivityEngine.CreateAsync(conn, tx, company, team, ActivityEngine.PullRequestReview,
                new ActivityEngine.Subject($"Independent verification for PR #{number}", url, evidence,
                    JsonSerializer.SerializeToElement(new { })), Source, runId, ct);
        }
        else
        {
            Require(activity.JsonValue("evidence").Property("headCommit").Optional() == head &&
                activity.TextValue("reference") == url, 409, "Start a new verification run for a different commit.");
            await ExecuteAsync(conn, tx, "UPDATE activities SET evidence=$2 WHERE id=$1", [activity["id"], evidence], ct);
        }
        await ActivityEngine.StateAsync(conn, tx, activity, outcome == "pass" ? "succeeded" : "failed", evidence, ct);
        return new { url, headCommit = head, outcome, runId, verificationId = activity["id"] };
    }

    internal static async Task RequirePassAsync(NpgsqlConnection conn, Guid company, string url, string head, CancellationToken ct)
    {
        var publication = await PublicationAsync(conn, null, company, url, null, ct);
        if (publication is null) return;
        var verification = await OneAsync(conn, null, """
            SELECT a.evidence->>'outcome' AS outcome,r.status AS run_status FROM activities a
            JOIN runs r ON r.id=a.source_id
            WHERE a.company_id=$1 AND a.source_type=$2 AND lower(a.reference)=lower($3)
              AND a.evidence->>'headCommit'=$4
            ORDER BY a.finished_at DESC,a.id DESC LIMIT 1
            """, [company, Source, url, head], ct);
        Require(verification?.TextValue("outcome") == "pass" && verification.TextValue("runStatus") == "succeeded", 409,
            "This implementation commit needs a completed independent verification pass before merging.");
    }

    internal static async Task CompleteMergedWorkAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        MergedPullRequest merge, CancellationToken ct)
    {
        var ready = await ManyAsync(conn, tx, """
            WITH linked AS (
                SELECT j.arguments->>'runId' AS run_id FROM conversation_jobs j
                WHERE j.action='pr_create' AND j.status='succeeded'
                  AND lower(j.result->'result'->'pullRequest'->>'url')=lower($2)
                  AND j.result->'result'->>'headCommit'=$3
                UNION
                SELECT a.source_id::text FROM activities a WHERE a.company_id=$1 AND a.source_type=$4
                  AND lower(a.reference)=lower($2) AND a.evidence->>'headCommit'=$3
                  AND a.status='succeeded' AND a.evidence->>'outcome'='pass'
            )
            SELECT w.id FROM linked l JOIN runs r ON r.id::text=l.run_id
            JOIN work w ON w.id=r.work_id AND w.company_id=$1 AND w.status='review'
            LEFT JOIN activities gate ON gate.source_type='run-review' AND gate.source_id=r.id
            WHERE r.status='succeeded' AND (gate.id IS NULL OR gate.status='ready')
              AND NOT EXISTS (SELECT 1 FROM runs newer WHERE newer.work_id=w.id AND (newer.created_at,newer.id)>(r.created_at,r.id))
            ORDER BY w.id FOR UPDATE OF w
            """, [company, merge.Url, merge.HeadCommit, Source], ct);
        var note = $"Verified and merged {merge.Url} at {merge.HeadCommit}. GitHub merge commit {merge.MergeCommit}.";
        var review = JsonSerializer.SerializeToElement(new { decision = "approve", note }, Json);
        foreach (var work in ready)
            await StudioApi.WorkActionAsync(conn, tx, work.GuidValue("id"), "review", review, ct);
    }

    private static Task<Dictionary<string, object?>?> PublicationAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid company, string url, string? head, CancellationToken ct) => OneAsync(conn, tx, """
        SELECT j.arguments->>'authorId' AS author_id, j.arguments->>'workerId' AS worker_id, r.work_id,
               author.role_id AS author_role_id
        FROM conversation_jobs j JOIN conversation_turns origin ON origin.id=j.origin_turn_id
        JOIN agents owner ON owner.id=origin.agent_id AND owner.company_id=$1
        LEFT JOIN runs r ON r.id::text=j.arguments->>'runId'
        LEFT JOIN agents author ON author.id::text=j.arguments->>'authorId'
        WHERE j.action='pr_create' AND j.status='succeeded'
          AND j.arguments->>'authorId'=j.arguments->>'workerId'
          AND lower(j.result->'result'->'pullRequest'->>'url')=lower($2)
          AND ($3::text IS NULL OR j.result->'result'->>'headCommit'=$3)
        ORDER BY j.created_at DESC LIMIT 1
        """, [company, url, head], ct);
}
