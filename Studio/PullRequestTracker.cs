using System.Text.Json;
using static AiStudio.Input;

namespace AiStudio;

internal sealed record PullRequestCursor(string? Comments, string? Reviews, string? Threads);
internal sealed record PullRequestInfo(int Number, string Url, string Title, string State, string HeadCommit,
    string? ReviewDecision, bool Draft, DateTimeOffset UpdatedAt);
internal sealed record PullRequestNote(string Id, string Kind, string Url, string? Author, string Body,
    DateTimeOffset UpdatedAt, string? State = null, string? ThreadId = null);
internal sealed record PullRequestThread(string Id, string Path, int? Line, bool Resolved, bool Outdated,
    bool EarlierNotes, PullRequestNote[] Notes);
internal sealed record PullRequestPage(PullRequestInfo PullRequest, PullRequestNote[] Comments,
    PullRequestNote[] Reviews, PullRequestThread[] Threads, PullRequestCursor? Older);

internal sealed record ListedPullRequest(int Number, string Url, string Title, string State, string Head, bool Draft);
internal sealed record PullRequestList(ListedPullRequest[] PullRequests, int? NextPage);
internal sealed record PublishedPullRequest(int Number, string Url, string Title);

internal interface IPullRequestTracker
{
    Task<PullRequestList> ListPullRequestsAsync(string repository, string status, string? head, int page, CancellationToken ct);
    Task<PublishedPullRequest> OpenPullRequestAsync(string repository, string head, string target, string title, string body, CancellationToken ct);
    Task RequestReviewAsync(string repository, int number, string login, CancellationToken ct);
    Task<PullRequestChangesPage> ReadFilesAsync(string repository, int number, int page, string? head, CancellationToken ct);
    Task<PullRequestFileContent> ReadChangedFileAsync(string repository, int number, int fileIndex, string head, int offset, CancellationToken ct);
    Task<SubmittedPullRequestReview> SubmitReviewAsync(string repository, int number, string head, string decision, string body,
        bool independentStudioReviewer, CancellationToken ct);
    Task<MergedPullRequest> MergePullRequestAsync(string repository, int number, string head, CancellationToken ct);
    Task<PullRequestPage> ReadPullRequestAsync(string repository, int number, PullRequestCursor? cursor, CancellationToken ct);
}

internal sealed partial class GitHubWorkTracker : IPullRequestTracker
{
    public async Task<PullRequestList> ListPullRequestsAsync(string repository, string status, string? head, int page,
        CancellationToken ct)
    {
        const int pageSize = 25;
        repository = RepositoryName(repository);
        var endpoint = $"repos/{repository}/pulls?state={status}&per_page={pageSize}&page={page}";
        if (head is not null)
        {
            var qualified = head.Contains(':') ? head : $"{repository.Split('/')[0]}:{head}";
            endpoint += $"&head={Uri.EscapeDataString(qualified)}";
        }
        using var response = await ReadJsonAsync(["api", endpoint, "--hostname", "github.com"], ct);
        var items = response.RootElement.EnumerateArray().Select(node =>
        {
            var pr = PublishedPr(repository, node);
            var state = node.Property("merged_at").ValueKind == JsonValueKind.String
                ? "merged" : node.Property("state").Choice("Pull request state", "open", "closed");
            return new ListedPullRequest(pr.Number, pr.Url, pr.Title, state,
                node.Property("head").Property("ref").Text("Head branch", 1024), node.Property("draft").ValueKind == JsonValueKind.True);
        }).ToArray();
        return new(items, items.Length == pageSize ? page + 1 : null);
    }

    public async Task<PublishedPullRequest> OpenPullRequestAsync(string repository, string head, string target, string title,
        string body, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        var owner = repository.Split('/')[0];
        var endpoint = $"repos/{repository}/pulls";
        using var existing = await ReadJsonAsync(["api",
            $"{endpoint}?state=open&head={Uri.EscapeDataString($"{owner}:{head}")}&base={Uri.EscapeDataString(target)}",
            "--hostname", "github.com"], ct);
        var match = existing.RootElement.EnumerateArray().FirstOrDefault();
        if (match.ValueKind == JsonValueKind.Object)
        {
            Require(string.Equals(match.Property("title").Optional(), title, StringComparison.Ordinal), 409,
                "These branches already have an open pull request with a different title.");
            return PublishedPr(repository, match);
        }

        using var created = await ReadJsonAsync(["api", "--method", "POST", endpoint, "--hostname", "github.com", "--input", "-"],
            ct, JsonSerializer.Serialize(new { head, @base = target, title, body }));
        return PublishedPr(repository, created.RootElement);
    }

    public async Task RequestReviewAsync(string repository, int number, string login, CancellationToken ct)
    {
        var endpoint = $"repos/{RepositoryName(repository)}/pulls/{number}/requested_reviewers";
        using var current = await ReadJsonAsync(["api", endpoint, "--hostname", "github.com"], ct);
        if (current.RootElement.GetProperty("users").EnumerateArray().Any(user =>
            string.Equals(user.Property("login").Optional(), login, StringComparison.OrdinalIgnoreCase))) return;
        using var response = await ReadJsonAsync(["api", "--method", "POST", endpoint, "--hostname", "github.com", "--input", "-"],
            ct, JsonSerializer.Serialize(new { reviewers = new[] { login } }));
    }

