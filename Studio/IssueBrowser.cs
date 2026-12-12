using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class IssueBrowser
{
    private const int PageSize = 25;
    internal sealed record Repository(string Alias, string TrackerRepository);

    internal static async Task<Repository[]> RepositoriesAsync(NpgsqlConnection conn, Guid company, CancellationToken ct)
    {
        var rows = await ManyAsync(conn, null, """
            SELECT alias,tracker_repository FROM company_work_repositories
            WHERE company_id=$1 AND tracker_repository IS NOT NULL ORDER BY alias
            """, [company], ct);
        var repositories = rows.Select(row => new Repository(row.TextValue("alias")!, row.TextValue("trackerRepository")!)).ToList();
        var context = await OneAsync(conn, null, """
            SELECT alias,path FROM company_context_locations WHERE company_id=$1
            """, [company], ct);
        if (context?.TextValue("alias") is string alias && repositories.All(repo => repo.Alias != alias) &&
            await GitHubWorkTracker.RepositoryFromOriginAsync(context.TextValue("path"), ct) is { } origin)
            repositories.Add(new Repository(alias, origin));
        return repositories.ToArray();
    }

    public static async Task<object> ReadAsync(NpgsqlDataSource database, IWorkTracker tracker, Guid company,
        JsonElement body, CancellationToken ct, bool compact = false)
    {
        var repository = body.Property("repository").Text("Repository alias", 80, required: false);
        var status = body.Property("status").Optional() is null ? "open" : body.Property("status").Choice("Issue status", "all", "open", "closed");
        var labels = body.Property("labels");
        Require(labels.ValueKind is JsonValueKind.Undefined || labels.ValueKind == JsonValueKind.Array && labels.GetArrayLength() <= 20,
            400, "Choose up to 20 issue labels.");
        var filter = new TrackedIssueFilter(status, labels.ValueKind == JsonValueKind.Array
            ? labels.EnumerateArray().Select(label => label.Text("Label", 100)).Distinct(StringComparer.OrdinalIgnoreCase).ToArray()
            : [], body.Property("assignee").Text("GitHub assignee", 100, false) is { Length: > 0 } assignee ? assignee : null);

        Repository[] connected;
        await using (var conn = await database.OpenConnectionAsync(ct))
        {
            await Organization.RequireCompanyAsync(conn, company, ct);
            connected = await RepositoriesAsync(conn, company, ct);
        }
        var sourcesToBrowse = connected.Where(source => repository.Length == 0 || source.Alias == repository).ToArray();
        Require(repository.Length == 0 || sourcesToBrowse.Length == 1, 404, "This repository has no issue source connected.");
        Require(!compact || sourcesToBrowse.Length > 0, 404, "There are no connected issue repositories to search.");
        if (compact && repository.Length == 0)
            sourcesToBrowse = sourcesToBrowse.DistinctBy(source => source.TrackerRepository, StringComparer.OrdinalIgnoreCase).ToArray();

        var countOnly = body.Property("countOnly").ValueKind == JsonValueKind.True;
        var pageSize = compact ? 10 : PageSize;
        var cursor = body.Property("cursor");
        Require(cursor.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null or JsonValueKind.Object, 400, "Invalid issue page cursor.");
        using var concurrency = new SemaphoreSlim(8);
        var sources = await Task.WhenAll(sourcesToBrowse.Select(async source =>
        {
            var alias = source.Alias;
            var state = cursor.Property(alias);
            if (state.ValueKind == JsonValueKind.False) return new Source(alias, null, null);
            var after = state.Text("Issue page cursor", 512, required: false);
            await concurrency.WaitAsync(ct);
            try
            {
                var page = await tracker.ListIssuesAsync(source.TrackerRepository, filter,
                    after.Length == 0 ? null : after, countOnly ? 1 : pageSize, ct);
                if (countOnly && page.TotalCount < 0) throw new ApiError(502, "GitHub did not return an issue count.");
                return new Source(alias, page, null);
            }
            catch (ApiError error)
            {
                return new Source(alias, null, error.Message);
            }
            finally { concurrency.Release(); }
        }));

        var errors = sources.Where(source => source.Error is not null)
            .Select(source => new { repository = source.Alias, message = source.Error }).ToArray();
        if (countOnly)
            return new { count = sources.Where(source => source.Page is not null).Sum(source => (long)source.Page!.TotalCount),
                complete = errors.Length == 0, repositories = sourcesToBrowse.Length, errors };

        // Each repository contributes a sorted prefix. Advance only by the edges actually shown.
        var visible = sources.Where(source => source.Page is not null)
            .SelectMany(source => source.Page!.Edges.Select(edge => (source.Alias, Edge: edge)))
            .OrderByDescending(item => item.Edge.Issue.CreatedAt)
            .ThenBy(item => item.Alias, StringComparer.Ordinal)
            .Take(pageSize).ToArray();
        var displayedBySource = visible.ToLookup(item => item.Alias);
        var next = new Dictionary<string, object?>(StringComparer.Ordinal);
        var hasMore = false;
        foreach (var source in sources)
        {
            var displayed = displayedBySource[source.Alias].ToArray();
            if (source.Page is null || !source.Page.HasMore && displayed.Length == source.Page.Edges.Length)
            {
                next[source.Alias] = false;
                continue;
            }
            hasMore = true;
            next[source.Alias] = displayed.LastOrDefault().Edge?.Cursor ?? cursor.Property(source.Alias).Optional();
        }
        if (compact)
            return new
            {
                issues = visible.Select(item => new
                {
                    repository = item.Alias, item.Edge.Issue.Number, item.Edge.Issue.Url, item.Edge.Issue.State,
                    title = ConversationJobs.Clip(item.Edge.Issue.Title, 160)
                }),
                next = hasMore ? next : null, errors
            };
        return new
        {
            issues = visible.Select(item => new { repository = item.Alias, issue = item.Edge.Issue }).ToArray(),
            next = hasMore ? next : null,
            errors
        };
    }

    internal static async Task<object> LabelsAsync(NpgsqlConnection conn, IWorkTracker tracker, Guid company, CancellationToken ct)
    {
        await Organization.RequireCompanyAsync(conn, company, ct);
        var repositories = await RepositoriesAsync(conn, company, ct);
        using var concurrency = new SemaphoreSlim(8);
        return await Task.WhenAll(repositories.Select(async repository =>
        {
            await concurrency.WaitAsync(ct);
            try
            {
                var labels = await tracker.ListLabelsAsync(repository.TrackerRepository, ct);
                return new LabelSource(repository.Alias, labels, null);
            }
            catch (ApiError error)
            {
                return new LabelSource(repository.Alias, [], error.Message);
            }
            finally { concurrency.Release(); }
        }));
    }

    private sealed record Source(string Alias, TrackedIssuePage? Page, string? Error);
    private sealed record LabelSource(string Repository, string[] Labels, string? Error);
}
