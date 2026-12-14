using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using AiStudio.Relay;
using static AiStudio.Input;

namespace AiStudio;

internal sealed record TrackedIssue(string Id, string Url, string Title, string Body, string State, string[] Labels, string[] Assignees);
internal sealed record TrackedIssueSummary(string Id, int Number, string Url, string Title, string State,
    DateTimeOffset CreatedAt, string[] Labels);
internal sealed record TrackedIssueEdge(string Cursor, TrackedIssueSummary Issue);
internal sealed record TrackedIssuePage(TrackedIssueEdge[] Edges, bool HasMore, int TotalCount);
internal sealed record TrackedIssueFilter(string Status, string[] Labels, string? Assignee = null);

internal interface IWorkTracker
{
    string Name { get; }
    Task<string[]> ListLabelsAsync(string repository, CancellationToken ct);
    Task<TrackedIssuePage> ListIssuesAsync(string repository, TrackedIssueFilter filter, string? after, int pageSize, CancellationToken ct);
    Task<TrackedIssue> ReadIssueAsync(string repository, int number, CancellationToken ct);
    Task<TrackedIssue> ReadIssueAsync(string url, CancellationToken ct);
    Task<object> ReadRepositorySourceAsync(string repository, RepositorySourceRequest request, CancellationToken ct);
    Task<object> CreateIssueAsync(string repository, JsonElement fields, CancellationToken ct);
    Task<object> UpdateIssueAsync(string repository, int number, JsonElement changes, CancellationToken ct);
}

internal sealed partial class GitHubWorkTracker : IWorkTracker
{
    public string Name => "github";

