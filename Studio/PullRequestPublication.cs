using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static partial class PullRequestPublication
{
    internal const string Action = "pr_create";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    [GeneratedRegex(@"\A[A-Za-z0-9](?:[A-Za-z0-9-]{0,37}[A-Za-z0-9])?\z", RegexOptions.CultureInvariant)]
    private static partial Regex GitHubLogin();

    internal sealed record Request(string Repository, string Head, string Base, string Title, string Body,
        Guid? ReviewerAgentId, string? ReviewerGitHubLogin);
    internal sealed record Publication(PublishedPullRequest PullRequest, IssueBrowser.Repository Source, Request Details,
        PullRequestWatches.Observation? Watch, string? ReviewError, Guid? WorkerId, string? HeadCommit);

    internal static Request Parse(JsonElement body, string? repository = null)
    {
        var reviewer = body.Property("reviewer");
        Require(reviewer.ValueKind == JsonValueKind.Object, 400, "Choose a reviewer before opening the pull request.");
        var type = reviewer.Property("type").Choice("Reviewer type", "agent", "human");
        var id = reviewer.Property("id").Text("Reviewer ID", 100);
        if (type == "human")
            Require(GitHubLogin().IsMatch(id), 400, "Provide the human reviewer's GitHub login.");
        var head = Branch(body.Property("head"), "Head branch");
        var target = Branch(body.Property("base"), "Base branch");
        Require(head != target, 400, "Choose different head and base branches.");
        return new(repository ?? body.Property("repository").Text("Repository", 300), head, target,
            body.Property("title").Text("PR title", 240), body.Property("body").Text("PR description", 16000, false),
            type == "agent" ? Id(id, "Reviewer") : null, type == "human" ? id : null);
    }

    private static string Branch(JsonElement value, string label)
    {
        var name = value.Text(label, 250);
        Require(!name.StartsWith('-') && !name.StartsWith("refs/", StringComparison.Ordinal) &&
            !name.Any(character => char.IsControl(character) || char.IsWhiteSpace(character) || "~^:?*[\\".Contains(character)),
            400, $"Provide a branch name in the linked repository for {label.ToLowerInvariant()}.");
        return name;
    }

    internal static async Task ValidateReviewerAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid company,
        Request request, CancellationToken ct)
    {
        if (request.ReviewerAgentId is Guid reviewer)
            Require(await OneAsync(conn, tx, """
                SELECT id FROM agents WHERE id=$1 AND company_id=$2 AND NOT execution_worker
                """, [reviewer, company], ct) is not null, 404, "Choose a standing reviewer agent in this company.");
    }

    internal static async Task<Publication> OpenAsync(IPullRequestTracker tracker, PullRequestWatches watches,
        IssueBrowser.Repository source, Request request, Guid? worker, CancellationToken ct)
    {
        var pr = await tracker.OpenPullRequestAsync(source.TrackerRepository, request.Head, request.Base, request.Title, request.Body, ct);
        PullRequestWatches.Observation? observation = null;
        string? error = null;
        var head = request.ReviewerAgentId is not null
            ? (await tracker.ReadPullRequestAsync(source.TrackerRepository, pr.Number, null, ct)).PullRequest.HeadCommit
            : null;
        if (request.ReviewerGitHubLogin is string login)
        {
            try
            {
                observation = await watches.ObserveAsync(source.TrackerRepository, pr.Number, ct);
                await tracker.RequestReviewAsync(source.TrackerRepository, pr.Number, login, ct);
            }
            catch (ApiError)
            {
                error = "The pull request is open, but GitHub did not confirm the human review handoff. Retry using the same branches.";
            }
        }
        return new(pr, source, request, observation, error, worker, head);
    }

    internal static async Task<object> FinishAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> job, Publication publication, CancellationToken ct)
    {
        var company = job.GuidValue("companyId");
        var requester = publication.WorkerId ?? job.GuidValue("agentId");
        var reviewer = publication.Details.ReviewerAgentId;
        var pr = publication.PullRequest;
        object? watch = null;
        if (publication.Watch is not null)
            watch = await PullRequestWatches.StartAsync(conn, tx, job, publication.Source.Alias, publication.Watch, 120, ct);
        Guid? reviewThread = null;
        if (reviewer is Guid agent)
        {
            var owner = job.JsonValue("arguments").Property("ownerId").OptionalId("Work owner") ?? job.GuidValue("agentId");
            await ExecuteAsync(conn, tx, "SELECT pg_advisory_xact_lock(hashtextextended($1,0))",
                [$"{company:D}:{pr.Url}:{agent:D}"], ct);
            var previous = await OneAsync(conn, tx, """
                SELECT evidence->>'reviewThread' AS review_thread,evidence->>'headCommit' AS head_commit FROM activities
                WHERE company_id=$1 AND kind=$2 AND reference=$3 AND status='succeeded'
                  AND evidence->>'reviewerAgentId'=$4 AND evidence->>'reviewThread' IS NOT NULL
                ORDER BY created_at DESC LIMIT 1
                """, [company, ActivityEngine.PullRequestReview, pr.Url, agent.ToString("D")], ct);
            if (previous is not null && previous.TextValue("headCommit") == publication.HeadCommit)
                return new { pullRequest = pr, reviewerAgentId = agent, reviewThread = previous["reviewThread"],
                    handoff = "agent_notified", alreadyRequested = true, publication.HeadCommit };

            await ValidateReviewerAsync(conn, tx, company, publication.Details, ct);
            var prompt = previous is null ? "Please review" : "Please re-review";
            reviewThread = await ChatApi.RequestReviewAsync(conn, tx, company, requester, owner, agent,
                ConversationJobs.Clip($"Review PR #{pr.Number} · {pr.Title}", 160),
                $"{prompt} PR #{pr.Number} ({pr.Title}) in {publication.Source.Alias} at commit {publication.HeadCommit}. {pr.Url}\nLeave review feedback on the pull request.",
                ct, previous?.TextValue("reviewThread") is string priorThread ? Id(priorThread, "Review thread") : null);
        }

        var kind = ActivityEngine.PullRequestReview;
        var evidence = JsonSerializer.SerializeToElement(new
        {
            prUrl = pr.Url, requester, reviewerAgentId = reviewer,
            reviewerGitHubLogin = publication.Details.ReviewerGitHubLogin, reviewThread, publication.ReviewError, publication.HeadCommit
        }, Json);
        var team = await ActivityIntegrations.AgentTeamAsync(conn, tx, company, requester, ct);
        var activity = await ActivityEngine.CreateAsync(conn, tx, company, team, kind,
            new ActivityEngine.Subject(ConversationJobs.Clip($"Review requested for PR #{pr.Number} · {pr.Title}", 235),
                pr.Url, evidence, JsonSerializer.SerializeToElement(new { })), kind, job.GuidValue("id"), ct);
        await ActivityEngine.StateAsync(conn, tx, activity, publication.ReviewError is null ? "succeeded" : "failed", evidence, ct);
        var handoff = reviewer is not null ? "agent_notified" : publication.ReviewError is null ? "github_requested" : "human_review_unconfirmed";
        return new { pullRequest = pr, reviewerAgentId = reviewer, publication.Details.ReviewerGitHubLogin,
            watch, reviewThread, handoff, publication.ReviewError, publication.HeadCommit };
    }
}