    private static PublishedPullRequest PublishedPr(string repository, JsonElement response)
    {
        var number = response.GetProperty("number").GetInt32();
        var url = response.Property("html_url").Text("Pull request URL", 512);
        Require(number > 0 && url.Equals($"https://github.com/{repository}/pull/{number}", StringComparison.OrdinalIgnoreCase),
            502, "GitHub returned an unexpected pull request.");
        return new(number, url, response.Property("title").Text("Pull request title", 500));
    }

    public async Task<PullRequestPage> ReadPullRequestAsync(string repository, int number, PullRequestCursor? cursor, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        var parts = repository.Split('/');
        var request = JsonSerializer.Serialize(new
        {
            query = """
                query($owner: String!, $name: String!, $number: Int!, $comments: String, $reviews: String, $threads: String,
                    $includeComments: Boolean!, $includeReviews: Boolean!, $includeThreads: Boolean!) {
                  repository(owner: $owner, name: $name) {
                    pullRequest(number: $number) {
                      number url title state headRefOid reviewDecision isDraft updatedAt
                      comments(last: 24, before: $comments) @include(if: $includeComments) {
                        pageInfo { hasPreviousPage startCursor }
                        nodes { id url author { login } body updatedAt }
                      }
                      reviews(last: 24, before: $reviews) @include(if: $includeReviews) {
                        pageInfo { hasPreviousPage startCursor }
                        nodes { id url author { login } body updatedAt state }
                      }
                      reviewThreads(last: 24, before: $threads) @include(if: $includeThreads) {
                        pageInfo { hasPreviousPage startCursor }
                        nodes {
                          id path line isResolved isOutdated
                          comments(last: 8) {
                            pageInfo { hasPreviousPage }
                            nodes { id url author { login } body updatedAt state }
                          }
                        }
                      }
                    }
                  }
                }
                """,
            variables = new
            {
                owner = parts[0], name = parts[1], number, comments = cursor?.Comments, reviews = cursor?.Reviews, threads = cursor?.Threads,
                includeComments = cursor is null || cursor.Comments is not null,
                includeReviews = cursor is null || cursor.Reviews is not null,
                includeThreads = cursor is null || cursor.Threads is not null
            }
        });

        using var payload = await ReadJsonAsync(["api", "graphql", "--hostname", "github.com", "--input", "-"], ct, request);
        var pr = payload.RootElement.Property("data").Property("repository").Property("pullRequest");
        Require(pr.ValueKind == JsonValueKind.Object, 404, "GitHub did not return that pull request.");
        var url = pr.Property("url").Text("Pull request URL", 512);
        Require(url.Equals($"https://github.com/{repository}/pull/{number}", StringComparison.OrdinalIgnoreCase),
            502, "GitHub returned an unexpected pull request.");
        var info = new PullRequestInfo(number, url, pr.Property("title").Text("Pull request title", 500),
            pr.Property("state").Choice("Pull request state", "OPEN", "CLOSED", "MERGED").ToLowerInvariant(),
            pr.Property("headRefOid").Text("Head commit", 64), pr.Property("reviewDecision").Optional(),
            pr.GetProperty("isDraft").GetBoolean(), pr.GetProperty("updatedAt").GetDateTimeOffset());
        var comments = pr.Property("comments");
        var reviews = pr.Property("reviews");
        var threads = pr.Property("reviewThreads");
        var older = new PullRequestCursor(Older(comments), Older(reviews), Older(threads));
        return new(info,
            Nodes(comments).Select(node => Note(node, "comment")).ToArray(),
            Nodes(reviews).Where(node => node.Property("state").Optional() != "PENDING").Select(node => Note(node, "review")).ToArray(),
            Nodes(threads).Select(thread =>
            {
                var id = thread.Property("id").Text("Review thread ID", 255);
                var replies = thread.Property("comments");
                return new PullRequestThread(id, thread.Property("path").Text("Review path", 4096),
                    thread.Property("line").ValueKind == JsonValueKind.Number ? thread.GetProperty("line").GetInt32() : null,
                    thread.GetProperty("isResolved").GetBoolean(), thread.GetProperty("isOutdated").GetBoolean(),
                    replies.Property("pageInfo").Property("hasPreviousPage").ValueKind == JsonValueKind.True,
                    Nodes(replies).Where(node => node.Property("state").Optional() != "PENDING").Select(node => Note(node, "inline", id)).ToArray());
            }).ToArray(),
            older.Comments is null && older.Reviews is null && older.Threads is null ? null : older);
    }

    private static JsonElement[] Nodes(JsonElement connection) => connection.Property("nodes") is { ValueKind: JsonValueKind.Array } nodes
        ? nodes.EnumerateArray().Where(node => node.ValueKind == JsonValueKind.Object).ToArray() : [];

    private static string? Older(JsonElement connection)
    {
        var page = connection.Property("pageInfo");
        return page.Property("hasPreviousPage").ValueKind == JsonValueKind.True ? page.Property("startCursor").Optional() : null;
    }

    private static PullRequestNote Note(JsonElement node, string kind, string? threadId = null) =>
        new(node.Property("id").Text("Review note ID", 255), kind, node.Property("url").Text("Review note URL", 1000),
            node.Property("author").Property("login").Optional(), node.Property("body").Optional() ?? "",
            node.GetProperty("updatedAt").GetDateTimeOffset(), node.Property("state").Optional(), threadId);
}
