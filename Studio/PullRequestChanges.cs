using System.Text;
using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed record PullRequestChange(int FileIndex, string Path, string Status, string? PreviousPath, int Additions,
    int Deletions, string? Patch, bool PatchTruncated);
internal sealed record PullRequestChangesPage(string HeadCommit, PullRequestChange[] Files, int? NextPage, bool FileLimitReached);
internal sealed record PullRequestFileContent(string HeadCommit, string Path, string Text, string? NextCursor);
internal sealed record SubmittedPullRequestReview(string Url, string State, string HeadCommit, string RequestedDecision,
    string SubmittedDecision, string? FallbackReason, string? StudioDecision);
internal sealed record MergedPullRequest(string Url, string HeadCommit, string MergeCommit, bool AlreadyMerged);

internal static class PullRequestChanges
{
    internal const string Files = "pr_files";
    internal const string FileRead = "pr_file_read";
    internal const string Review = "pr_review_submit";
    internal const string Merge = "pr_merge";
    internal const int PageSize = 5;
    internal const int MaximumFiles = 3000;

    internal static int Integer(JsonElement value, string name, int min, int max, int? fallback = null)
    {
        if (value.ValueKind == JsonValueKind.Undefined && fallback is int defaultValue) return defaultValue;
        Require(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out _) && value.GetInt32() >= min && value.GetInt32() <= max,
            400, $"Choose a {name} from {min} through {max}.");
        return value.GetInt32();
    }

    internal static string? Head(JsonElement value, bool required = true)
    {
        var head = value.Optional();
        if (head is null && !required) return null;
        Require(head is { Length: 40 } && head.All(char.IsAsciiHexDigit), 400, "Use the full PR head commit from pr_files.");
        return head!.ToLowerInvariant();
    }

    internal static (string Head, int FileIndex, int Offset) ReadFileSelection(JsonElement body)
    {
        var cursor = body.Property("cursor").Optional();
        if (cursor is null)
        {
            Require(body.Property("offset").ValueKind == JsonValueKind.Undefined, 400,
                "Use the nextCursor returned by the previous file read.");
            return (Head(body.Property("headCommit"))!,
                Integer(body.Property("fileIndex"), "file index", 1, MaximumFiles), 0);
        }
        Require(body.Property("headCommit").ValueKind == JsonValueKind.Undefined &&
            body.Property("fileIndex").ValueKind == JsonValueKind.Undefined &&
            body.Property("offset").ValueKind == JsonValueKind.Undefined,
            400, "A continuation cursor already identifies the commit, file, and position.");
        var parts = cursor.Length <= 64 ? cursor.Split(':') : [];
        Require(parts.Length == 3 && int.TryParse(parts[1], out var index) && index is >= 1 and <= MaximumFiles
            && int.TryParse(parts[2], out var offset) && offset is > 0 and <= 512_000,
            400, "Use the nextCursor returned by the previous file read.");
        return (Head(JsonSerializer.SerializeToElement(parts[0]))!, int.Parse(parts[1]), int.Parse(parts[2]));
    }

    internal static string ReviewEvent(JsonElement body) => body.Property("decision").Choice("Review decision",
        "approve", "request_changes", "comment");

    internal static Task<Dictionary<string, object?>?> ReadStudioReviewAsync(NpgsqlConnection conn, Guid company,
        string url, string head, CancellationToken ct) => OneAsync(conn, null, """
        SELECT evidence->>'studioDecision' AS decision, evidence->>'reviewerAgentId' AS reviewer_agent_id,
               reference AS url, evidence->>'headCommit' AS head_commit
        FROM activities
        WHERE company_id=$1 AND source_type='pull-request-review-submission' AND status='succeeded'
          AND lower(evidence->>'prUrl')=lower($2) AND evidence->>'headCommit'=$3
          AND evidence->>'studioDecision' IN ('approve','request_changes')
        ORDER BY created_at DESC,id DESC LIMIT 1
        """, [company, url, head], ct);

    internal static async Task<bool> IsReviewerAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid origin,
        Guid company, Guid agent, string reference, int number, CancellationToken ct, bool anyThread = false)
    {
        var github = reference.Contains('/') ? GitHubWorkTracker.RepositoryName(reference) : null;
        return await OneAsync(conn, tx, """
            SELECT j.id FROM conversation_turns turn
            JOIN conversation_jobs j ON j.action='pr_create' AND j.status='succeeded'
                AND j.result->'result'->>'reviewerAgentId'=$3::uuid::text
                AND j.result->'result'->'pullRequest'->>'number'=$6::int::text
            JOIN conversation_turns submitter ON submitter.id=j.origin_turn_id
            JOIN chat_threads t ON t.id::text=j.result->'result'->>'reviewThread'
            JOIN company_work_repositories r ON r.company_id=t.company_id
                AND (r.alias=$4 OR lower(r.tracker_repository)=$5)
                AND lower(j.result->'result'->'pullRequest'->>'url')=lower('https://github.com/' || r.tracker_repository || '/pull/' || $6::int::text)
            WHERE turn.id=$1 AND t.company_id=$2 AND turn.agent_id=$3
              AND ($7 OR turn.chat_thread_id=t.id)
              AND COALESCE(j.arguments->>'authorId',j.arguments->>'ownerId',submitter.agent_id::text)<>$3::uuid::text
              AND COALESCE(j.arguments->>'workerId',submitter.agent_id::text)<>$3::uuid::text
            LIMIT 1
            """, [origin, company, agent, reference, github, number, anyThread], ct) is not null;
    }
}

