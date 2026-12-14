using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed partial class CompanyRepositories(NpgsqlDataSource database, string? profilePath)
{
    readonly string _profilePath = Path.GetFullPath(profilePath ?? "relay.local.json");
    readonly SemaphoreSlim _profileWrite = new(1, 1);

    [GeneratedRegex(@"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AliasPattern();

    [GeneratedRegex(@"[^a-zA-Z0-9_-]+", RegexOptions.CultureInvariant)]
    private static partial Regex AliasSeparators();

    [GeneratedRegex(@"\A(?:[0-9a-fA-F]{40}|[0-9a-fA-F]{64})\z", RegexOptions.CultureInvariant)]
    private static partial Regex CommitPattern();

    public ICompanyContextProvider CreateProvider(ICompanyContextProvider fallback) => new GitContextProvider(
        fallback, ResolveAsync, AccessAsync, PinAsync);

    private async Task<GitContextAccess> AccessAsync(ContextScope scope, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        return await Organization.VisibleAsync(conn, scope, ct);
    }

    private async Task<GitContextRepository?> ResolveAsync(Guid companyId, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var configuration = await ReadAsync(conn, companyId, ct);
        var alias = configuration.TextValue("alias");
        if (alias is null) return null;
        var path = configuration.TextValue("path");
        Require(!string.IsNullOrEmpty(path), 409, "This company uses Git context. Link its local checkout on this machine.");
        return new(path!, configuration.TextValue("revision"));
    }

    private async Task PinAsync(Guid companyId, GitContextRepository expected, string revision, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var updated = await ExecuteAsync(conn, tx, """
            UPDATE companies c SET context_repo_revision=$2
            WHERE c.id=$1 AND c.context_repo_revision IS NOT DISTINCT FROM $3::text AND EXISTS (
                SELECT 1 FROM company_context_locations l WHERE l.company_id=c.id
                    AND l.alias=c.context_repo_alias AND l.path=$4
            )
            """, [companyId, revision, expected.Revision, expected.Path], ct);
        Require(updated == 1, 409, "The repository or its recorded revision changed while saving context.");
        await tx.CommitAsync(ct);
    }

    public static bool Matches(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries) is ["api", "companies", _, "context-repository" or "work-repositories"];

    public async Task<object?> RouteAsync(Cluster cluster, HttpRequest request, string path, string method, JsonElement body, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var companyId = Id(parts[2], "Company");
        var context = parts[3] == "context-repository";
        if (method == "GET" && context)
        {
            await using var connection = await database.OpenConnectionAsync(ct);
            var configuration = await ReadAsync(connection, companyId, ct);
            try { LocalAccounts.RequireLocal(request); }
            catch (ApiError error) when (error.Status == 403) { configuration["path"] = null; }
            return configuration;
        }

        Require(method == "POST" || !context && method == "PATCH", 405, "Unsupported repository operation.");
        LocalAccounts.RequireLocal(request);
        var alias = body.Property("alias").Text("Repository alias", 80, required: method == "PATCH");
        Require(alias.Length == 0 || AliasPattern().IsMatch(alias), 400,
            "Use letters, digits, underscores, or hyphens for the repository alias.");
        if (method == "PATCH")
            return await SaveWorkRepositorySettingsAsync(cluster, companyId, alias, body, ct);

        var selectedPath = body.Property("path").Optional();
        var tracker = context ? null : TrackerRepository(body.Property("trackerRepository"));
        Require(!string.IsNullOrWhiteSpace(selectedPath) || tracker is not null, 400, "Choose a local checkout or a GitHub repository.");
        Require(selectedPath is null || selectedPath.Length <= 1600 && !selectedPath.Contains('\0'), 400, "Invalid checkout path.");
        var checkout = string.IsNullOrWhiteSpace(selectedPath) ? null : ResolvePath(selectedPath);
        var requested = body.Property("revision").Text("Revision", 64, false);
        Require(requested is "" or "HEAD" || CommitPattern().IsMatch(requested), 400, "Provide a full Git commit ID or HEAD.");
        Require(checkout is null || Directory.Exists(checkout), 404, "That local checkout directory does not exist.");

        if (!context)
        {
            if (checkout is not null) checkout = await CheckoutRootAsync(checkout, initialize: false, ct);
            var inferAlias = alias.Length == 0;
            await using var connection = await database.OpenConnectionAsync(ct);
            await Organization.RequireCompanyAsync(connection, companyId, ct);
            if (inferAlias)
            {
                tracker ??= await GitHubWorkTracker.RepositoryFromOriginAsync(checkout, ct);
                alias = await InferAliasAsync(connection, companyId, checkout, tracker, ct);
            }
            if (await OneAsync(connection, null, """
                SELECT id FROM company_work_repositories WHERE company_id=$1 AND alias=$2
                """, [companyId, alias], ct) is not null)
            {
                Require(!inferAlias, 409, "That repository name is already in use. Open the existing repository to link a local checkout.");
                Require(tracker is null && checkout is not null, 409, "This alias is already registered. Link its local Git checkout.");
                ProfileEditor.MapRepository(_profilePath, alias, checkout!);
                return new { alias };
            }
            tracker ??= await GitHubWorkTracker.RepositoryFromOriginAsync(checkout, ct);
            return await cluster.WriteAsync(async () =>
            {
                await using var tx = await connection.BeginTransactionAsync(ct);
                var source = await CompanyConfiguration.RequireCheckoutAsync(connection, tx, companyId, ct);
                var inserted = await ExecuteAsync(connection, tx, """
                    INSERT INTO company_work_repositories(company_id,alias,tracker_repository) VALUES ($1,$2,$3) ON CONFLICT DO NOTHING
                    """, [companyId, alias, tracker], ct);
                Require(inserted == 1, 409, "This alias is already registered.");
                if (checkout is not null) ProfileEditor.MapRepository(_profilePath, alias, checkout);
                await CompanyConfiguration.RecordAsync(connection, tx, companyId, source, "register work repository", ct);
                await tx.CommitAsync(CancellationToken.None);
                return new { alias };
            });
        }
        if (cluster.IsFollower) return await SaveAsync(companyId, alias, checkout!, requested, false, ct);
        return await cluster.WriteAsync(() => SaveAsync(companyId, alias, checkout!, requested, true, ct));
    }

    internal async Task RefreshIssueSourcesAsync(Cluster cluster, NpgsqlConnection conn, Guid company,
        string? alias, CancellationToken ct)
    {
        if (!cluster.IsLeader) return;
        var missing = await ManyAsync(conn, null, """
            SELECT id,alias FROM company_work_repositories
            WHERE company_id=$1 AND tracker_repository IS NULL AND ($2::text IS NULL OR alias=$2)
            """, [company, alias], ct);
        if (missing.Count == 0) return;

        JsonObject? mappings;
        try { mappings = ProfileEditor.Read(_profilePath)["repositories"] as JsonObject; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException)
        {
            return;
        }
        if (mappings is null) return;
        var detected = new List<(Guid Id, string Repository)>();
        foreach (var repository in missing)
        {
            if (mappings[repository.TextValue("alias")!] is not JsonValue value ||
                !value.TryGetValue<string>(out var path) || string.IsNullOrWhiteSpace(path)) continue;
            string checkout;
            try { checkout = ProfileEditor.ResolveRepositoryPath(_profilePath, path); }
            catch (Exception error) when (error is ArgumentException or NotSupportedException) { continue; }
            var origin = await GitHubWorkTracker.RepositoryFromOriginAsync(checkout, ct);
            if (origin is not null) detected.Add((repository.GuidValue("id"), origin));
        }
        if (detected.Count == 0) return;

        try
        {
            await cluster.WriteAsync(async () =>
            {
                await using var tx = await conn.BeginTransactionAsync(ct);
                var source = await CompanyConfiguration.RequireCheckoutAsync(conn, tx, company, ct);
                foreach (var (id, repository) in detected)
                    await ExecuteAsync(conn, tx, """
                        UPDATE company_work_repositories SET tracker_repository=$3
                        WHERE company_id=$1 AND id=$2 AND tracker_repository IS NULL
                        """, [company, id, repository], ct);
                await CompanyConfiguration.RecordAsync(conn, tx, company, source, "detect GitHub issue repositories", ct);
                await tx.CommitAsync(CancellationToken.None);
                return null;
            });
        }
        catch (ApiError error) when (error.Status == 409)
        {
            // The leader or company checkout may be changing. A later lookup will try again.
        }
    }

    private static async Task<string> InferAliasAsync(NpgsqlConnection conn, Guid company, string? checkout, string? tracker, CancellationToken ct)
    {
        var registered = await ManyAsync(conn, null, """
            SELECT alias,tracker_repository FROM company_work_repositories WHERE company_id=$1
            UNION ALL
            SELECT context_repo_alias,NULL FROM companies WHERE id=$1 AND context_repo_alias IS NOT NULL
            """, [company], ct);
        Require(tracker is null || !registered.Any(row => row.TextValue("trackerRepository") == tracker), 409,
            "This GitHub repository is already linked. Open it to map a local checkout.");
        var used = registered.Select(row => row.TextValue("alias")).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var name = tracker is not null ? tracker.Split('/')[1] : Path.GetFileName(Path.TrimEndingDirectorySeparator(checkout!));
        var alias = AliasSeparators().Replace(name, "-").TrimStart('-', '_').ToLowerInvariant();
        if (alias.Length == 0) alias = "repository";
        if (alias.Length > 80) alias = alias[..80];
        if (!used.Contains(alias)) return alias;
        Require(tracker is not null, 409, "That folder name is already in use. Open the existing repository to link a local checkout.");
        var qualified = AliasSeparators().Replace(tracker!, "-").ToLowerInvariant();
        if (qualified.Length <= 80 && !used.Contains(qualified)) return qualified;
        var prefix = alias[..Math.Min(alias.Length, 67)];
        return $"{prefix}-{Digest(tracker!)[..12]}";
    }

    private static string? TrackerRepository(JsonElement value) =>
        value.Text("GitHub repository", 300, required: false) is { Length: > 0 } repository
            ? GitHubWorkTracker.RepositoryName(repository) : null;

    private Task<object?> SaveWorkRepositorySettingsAsync(Cluster cluster, Guid company, string alias, JsonElement body, CancellationToken ct)
    {
        var value = body.Property("sparsePaths");
        var trackerValue = body.Property("trackerRepository");
        var updatePaths = value.ValueKind != JsonValueKind.Undefined;
        var updateTracker = trackerValue.ValueKind != JsonValueKind.Undefined;
        Require(updatePaths || updateTracker, 400, "Choose a repository setting to update.");
        Require(!updatePaths || value.ValueKind == JsonValueKind.Array && value.GetArrayLength() <= 100, 400,
            "Provide up to 100 repository-relative directories.");
        var paths = updatePaths ? value.EnumerateArray().Select(item => item.Text("Directory", 240))
            .Distinct(StringComparer.Ordinal).ToArray() : [];
        var tracker = TrackerRepository(trackerValue);
        foreach (var path in paths)
            Require(path.Split('/').All(segment => segment.Length != 0 && segment is not ("." or "..") &&
                !string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase)) &&
                !path.Any(char.IsControl) && path.IndexOfAny(['\\', ':']) < 0 && !path.StartsWith('"'), 400,
                "Enter repository-relative directory paths using forward slashes.");
        return cluster.WriteAsync(async () =>
        {
            await using var connection = await database.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            var source = await CompanyConfiguration.RequireCheckoutAsync(connection, tx, company, ct);
            var updated = await ExecuteAsync(connection, tx, """
                UPDATE company_work_repositories SET
                    sparse_paths=CASE WHEN $3 THEN $4::jsonb ELSE sparse_paths END,
                    tracker_repository=CASE WHEN $5 THEN $6::text ELSE tracker_repository END
                WHERE company_id=$1 AND alias=$2
                """, [company, alias, updatePaths, paths.Length == 0 ? null : JsonSerializer.SerializeToElement(paths),
                updateTracker, tracker], ct);
            Require(updated == 1, 404, "Work repository not found.");
            await CompanyConfiguration.RecordAsync(connection, tx, company, source, "configure work repository", ct);
            await tx.CommitAsync(CancellationToken.None);
            return new { alias };
        });
    }

    private async Task<object?> SaveAsync(Guid companyId, string alias, string checkout, string requested,
        bool canSetPin, CancellationToken ct)
    {
        await _profileWrite.WaitAsync(ct);
        try
        {
            await using var conn = await database.OpenConnectionAsync(ct);
            await using var tx = await conn.BeginTransactionAsync(ct);
            var current = await OneAsync(conn, tx, "SELECT context_repo_alias,context_repo_revision FROM companies WHERE id=$1 FOR UPDATE", [companyId], ct)
                ?? throw new ApiError(404, "Company not found.");
            var oldAlias = current.TextValue("contextRepoAlias");
            var oldRevision = current.TextValue("contextRepoRevision");
            if (alias == "") alias = oldAlias ?? $"company-{companyId:N}";
            Require(canSetPin || oldAlias == alias && oldRevision is not null && requested == "", 409,
                "Set the company repository and revision on the leader first. A follower only links the local checkout.");
            var initialize = canSetPin && oldAlias is null && oldRevision is null && requested == "";
            (checkout, var head) = await PrepareCheckoutAsync(checkout, initialize, ct);
            var pin = canSetPin
                ? (requested == "HEAD" ? head : requested.Length != 0 ? requested : oldAlias == alias && oldRevision is not null ? oldRevision : head)
                : oldRevision!;
            await RequireCommitAsync(checkout, pin, ct);
            if (requested == "HEAD" && oldAlias == alias && oldRevision is not null && oldRevision != pin)
            {
                var ancestor = await GitContextProcess.TextAsync(checkout, ["merge-base", oldRevision, pin], ct, allowNotFound: true);
                Require(string.Equals(ancestor, oldRevision, StringComparison.OrdinalIgnoreCase), 409,
                    "The checked-out branch must include the current company context commit. Reconcile the branches before updating.");
            }
            var selected = new GitContextRepository(checkout, pin);
            var definition = canSetPin ? await CompanyConfiguration.ReadDefinitionAsync(selected, companyId, ct) : null;
            if (canSetPin && oldRevision is not null && oldRevision != pin)
            {
                await RequireCommitAsync(checkout, oldRevision, ct);
                var previous = await CompanyConfiguration.ReadDefinitionAsync(new(checkout, oldRevision), companyId, ct);
                Require(previous == definition, 409, "The selected commit changes the managed company definition. Edit company configuration in AI Studio.");
            }
            ProfileEditor.MapRepository(_profilePath, alias, checkout);
            if (canSetPin)
                await ExecuteAsync(conn, tx, "UPDATE companies SET context_repo_alias=$2,context_repo_revision=$3 WHERE id=$1",
                    [companyId, alias, pin], ct);
            await ExecuteAsync(conn, tx, """
                INSERT INTO company_context_locations(company_id,alias,path) VALUES ($1,$2,$3)
                ON CONFLICT(company_id) DO UPDATE SET alias=EXCLUDED.alias,path=EXCLUDED.path
                """, [companyId, alias, checkout], ct);
            if (canSetPin && definition is null)
            {
                await ExecuteAsync(conn, tx, """
                    INSERT INTO company_work_repositories(company_id,alias)
                    SELECT DISTINCT company_id,repository FROM work WHERE company_id=$1 AND repository IS NOT NULL AND repository<>$2
                    ON CONFLICT DO NOTHING
                    """, [companyId, alias], ct);
                pin = await CompanyConfiguration.RecordAsync(conn, tx, companyId, selected,
                    "record company definition", ct, migrateLegacyContext: oldAlias is null);
            }
            await tx.CommitAsync(CancellationToken.None);
            return new { alias, revision = pin, path = checkout };
        }
        finally { _profileWrite.Release(); }
    }

    private static async Task<string> CheckoutRootAsync(string checkout, bool initialize, CancellationToken ct)
    {
        var gitMarker = Path.Combine(checkout, ".git");
        string root;
        try
        {
            root = await GitContextProcess.TextAsync(checkout, ["rev-parse", "--show-toplevel"], ct);
        }
        catch (ApiError error) when (error.Status == 409 && !Path.Exists(gitMarker))
        {
            Require(initialize, 400, "Choose the root of an existing local Git checkout.");
            Require(!Directory.EnumerateFileSystemEntries(checkout).Any(path => Path.GetFileName(path) != ".DS_Store"),
                400, "Choose an empty folder to create the company repository, or select an existing Git checkout.");
            await GitContextProcess.TextAsync(checkout, ["init", "--quiet", "."], ct);
            root = await GitContextProcess.TextAsync(checkout, ["rev-parse", "--show-toplevel"], ct);
        }

        Require((await GitContextProcess.TextAsync(checkout, ["rev-parse", "--show-prefix"], ct)).Length == 0,
            400, "Choose the root of the Git checkout.");
        return Path.TrimEndingDirectorySeparator(root);
    }

    private static async Task<(string Root, string Head)> PrepareCheckoutAsync(string checkout, bool initialize, CancellationToken ct)
    {
        var root = await CheckoutRootAsync(checkout, initialize, ct);
        var head = await GitContextProcess.TextAsync(root, ["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], ct, allowNotFound: true);
        if (head.Length == 0)
        {
            Require(initialize, 400, "Choose a Git checkout with a commit to link.");
            await GitContextProcess.TextAsync(root, ["symbolic-ref", "HEAD"], ct);
            var tree = await GitContextProcess.TextAsync(root, ["mktree"], ct);
            Require(GitContextDocuments.ObjectId().IsMatch(tree), 409, "Git returned an invalid initial tree.");
            head = await GitContextProcess.TextAsync(root, ["commit-tree", tree, "-m", "Initialize AI Studio company repository"], ct);
            Require(GitContextDocuments.ObjectId().IsMatch(head), 409, "Git returned an invalid initial commit.");
            await GitContextProcess.TextAsync(root, ["update-ref", "HEAD", head, new string('0', head.Length)], ct);
        }
        return (root, head);
    }

    private static async Task RequireCommitAsync(string checkout, string pin, CancellationToken ct)
    {
        try
        {
            var resolved = await GitContextProcess.TextAsync(checkout, ["rev-parse", "--verify", pin + "^{commit}"], ct);
            Require(string.Equals(pin, resolved, StringComparison.OrdinalIgnoreCase), 409, "Fetch the pinned company commit into this checkout.");
        }
        catch (ApiError error) when (error.Status is 404 or 409)
        {
            throw new ApiError(409, "Fetch the pinned company commit into this checkout before linking it.");
        }
    }

    private static string ResolvePath(string value)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.GetFullPath(value[2..], home)
            : Path.GetFullPath(value);
    }

    private static async Task<Dictionary<string, object?>> ReadAsync(NpgsqlConnection conn, Guid company, CancellationToken ct) =>
        await OneAsync(conn, null, """
            SELECT c.context_repo_alias AS alias,c.context_repo_revision AS revision,l.path
            FROM companies c LEFT JOIN company_context_locations l ON l.company_id=c.id AND l.alias=c.context_repo_alias
            WHERE c.id=$1
            """, [company], ct) ?? throw new ApiError(404, "Company not found.");
}
