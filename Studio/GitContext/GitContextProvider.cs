using System.Collections.Concurrent;
using System.Globalization;
using static AiStudio.GitContextProcess;

namespace AiStudio;

public sealed record GitContextRepository(string Path, string? Revision = null);

public sealed record GitContextAccess(IReadOnlySet<Guid> AgentIds, IReadOnlySet<Guid> DepartmentIds,
    IReadOnlySet<Guid> TeamIds, IReadOnlySet<Guid> RoleIds);

/// <summary>Uses committed company Markdown where a Git repository is configured.</summary>
public sealed class GitContextProvider(
    ICompanyContextProvider fallback,
    Func<Guid, CancellationToken, Task<GitContextRepository?>> resolveRepository,
    Func<ContextScope, CancellationToken, Task<GitContextAccess>> resolveAccess,
    Func<Guid, GitContextRepository, string, CancellationToken, Task>? recordRevision = null) : ICompanyContextProvider
{
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _writers = new();

    public static async Task<string> ValidateRepositoryAsync(string path, CancellationToken ct)
    {
        Input.Require(!string.IsNullOrWhiteSpace(path) && Path.IsPathFullyQualified(path) && Directory.Exists(path),
            400, "Choose an existing local Git checkout or bare repository by absolute path.");
        var bare = await TextAsync(path, ["rev-parse", "--is-bare-repository"], ct);
        var prefix = bare == "false" ? await TextAsync(path, ["rev-parse", "--show-prefix"], ct) : "";
        Input.Require(bare is "true" or "false" && prefix.Length == 0, 400,
            "Choose the root of the Git checkout or a bare repository.");
        return await ResolveRevisionAsync(path, "HEAD", ct);
    }

    public async Task<IReadOnlyList<ContextEntry>> SearchAsync(ContextScope scope, string? query, CancellationToken ct, int offset = 0, int limit = 50)
    {
        var repository = await ResolveForScopeAsync(scope, ct);
        if (repository is null) return await fallback.SearchAsync(scope, query, ct, offset, limit);
        var access = await resolveAccess(scope, ct);
        var revision = await ReadRevisionAsync(repository, scope, ct);
        var documents = await ReadAsync(repository.Path, revision, scope.CompanyId, access, null, ct);
        var words = string.IsNullOrWhiteSpace(query) ? [] : query.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return documents.Select(document => document.Entry)
            .Where(entry => words.All(word => Match(entry, word.Trim('"'))))
            .OrderByDescending(entry => entry.Kind == "policy").ThenByDescending(entry => entry.UpdatedAt)
            .ThenBy(entry => entry.Id).Skip(offset).Take(limit).ToArray();
    }

    public async Task<ContextEntry?> GetAsync(ContextScope scope, Guid id, CancellationToken ct)
    {
        var repository = await ResolveForScopeAsync(scope, ct);
        if (repository is null) return await fallback.GetAsync(scope, id, ct);
        var access = await resolveAccess(scope, ct);
        var revision = await ReadRevisionAsync(repository, scope, ct);
        return (await ReadAsync(repository.Path, revision, scope.CompanyId, access, id, ct)).SingleOrDefault()?.Entry;
    }

    public async Task<IReadOnlyList<string>> WorkRepositoriesAsync(ContextScope scope, CancellationToken ct)
    {
        var repository = await ResolveForScopeAsync(scope, ct);
        if (repository is null) return [];
        var revision = await ReadRevisionAsync(repository, scope, ct);
        var definition = await CompanyConfiguration.ReadDefinitionAsync(repository with { Revision = revision }, scope.CompanyId, ct);
        if (definition is null) return [];
        using var document = System.Text.Json.JsonDocument.Parse(definition);
        return document.RootElement.GetProperty("repositories").EnumerateArray()
            .Select(entry => entry.GetProperty("alias").GetString()!)
            .OrderBy(alias => alias, StringComparer.Ordinal).ToArray();
    }

    public async Task<ContextEntry> SaveAsync(ContextScope scope, Guid? id, ContextEdit entry, CancellationToken ct)
    {
        Input.Require(scope.CompanyOperator, 403, "Only company operators can edit context.");
        Input.Require(scope.Revision is null, 409, "A pinned context revision is read-only.");
        var mutex = _writers.GetOrAdd(scope.CompanyId, _ => new SemaphoreSlim(1));
        await mutex.WaitAsync(ct);
        try
        {
            var repository = await ResolveForScopeAsync(scope, ct);
            if (repository is null)
            {
                Input.Require(id is not null && entry.Kind != "prompt", 409, "Link a company repository before adding context or prompts.");
                return await fallback.SaveAsync(scope, id, entry, ct);
            }
            EnsureCanPublish(repository);
            var access = await resolveAccess(scope, ct);
            var placement = GitScopeIds.FromEdit(entry);
            Input.Require(placement.VisibleTo(access), 404, "This context scope is unavailable in the company.");
            var branch = ContextBranch(scope.CompanyId);
            var (baseCommit, branchTip) = await EditingRevisionAsync(repository, scope, branch, ct);
            Input.Require(entry.ExpectedRevision is null || string.Equals(entry.ExpectedRevision, baseCommit, StringComparison.OrdinalIgnoreCase),
                409, "The company context revision changed. Reopen the record before editing.");
            var existing = id is Guid requested
                ? (await ReadAsync(repository.Path, baseCommit, scope.CompanyId, access, requested, ct)).SingleOrDefault()
                : null;
            Input.Require(id is null || existing is not null, 404, "Context entry not found.");
            var now = DateTime.UtcNow;
            var draft = new ContextEntry(id ?? Guid.NewGuid(), scope.CompanyId, entry.ScopeAgentId, entry.Kind, entry.Title,
                entry.Body, entry.SourceRef, existing?.Entry.CreatedAt ?? now, now, entry.ScopeDepartmentId, entry.ScopeTeamId,
                entry.ScopeRoleId, null);
            var oldFilename = existing?.File.Path;
            var filename = existing is not null && existing.File.Scope == placement
                ? existing.File.Path : $"{placement.Directory}/{draft.Id:D}.md";
            var revision = await CommitAsync(repository.Path, branch, baseCommit, branchTip,
                oldFilename == filename ? null : oldFilename, filename, GitContextDocuments.Serialize(draft),
                $"AI Studio: {(existing is null ? "add" : "edit")} context {draft.Id:D}", ct);
            await RecordRevisionAsync(scope.CompanyId, repository, revision);
            return draft with { Revision = revision, GitPath = filename };
        }
        finally { mutex.Release(); }
    }

    public async Task<bool> DeleteAsync(ContextScope scope, Guid id, CancellationToken ct)
    {
        Input.Require(scope.CompanyOperator, 403, "Only company operators can delete context.");
        Input.Require(scope.Revision is null, 409, "A pinned context revision is read-only.");
        var mutex = _writers.GetOrAdd(scope.CompanyId, _ => new SemaphoreSlim(1));
        await mutex.WaitAsync(ct);
        try
        {
            var repository = await ResolveForScopeAsync(scope, ct);
            if (repository is null) return await fallback.DeleteAsync(scope, id, ct);
            EnsureCanPublish(repository);
            var access = await resolveAccess(scope, ct);
            var branch = ContextBranch(scope.CompanyId);
            var (baseCommit, branchTip) = await EditingRevisionAsync(repository, scope, branch, ct);
            var existing = (await ReadAsync(repository.Path, baseCommit, scope.CompanyId, access, id, ct)).SingleOrDefault();
            if (existing is null) return false;
            var revision = await CommitAsync(repository.Path, branch, baseCommit, branchTip,
                existing.File.Path, null, null, $"AI Studio: remove context {id:D}", ct);
            await RecordRevisionAsync(scope.CompanyId, repository, revision);
            return true;
        }
        finally { mutex.Release(); }
    }

    private async Task<GitContextRepository?> ResolveForScopeAsync(ContextScope scope, CancellationToken ct)
    {
        Input.Require(scope.CompanyOperator || scope.TargetAgentId is not null, 403, "Agent context requires an agent identity.");
        var repository = await resolveRepository(scope.CompanyId, ct);
        if (repository is null)
        {
            Input.Require(scope.Revision is null, 409, "The Git repository pinned for this run is unavailable.");
            return null;
        }

        Input.Require(Path.IsPathFullyQualified(repository.Path) && Directory.Exists(repository.Path), 409,
            "The company context repository is unavailable on this install.");
        return repository;
    }

    private void EnsureCanPublish(GitContextRepository repository) =>
        Input.Require(repository.Revision is null || recordRevision is not null, 409,
            "Updating this Git context requires a revision store.");

    private async Task RecordRevisionAsync(Guid companyId, GitContextRepository expected, string revision)
    {
        if (recordRevision is null) return;
        try
        {
            // The commit is already durable. A dropped HTTP request must not leave its revision unrecorded.
            await recordRevision(companyId, expected, revision, CancellationToken.None);
        }
        catch (Exception exception)
        {
            Console.Error.WriteLine($"Could not record Git context revision {revision}: {exception.GetType().Name}.");
            var status = exception is ApiError { Status: 409 } ? 409 : 503;
            throw new ApiError(status, $"Git recorded context commit {revision}, but AI Studio could not save its revision. Reconcile the context branch and pin before editing again.");
        }
    }

    internal static string ContextBranch(Guid company) => $"refs/heads/ai-studio-context/{company:D}";

    private static bool Match(ContextEntry entry, string phrase) => entry.Title.Contains(phrase, StringComparison.OrdinalIgnoreCase)
        || entry.Body.Contains(phrase, StringComparison.OrdinalIgnoreCase)
        || entry.SourceRef?.Contains(phrase, StringComparison.OrdinalIgnoreCase) is true;

    private static async Task<string> ReadRevisionAsync(GitContextRepository repository, ContextScope scope, CancellationToken ct)
    {
        if ((scope.Revision ?? repository.Revision) is string pinned)
        {
            pinned = pinned.ToLowerInvariant();
            Input.Require(GitContextDocuments.ObjectId().IsMatch(pinned), 409, "Invalid Git context revision.");
            return await ResolveRevisionAsync(repository.Path, pinned, ct);
        }

        var branch = await TryResolveRevisionAsync(repository.Path, ContextBranch(scope.CompanyId), ct);
        return branch ?? await ResolveRevisionAsync(repository.Path, "HEAD", ct);
    }

    internal static async Task<(string Commit, string? BranchTip)> EditingRevisionAsync(GitContextRepository repository,
        ContextScope scope, string branch, CancellationToken ct)
    {
        var tip = await TryResolveRevisionAsync(repository.Path, branch, ct);
        var revision = await ReadRevisionAsync(repository, scope, ct);
        if (tip is not null && tip != revision)
        {
            var sharedAncestor = await TextAsync(repository.Path, ["merge-base", tip, revision], ct, allowNotFound: true);
            Input.Require(sharedAncestor == tip, 409,
                "The local AI Studio context branch has unrecorded work. Reconcile it before editing to preserve both histories.");
        }
        return (revision, tip);
    }

    private static async Task<string> ResolveRevisionAsync(string repository, string revision, CancellationToken ct)
        => await TryResolveRevisionAsync(repository, revision, ct)
            ?? throw new ApiError(409, revision == "HEAD" ? "The context repository needs an initial Git commit."
                : $"The committed context revision {revision} is unavailable in this checkout. Fetch or sync the context branch first.");

    private static async Task<string?> TryResolveRevisionAsync(string repository, string revision, CancellationToken ct)
    {
        var resolved = await TextAsync(repository, ["rev-parse", "--verify", "--quiet", "--end-of-options", revision + "^{commit}"],
            ct, allowNotFound: true);
        return GitContextDocuments.ObjectId().IsMatch(resolved) ? resolved : null;
    }

    private static async Task<IReadOnlyList<GitContextDocument>> ReadAsync(string repository, string revision, Guid company,
        GitContextAccess access, Guid? id, CancellationToken ct)
    {
        var tree = await RunAsync(repository, ["ls-tree", "-rlz", revision, "--", "context"], ct);
        var files = GitContextDocuments.Index(company, tree)
            .Where(file => (id is null || file.Id == id) && file.Scope.VisibleTo(access)).ToArray();
        if (files.Length == 0) return [];
        Input.Require(files.Length <= 5000 && files.Sum(file => (long)file.Size) < 22 * 1024 * 1024, 413,
            "This scope contains too much committed context for one request.");
        var time = await TextAsync(repository, ["show", "--no-show-signature", "--format=%ct", "--no-patch", revision], ct);
        var commitTime = long.TryParse(time, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? DateTimeOffset.FromUnixTimeSeconds(seconds).UtcDateTime : DateTime.UnixEpoch;
        var data = await RunAsync(repository, ["cat-file", "--batch"], ct, input: GitContextDocuments.RequestBlobs(files));
        return GitContextDocuments.ReadDocuments(company, revision, commitTime, files, data);
    }

    private static Task<string> CommitAsync(string repository, string branch, string baseCommit, string? branchTip,
        string? remove, string? filename, byte[]? markdown, string message, CancellationToken ct) =>
        CommitFilesAsync(repository, branch, baseCommit, branchTip, remove,
            filename is not null && markdown is not null ? [(filename, markdown)] : [], message, ct);

    internal static async Task<string> CommitFilesAsync(string repository, string branch, string baseCommit, string? branchTip,
        string? remove, IReadOnlyList<(string Path, byte[] Content)> files, string message, CancellationToken ct)
    {
        var worktrees = await TextAsync(repository, ["worktree", "list", "--porcelain", "-z"], ct);
        Input.Require(!worktrees.Split('\0').Contains($"branch {branch}", StringComparer.Ordinal), 409,
            "The AI Studio context branch is checked out. Switch that worktree to another branch before editing context in the app.");
        var scratch = Directory.CreateTempSubdirectory("ai-studio-context-").FullName;
        var index = Path.Combine(scratch, "index");
        try
        {
            await TextAsync(repository, ["read-tree", baseCommit], ct, index);
            if (remove is not null)
                await TextAsync(repository, ["update-index", "--force-remove", "--", remove], ct, index);
            foreach (var (filename, content) in files)
            {
                var hash = await TextAsync(repository, ["hash-object", "-w", "--stdin"], ct, input: content);
                Input.Require(GitContextDocuments.ObjectId().IsMatch(hash), 409, "Git returned an invalid context object.");
                await TextAsync(repository, ["update-index", "--add", "--cacheinfo", $"100644,{hash},{filename}"], ct, index);
            }

            var tree = await TextAsync(repository, ["write-tree"], ct, index);
            Input.Require(GitContextDocuments.ObjectId().IsMatch(tree), 409, "Git returned an invalid context tree.");
            var revision = await TextAsync(repository, ["commit-tree", tree, "-p", baseCommit, "-m", message], ct);
            Input.Require(GitContextDocuments.ObjectId().IsMatch(revision), 409, "Git returned an invalid context commit.");
            await TextAsync(repository, ["update-ref", branch, revision, branchTip ?? new string('0', revision.Length)], CancellationToken.None);
            return revision;
        }
        finally
        {
            Directory.Delete(scratch, recursive: true);
        }
    }
}