    [GeneratedRegex(@"\Ahttps://github\.com/[A-Za-z0-9-]+/[A-Za-z0-9_.-]+/issues/[1-9][0-9]*/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IssueUrl();

    [GeneratedRegex(@"\A(?:https://github\.com/)?([A-Za-z0-9-]+/[A-Za-z0-9_.-]+)/?\z", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RepositoryPattern();

    [GeneratedRegex(@"\A(?:https://(?:[^/@\s]+@)?github\.com/|ssh://git@github\.com/|git@github\.com:)([A-Za-z0-9-]+/[A-Za-z0-9_.-]+)/?\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex OriginPattern();

    internal static string RepositoryName(string value)
    {
        var match = RepositoryPattern().Match(value);
        var name = match.Groups[1].Value;
        Require(match.Success && name.Split('/')[1] is not ("." or ".."), 400,
            "Enter a GitHub repository URL or owner/repository.");
        return name.ToLowerInvariant();
    }

    internal static async Task<string?> RepositoryFromOriginAsync(string? checkout, CancellationToken ct)
    {
        if (!Directory.Exists(checkout)) return null;
        try
        {
            foreach (var remote in new[] { "origin", "upstream" })
            {
                var url = await GitContextProcess.TextAsync(checkout!, ["config", "--local", "--get", $"remote.{remote}.url"], ct,
                    allowNotFound: true);
                var match = OriginPattern().Match(url);
                if (!match.Success) continue;
                var name = match.Groups[1].Value;
                return RepositoryName(name.EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? name[..^4] : name);
            }
            return null;
        }
        catch (ApiError)
        {
            return null;
        }
    }

    public async Task<TrackedIssuePage> ListIssuesAsync(string repository, TrackedIssueFilter filter, string? after,
        int pageSize, CancellationToken ct)
    {
        var parts = RepositoryName(repository).Split('/');
        var states = filter.Status == "all" ? new[] { "OPEN", "CLOSED" } : [filter.Status.ToUpperInvariant()];
        var request = JsonSerializer.Serialize(new
        {
            query = """
                query($owner: String!, $name: String!, $first: Int!, $after: String, $states: [IssueState!], $labels: [String!], $filters: IssueFilters) {
                  repository(owner: $owner, name: $name) {
                    issues(first: $first, after: $after, states: $states, labels: $labels, filterBy: $filters, orderBy: {field: CREATED_AT, direction: DESC}) {
                      totalCount
                      pageInfo { hasNextPage }
                      edges { cursor node { id number url title state createdAt labels(first: 100) { nodes { name } } } }
                    }
                  }
                }
                """,
            variables = new { owner = parts[0], name = parts[1], first = pageSize, after, states,
                labels = filter.Labels.Length == 0 ? null : filter.Labels,
                filters = filter.Assignee is null ? null : new { assignee = filter.Assignee } }
        });
        using var payload = await ReadJsonAsync(["api", "graphql", "--hostname", "github.com", "--input", "-"], ct, request);
        var connection = payload.RootElement.Property("data").Property("repository").Property("issues");
        Require(connection.ValueKind == JsonValueKind.Object, 502, "GitHub did not return issues for this repository.");
        var edges = connection.GetProperty("edges").EnumerateArray().Select(edge =>
        {
            var issue = edge.GetProperty("node");
            return new TrackedIssueEdge(edge.GetProperty("cursor").GetString()!, new TrackedIssueSummary(
                issue.Property("id").Text("Issue ID", 255), issue.GetProperty("number").GetInt32(), CanonicalUrl(issue),
                issue.GetProperty("title").GetString()!, issue.GetProperty("state").GetString()!.ToLowerInvariant(),
                issue.GetProperty("createdAt").GetDateTimeOffset(), issue.GetProperty("labels").GetProperty("nodes")
                    .EnumerateArray().Select(label => label.GetProperty("name").GetString()!).ToArray()));
        }).ToArray();
        return new TrackedIssuePage(edges, connection.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean(),
            connection.Property("totalCount").ValueKind == JsonValueKind.Number ? connection.GetProperty("totalCount").GetInt32() : -1);
    }

    public async Task<string[]> ListLabelsAsync(string repository, CancellationToken ct)
    {
        using var payload = await ReadJsonAsync(["api", $"repos/{RepositoryName(repository)}/labels?per_page=100",
            "--hostname", "github.com", "--paginate", "--slurp"], ct);
        return payload.RootElement.EnumerateArray().SelectMany(page => page.EnumerateArray())
            .Select(label => label.GetProperty("name").GetString()!).ToArray();
    }

    public async Task<TrackedIssue> ReadIssueAsync(string url, CancellationToken ct)
    {
        Require(IssueUrl().IsMatch(url), 400, "Invalid GitHub issue reference.");
        using var payload = await ReadJsonAsync(["issue", "view", url, "--json", "id,url,title,body,state,labels,assignees"], ct);
        var issue = payload.RootElement;
        var pullUrl = url.TrimEnd('/').Replace("/issues/", "/pull/", StringComparison.OrdinalIgnoreCase);
        if (string.Equals(issue.Property("url").Optional()?.TrimEnd('/'), pullUrl, StringComparison.OrdinalIgnoreCase))
            throw new ApiError(400, $"That number identifies a pull request. Use pr_read for {pullUrl}.");
        return new TrackedIssue(issue.Property("id").Text("Issue ID", 255), CanonicalUrl(issue),
            issue.Property("title").GetString()!, issue.Property("body").GetString() ?? "",
            issue.Property("state").Choice("Issue state", "OPEN", "CLOSED").ToLowerInvariant(),
            Names("labels", "name"), Names("assignees", "login"));

        string[] Names(string field, string key) => issue.Property(field).ValueKind == JsonValueKind.Array
            ? issue.GetProperty(field).EnumerateArray().Select(item => item.GetProperty(key).GetString()!).ToArray() : [];
    }

    public Task<TrackedIssue> ReadIssueAsync(string repository, int number, CancellationToken ct) =>
        ReadIssueAsync($"https://github.com/{RepositoryName(repository)}/issues/{number}", ct);

    public async Task<object> CreateIssueAsync(string repository, JsonElement fields, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        using var response = await ReadJsonAsync(["api", "--method", "POST",
            $"repos/{repository}/issues", "--hostname", "github.com", "--input", "-"], ct, fields.GetRawText());
        var issue = MutationResult(response.RootElement, repository, response.RootElement.GetProperty("number").GetInt32());
        var unappliedFields = new[] { "labels", "assignees" }.Where(field =>
            !MatchesRequestedList(fields.Property(field), field == "labels" ? issue.Labels : issue.Assignees)).ToArray();
        return new { issue.Number, issue.Url, issue.State, issue.Title, issue.Labels, issue.Assignees, unappliedFields };
    }

    public async Task<object> UpdateIssueAsync(string repository, int number, JsonElement changes, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        using var response = await ReadJsonAsync(["api", "--method", "PATCH",
            $"repos/{repository}/issues/{number}", "--hostname", "github.com", "--input", "-"], ct, changes.GetRawText());
        var issue = MutationResult(response.RootElement, repository, number);
        if (changes.Property("state").Optional() is string wantedState)
            Require(issue.State == wantedState, 502, "GitHub did not apply the requested issue state.");
        Require(MatchesRequestedList(changes.Property("labels"), issue.Labels), 409,
            "GitHub did not apply the requested labels. Check repository permissions.");
        Require(MatchesRequestedList(changes.Property("assignees"), issue.Assignees), 409,
            "GitHub did not apply the requested assignees. Check repository permissions.");
        return issue;
    }

    private static IssueMutation MutationResult(JsonElement issue, string repository, int number)
    {
        var url = issue.Property("html_url").Text("Issue URL", 512);
        Require(number > 0 && string.Equals(url.TrimEnd('/'), $"https://github.com/{repository}/issues/{number}", StringComparison.OrdinalIgnoreCase),
            502, "GitHub returned an unexpected issue URL.");
        var state = issue.Property("state").Choice("Issue state", "open", "closed");
        var labels = issue.GetProperty("labels").EnumerateArray().Select(label => label.Property("name").Optional()).ToArray();
        var assignees = issue.GetProperty("assignees").EnumerateArray().Select(assignee => assignee.Property("login").Optional()).ToArray();
        return new(number, url, state, issue.Property("title").Optional(), labels, assignees);
    }

    private static bool MatchesRequestedList(JsonElement expected, string?[] actual) =>
        expected.ValueKind != JsonValueKind.Array ||
        actual.ToHashSet(StringComparer.OrdinalIgnoreCase).SetEquals(expected.EnumerateArray().Select(item => item.GetString()));

    private sealed record IssueMutation(int Number, string Url, string State, string? Title, string?[] Labels, string?[] Assignees);

    private static string CanonicalUrl(JsonElement issue)
    {
        var url = issue.Property("url").Text("Issue URL", 512);
        Require(IssueUrl().IsMatch(url), 502, "GitHub returned an unexpected issue URL.");
        return url;
    }

    private static async Task<JsonDocument> ReadJsonAsync(string[] arguments, CancellationToken ct, string? input = null)
    {
        var start = new ProcessStartInfo("gh")
        {
            UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = input is not null
        };
        foreach (var argument in arguments)
            start.ArgumentList.Add(argument);
        start.Environment["GH_PROMPT_DISABLED"] = "1";
        start.Environment["GH_NO_UPDATE_NOTIFIER"] = "1";

        using var process = new Process { StartInfo = start };
        try { process.Start(); }
        catch (Win32Exception) { throw new ApiError(503, "Install GitHub CLI and sign in on the AI Studio leader to access GitHub."); }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(7));
        using var kill = timeout.Token.Register(() => GitWorkspace.StopProcess(process));
        var output = process.StandardOutput.ReadToEndAsync();
        var errors = process.StandardError.ReadToEndAsync();
        try
        {
            if (input is not null)
            {
                await process.StandardInput.WriteAsync(input.AsMemory(), timeout.Token);
                process.StandardInput.Close();
            }
            await process.WaitForExitAsync(timeout.Token);
            if (process.ExitCode != 0)
                throw new ApiError(502, "The GitHub request failed. Check the repository and GitHub CLI access on the AI Studio leader.");
            return JsonDocument.Parse(await output);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiError(504, "GitHub took too long to respond.");
        }
        catch (JsonException)
        {
            throw new ApiError(502, "GitHub returned an unreadable response.");
        }
        finally
        {
            GitWorkspace.StopProcess(process);
            await Task.WhenAll(output, errors);
        }
    }
}