internal sealed partial class GitHubWorkTracker
{
    private sealed record PullHead(string Commit, string? Author, string State, bool Merged, string? MergeCommit);

    private async Task<PullHead> PullHeadAsync(string repository, int number, string? expected, CancellationToken ct)
    {
        using var response = await ReadJsonAsync(["api", $"repos/{repository}/pulls/{number}", "--hostname", "github.com"], ct);
        var pr = response.RootElement;
        Require(PublishedPr(repository, pr).Number == number, 502, "GitHub returned an unexpected pull request.");
        var head = pr.Property("head").Property("sha").Text("Head commit", 64);
        Require(expected is null || string.Equals(expected, head, StringComparison.OrdinalIgnoreCase), 409,
            "The pull request changed since you read it. Read the files at the new head before continuing.");
        return new(head, pr.Property("user").Property("login").Optional(), pr.Property("state").Text("PR state"),
            pr.Property("merged").ValueKind == JsonValueKind.True, pr.Property("merge_commit_sha").Optional());
    }

    public async Task<MergedPullRequest> MergePullRequestAsync(string repository, int number, string head, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        var url = $"https://github.com/{repository}/pull/{number}";
        var pr = await PullHeadAsync(repository, number, head, ct);
        if (pr.Merged && pr.MergeCommit is string previousMerge) return new(url, head, previousMerge, true);
        Require(pr.State == "open", 409, "Choose an open pull request.");
        using var response = await ReadJsonAsync(["api", "--method", "PUT", $"repos/{repository}/pulls/{number}/merge",
            "--hostname", "github.com", "--input", "-"], ct, JsonSerializer.Serialize(new { sha = head }));
        var result = response.RootElement;
        Require(result.Property("merged").ValueKind == JsonValueKind.True, 409, "GitHub did not merge the pull request.");
        return new(url, head, result.Property("sha").Text("Merge commit", 64), false);
    }

    public async Task<PullRequestChangesPage> ReadFilesAsync(string repository, int number, int page, string? head, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        var pinned = await PullHeadAsync(repository, number, head, ct);
        const int size = PullRequestChanges.PageSize;
        using var response = await ReadJsonAsync(["api", $"repos/{repository}/pulls/{number}/files?per_page={size}&page={page}",
            "--hostname", "github.com"], ct);
        var files = response.RootElement.EnumerateArray().Select((file, index) =>
        {
            const int patchLimit = 4200;
            var patch = file.Property("patch").Optional();
            return new PullRequestChange((page - 1) * size + index + 1, file.Property("filename").Text("File path", 4096),
                file.Property("status").Text("File status"), file.Property("previous_filename").Optional(),
                file.GetProperty("additions").GetInt32(), file.GetProperty("deletions").GetInt32(),
                patch is null ? null : ConversationJobs.Clip(patch, patchLimit), patch?.Length > patchLimit);
        }).ToArray();
        _ = await PullHeadAsync(repository, number, pinned.Commit, ct);
        var atLimit = page * size >= PullRequestChanges.MaximumFiles;
        return new(pinned.Commit, files, files.Length == size && !atLimit ? page + 1 : null, files.Length == size && atLimit);
    }

