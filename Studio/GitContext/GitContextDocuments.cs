using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiStudio;

internal sealed record GitScopeIds(Guid? AgentId, Guid? DepartmentId, Guid? TeamId, Guid? RoleId)
{
    public static GitScopeIds Company { get; } = new(null, null, null, null);

    public string Directory => this switch
    {
        { AgentId: Guid id } => $"context/agents/{id:D}",
        { DepartmentId: Guid id } => $"context/departments/{id:D}",
        { TeamId: Guid id } => $"context/teams/{id:D}",
        { RoleId: Guid id } => $"context/roles/{id:D}",
        _ => "context/company",
    };

    public bool VisibleTo(GitContextAccess access) =>
        (AgentId is not Guid agent || access.AgentIds.Contains(agent)) &&
        (DepartmentId is not Guid department || access.DepartmentIds.Contains(department)) &&
        (TeamId is not Guid team || access.TeamIds.Contains(team)) &&
        (RoleId is not Guid role || access.RoleIds.Contains(role));

    public static GitScopeIds FromEdit(ContextEdit edit)
    {
        var ids = new Guid?[] { edit.ScopeAgentId, edit.ScopeDepartmentId, edit.ScopeTeamId, edit.ScopeRoleId };
        Input.Require(ids.Count(id => id is not null) <= 1, 400, "Choose one context scope.");
        return new(edit.ScopeAgentId, edit.ScopeDepartmentId, edit.ScopeTeamId, edit.ScopeRoleId);
    }
}

internal sealed record GitContextFile(string Path, string Hash, int Size, Guid Id, GitScopeIds Scope);
internal sealed record GitContextDocument(GitContextFile File, ContextEntry Entry);

internal static partial class GitContextDocuments
{
    private const string Header = "<!-- ai-studio-context ";
    private const int MaxDocumentBytes = 128 * 1024;
    private static readonly UTF8Encoding Utf8 = new(false, true);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private static readonly HashSet<string> Kinds = ["memory", "wiki", "policy", "reference", "prompt"];

    private sealed record Metadata(Guid Id, string Kind, string Title, string? SourceRef, DateTime CreatedAt, DateTime UpdatedAt);

    [GeneratedRegex(@"^[\p{L}\p{N}][\p{L}\p{N} ._-]{0,179}\.md$", RegexOptions.CultureInvariant)]
    private static partial Regex MarkdownName();

    [GeneratedRegex(@"^(?:[a-f0-9]{40}|[a-f0-9]{64})$", RegexOptions.CultureInvariant)]
    public static partial Regex ObjectId();

    public static IReadOnlyList<GitContextFile> Index(Guid company, byte[] tree)
    {
        var files = new List<GitContextFile>();
        var offset = 0;
        while (offset < tree.Length)
        {
            var end = Array.IndexOf(tree, (byte)0, offset);
            if (end < 0) break;
            string line;
            try { line = Utf8.GetString(tree, offset, end - offset); }
            catch (DecoderFallbackException) { offset = end + 1; continue; }
            offset = end + 1;
            var delimiter = line.IndexOf('\t');
            if (delimiter < 0) continue;
            var parts = line[..delimiter].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts is not [("100644" or "100755"), "blob", var hash, var length] || !ObjectId().IsMatch(hash) ||
                !int.TryParse(length, out var size) || size is < 0 or > MaxDocumentBytes) continue;
            var path = line[(delimiter + 1)..];
            if (!TryParsePath(company, path, out var id, out var scopes)) continue;
            files.Add(new(path, hash, size, id, scopes));
        }

