using System.Text.Json;
using static AiStudio.Input;

namespace AiStudio;

internal sealed record RepositorySourceRequest(string Path, string? Commit, int StartLine, int LineCount, string? Find)
{
    internal const string Action = "repository_source";

    internal static RepositorySourceRequest Parse(JsonElement arguments)
    {
        var path = arguments.Property("path").Text("Repository path", 1000, false);
        Require(path.Length == 0 || path.Split('/').All(part => part.Length > 0 && part is not ("." or "..") &&
            !part.Any(c => char.IsControl(c) || c == '\\')), 400, "Use a relative repository path.");
        var commit = arguments.Property("commit").Optional();
        Require(commit is null || commit.Length == 40 && commit.All(char.IsAsciiHexDigit), 400,
            "Use the full commit returned by a previous repository_source call.");
        var find = arguments.Property("find").Text("Search text", 160, false);
        return new(path, commit, PullRequestChanges.Integer(arguments.Property("startLine"), "start line", 1, 512_001, 1),
            PullRequestChanges.Integer(arguments.Property("lineCount"), "line count", 1, 200, 80), find.Length == 0 ? null : find);
    }
}

internal sealed partial class GitHubWorkTracker
{
    public async Task<object> ReadRepositorySourceAsync(string repository, RepositorySourceRequest request, CancellationToken ct)
    {
        repository = RepositoryName(repository);
        var commit = request.Commit;
        if (commit is null)
        {
            using var head = await ReadJsonAsync(["api", $"repos/{repository}/commits/HEAD", "--hostname", "github.com"], ct);
            commit = head.RootElement.Property("sha").Text("Default branch commit", 40);
            Require(commit.Length == 40 && commit.All(char.IsAsciiHexDigit), 502, "GitHub returned an invalid commit.");
        }
        var path = string.Join('/', request.Path.Split('/').Select(Uri.EscapeDataString));
        using var response = await ReadJsonAsync(["api", $"repos/{repository}/contents/{path}?ref={commit}", "--hostname", "github.com"], ct);
        var content = response.RootElement;
        if (content.ValueKind == JsonValueKind.Array)
        {
            var entries = content.EnumerateArray()
                .Where(entry => request.Find is null || (entry.Property("name").Optional() ?? "").Contains(request.Find, StringComparison.OrdinalIgnoreCase))
                .Select(entry => new { path = entry.Property("path").Optional(), kind = entry.Property("type").Optional() })
                .ToArray();
            var page = entries.Skip(request.StartLine - 1).Take(request.LineCount).ToArray();
            return new { commit, request.Path, entries = page,
                nextStartLine = request.StartLine + page.Length <= entries.Length ? (int?)(request.StartLine + page.Length) : null };
        }
        var text = ReadUtf8Content(content);
        var lines = text.Split('\n');
        if (request.Find is not null)
        {
            var matches = lines.Select((line, index) => (line, number: index + 1)).Skip(request.StartLine - 1)
                .Where(item => item.line.Contains(request.Find, StringComparison.OrdinalIgnoreCase))
                .Take(Math.Min(request.LineCount, 30) + 1).ToArray();
            var page = matches.Take(Math.Min(request.LineCount, 30)).Select(item => new
                { line = item.number, text = ConversationJobs.Clip(item.line.TrimEnd('\r'), 400) }).ToArray();
            return new { commit, request.Path, matches = page, totalLines = lines.Length,
                nextStartLine = matches.Length > page.Length ? (int?)(page[^1].line + 1) : null };
        }
        var excerpt = new List<string>();
        var length = 0;
        foreach (var line in lines.Skip(request.StartLine - 1).Take(request.LineCount))
        {
            var clipped = ConversationJobs.Clip(line.TrimEnd('\r'), 4000);
            if (length + clipped.Length > 16_000) break;
            excerpt.Add(clipped);
            length += clipped.Length + 1;
        }
        var next = request.StartLine + excerpt.Count;
        return new { commit, request.Path, request.StartLine, lines = excerpt, totalLines = lines.Length,
            nextStartLine = next <= lines.Length ? (int?)next : null };
    }
}