    public async Task<PullRequestFileContent> ReadChangedFileAsync(string repository, int number, int fileIndex, string head,
        int offset, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        _ = await PullHeadAsync(repository, number, head, ct);
        using var manifest = await ReadJsonAsync(["api", $"repos/{repository}/pulls/{number}/files?per_page=1&page={fileIndex}",
            "--hostname", "github.com"], ct);
        var changed = manifest.RootElement.EnumerateArray().FirstOrDefault();
        Require(changed.ValueKind == JsonValueKind.Object, 404, "No changed file was returned for that file index.");
        Require(changed.Property("status").Optional() != "removed", 400, "That file was removed. Read its patch with pr_files.");
        var path = changed.Property("filename").Text("File path", 4096);
        var escaped = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        _ = await PullHeadAsync(repository, number, head, ct);
        using var response = await ReadJsonAsync(["api", $"repos/{repository}/contents/{escaped}?ref={head}", "--hostname", "github.com"], ct);
        var text = ReadUtf8Content(response.RootElement);
        Require(offset <= text.Length && (offset == text.Length || !char.IsLowSurrogate(text[offset])), 400,
            "Use the nextCursor from the previous read.");
        var end = Math.Min(offset + 20_000, text.Length);
        if (end < text.Length && char.IsLowSurrogate(text[end])) end--;
        return new(head, path, text[offset..end], end < text.Length ? FormattableString.Invariant($"{head}:{fileIndex}:{end}") : null);
    }

    private static string ReadUtf8Content(JsonElement result)
    {
        Require(result.Property("encoding").Optional() == "base64" &&
            result.Property("content").ValueKind == JsonValueKind.String &&
            result.GetProperty("size").GetInt32() <= 512_000, 422, "GitHub did not supply a readable text file under 512 KB.");
        try
        {
            var bytes = Convert.FromBase64String(result.Property("content").GetString()!);
            var text = new UTF8Encoding(false, true).GetString(bytes);
            Require(!text.Take(1024).Any(c => char.IsControl(c) && c is not ('\r' or '\n' or '\t')), 422,
                "This file is not plain text. Open the artifact on GitHub.");
            return text;
        }
        catch (Exception error) when (error is FormatException or DecoderFallbackException)
        {
            throw new ApiError(422, "This file is not UTF-8 text. Open the artifact on GitHub.");
        }
    }

    public async Task<SubmittedPullRequestReview> SubmitReviewAsync(string repository, int number, string head, string decision,
        string body, bool independentStudioReviewer, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        var pr = await PullHeadAsync(repository, number, head, ct);
        Require(pr.State == "open", 409, "Choose an open pull request.");
        var submittedDecision = decision;
        string? fallbackReason = null;
        if (decision != "comment")
        {
            using var identity = await ReadJsonAsync(["api", "user", "--hostname", "github.com"], ct);
            var login = identity.RootElement.Property("login").Text("GitHub login");
            if (string.Equals(pr.Author, login, StringComparison.OrdinalIgnoreCase))
            {
                Require(decision != "approve" || independentStudioReviewer, 409,
                    "Approval on a shared GitHub account requires an assigned AI Studio reviewer distinct from the submitter and work owner.");
                submittedDecision = "comment";
                fallbackReason = "GitHub recorded a comment because the connected account authored the pull request.";
                var heading = decision == "approve" ? "Approved by the assigned AI Studio reviewer" : "Changes requested by the AI Studio reviewer";
                body = $"**{heading}**\n\n{body}";
            }
        }
        var reviewEvent = submittedDecision switch
        {
            "approve" => "APPROVE", "request_changes" => "REQUEST_CHANGES", _ => "COMMENT"
        };
        using var result = await ReadJsonAsync(["api", "--method", "POST", $"repos/{repository}/pulls/{number}/reviews",
            "--hostname", "github.com", "--input", "-"], ct, JsonSerializer.Serialize(new { commit_id = head, @event = reviewEvent, body }));
        var review = result.RootElement;
        var url = review.Property("html_url").Text("Review URL", 1000);
        var state = review.Property("state").Text("Review state");
        Require(url.StartsWith($"https://github.com/{repository}/pull/{number}#pullrequestreview-", StringComparison.OrdinalIgnoreCase)
            && string.Equals(review.Property("commit_id").Optional(), head, StringComparison.OrdinalIgnoreCase),
            502, "GitHub returned an unexpected review. Check the pull request before retrying.");
        return new(url, state, head, decision, submittedDecision, fallbackReason,
            independentStudioReviewer && decision != "comment" ? decision : null);
    }
}