        // Treat ambiguous IDs as invalid instead of letting the same ID resolve to different scopes.
        return files.GroupBy(file => file.Id).Where(group => group.Count() == 1).Select(group => group.Single()).ToArray();
    }

    public static byte[] RequestBlobs(IEnumerable<GitContextFile> files)
        => Utf8.GetBytes(string.Concat(files.Select(file => file.Hash + "\n")));

    public static IReadOnlyList<GitContextDocument> ReadDocuments(Guid company, string revision, DateTime commitTime,
        IEnumerable<GitContextFile> files, byte[] blobs)
    {
        var entries = new List<GitContextDocument>();
        var offset = 0;
        foreach (var file in files)
        {
            var end = Array.IndexOf(blobs, (byte)'\n', offset);
            if (end < 0) throw new ApiError(409, "Git was unable to return a committed context document.");
            var fields = Encoding.ASCII.GetString(blobs, offset, end - offset).Split(' ');
            offset = end + 1;
            if (fields is not [var hash, "blob", var size] || hash != file.Hash ||
                !int.TryParse(size, out var length) || length != file.Size || blobs.Length - offset <= length)
                throw new ApiError(409, "A committed context document is missing or inconsistent.");
            string? markdown = null;
            try { markdown = Utf8.GetString(blobs, offset, length); }
            catch (DecoderFallbackException) { }
            offset += length + 1;
            if (markdown is null) continue;
            var document = Parse(file, company, revision, commitTime, markdown);
            if (document is not null) entries.Add(new(file, document));
        }
        return entries;
    }

    public static byte[] Serialize(ContextEntry entry)
    {
        var metadata = new Metadata(entry.Id, entry.Kind, entry.Title, entry.SourceRef, entry.CreatedAt, entry.UpdatedAt);
        return Utf8.GetBytes(Header + JsonSerializer.Serialize(metadata, Json) + " -->\n\n" + entry.Body);
    }

    private static ContextEntry? Parse(GitContextFile file, Guid company, string revision, DateTime commitTime, string markdown)
    {
        Metadata? metadata;
        var firstLine = markdown.IndexOf('\n');
        if (markdown.StartsWith(Header, StringComparison.Ordinal))
        {
            if (firstLine < 0) return null;
            var comment = markdown[Header.Length..firstLine].TrimEnd();
            if (!comment.EndsWith(" -->", StringComparison.Ordinal)) return null;
            try { metadata = JsonSerializer.Deserialize<Metadata>(comment[..^4], Json); }
            catch (JsonException) { return null; }
            if (metadata is null || metadata.Id != file.Id || string.IsNullOrWhiteSpace(metadata.Title) ||
                metadata.Title.Length > 180 || !Kinds.Contains(metadata.Kind) || metadata.SourceRef?.Length > 800 ||
                metadata.CreatedAt == default || metadata.UpdatedAt < metadata.CreatedAt) return null;
            markdown = markdown[(firstLine + 1)..];
            if (markdown.StartsWith("\r\n", StringComparison.Ordinal)) markdown = markdown[2..];
            else if (markdown.StartsWith('\n')) markdown = markdown[1..];
        }
        else
        {
            var heading = markdown.Split('\n', 50).FirstOrDefault(line => line.StartsWith("# ", StringComparison.Ordinal))?[2..].Trim();
            var title = string.IsNullOrWhiteSpace(heading) ? Path.GetFileNameWithoutExtension(file.Path) : heading;
            if (title.Length > 180) title = title[..180];
            metadata = new(file.Id, "wiki", title, file.Path, commitTime, commitTime);
        }
        return new ContextEntry(metadata.Id, company, file.Scope.AgentId, metadata.Kind, metadata.Title, markdown,
            metadata.SourceRef, metadata.CreatedAt, metadata.UpdatedAt, file.Scope.DepartmentId,
            file.Scope.TeamId, file.Scope.RoleId, revision, file.Path);
    }

    private static bool TryParsePath(Guid company, string path, out Guid id, out GitScopeIds scope)
    {
        id = Guid.Empty;
        scope = GitScopeIds.Company;
        var pieces = path.Split('/');
        if (pieces.Length is < 2 or > 32 || pieces[0] != "context" || !MarkdownName().IsMatch(pieces[^1]))
            return false;
        var file = pieces[^1];
        if (pieces.Length == 2 || pieces[1] == "company" && pieces.Length >= 3 && ValidFolders(pieces[2..^1]))
        {
            id = FileId(company, path, file);
            return true;
        }

        if (pieces.Length < 4 || !Guid.TryParseExact(pieces[2], "D", out var scopedId) || scopedId == Guid.Empty ||
            !ValidFolders(pieces[3..^1])) return false;
        var group = pieces[1];
        scope = group switch
        {
            "agents" => new(scopedId, null, null, null),
            "departments" => new(null, scopedId, null, null),
            "teams" => new(null, null, scopedId, null),
            "roles" => new(null, null, null, scopedId),
            _ => GitScopeIds.Company,
        };
        if (scope == GitScopeIds.Company) return false;
        id = FileId(company, path, file);
        return true;
    }

    private static bool ValidFolders(string[] folders) =>
        folders.All(folder => MarkdownName().IsMatch(folder + ".md"));

    private static Guid FileId(Guid company, string path, string file)
    {
        if (Guid.TryParseExact(file[..^3], "D", out var fromName) && fromName != Guid.Empty) return fromName;
        var hash = SHA256.HashData(Utf8.GetBytes($"{company:D}\n{path}"));
        return new Guid(hash.AsSpan(0, 16));
    }
}
