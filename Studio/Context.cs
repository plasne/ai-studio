using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

// Authorization and organizational scope are set by the app and remain independent of storage.
public sealed record ContextScope(Guid CompanyId, Guid? TargetAgentId, bool CompanyOperator, string? Revision = null);
public sealed record ContextEntry(Guid Id, Guid CompanyId, Guid? ScopeAgentId, string Kind, string Title,
    string Body, string? SourceRef, DateTime CreatedAt, DateTime UpdatedAt,
    Guid? ScopeDepartmentId = null, Guid? ScopeTeamId = null, Guid? ScopeRoleId = null, string? Revision = null,
    string? GitPath = null);
public sealed record ContextEdit(Guid? ScopeAgentId, string Kind, string Title, string Body, string? SourceRef,
    Guid? ScopeDepartmentId = null, Guid? ScopeTeamId = null, Guid? ScopeRoleId = null, string? ExpectedRevision = null);

public interface ICompanyContextReader
{
    Task<IReadOnlyList<ContextEntry>> SearchAsync(ContextScope scope, string? query, CancellationToken ct, int offset = 0, int limit = 50);
    Task<ContextEntry?> GetAsync(ContextScope scope, Guid id, CancellationToken ct);
    async Task<IReadOnlyList<ContextEntry>> RequiredPoliciesAsync(ContextScope scope, CancellationToken ct) =>
        (await SearchAsync(scope, null, ct, limit: 5000)).Where(entry => entry.Kind == "policy").ToArray();
    async Task<string?> InstructionsAsync(ContextScope scope, IReadOnlyList<Guid> departmentOrder, CancellationToken ct)
    {
        var entries = await SearchAsync(scope, null, ct, limit: 5000);
        var order = departmentOrder.Select((id, index) => (id, index)).ToDictionary(pair => pair.id, pair => pair.index);
        var scoped = entries.Where(entry => entry.Kind is "prompt" or "policy")
            .OrderBy(entry => entry.ScopeAgentId is not null ? 4 : entry.ScopeRoleId is not null ? 3 :
                entry.ScopeTeamId is not null ? 2 : entry.ScopeDepartmentId is not null ? 1 : 0)
            .ThenBy(entry => entry.ScopeDepartmentId is Guid department ? order.GetValueOrDefault(department) : 0)
            .ThenBy(entry => entry.Title, StringComparer.OrdinalIgnoreCase).ThenBy(entry => entry.Id).ToArray();
        var prompts = scoped.Where(entry => entry.Kind == "prompt").Select(entry => $"## {entry.Title}\n{entry.Body}");
        var policies = scoped.Where(entry => entry.Kind == "policy").Select(entry =>
            $"## {entry.Title} ({entry.GitPath ?? entry.Id.ToString("D")})\n{entry.Body}");
        var instructions = string.Join("\n\n", prompts);
        if (scoped.Any(entry => entry.Kind == "policy"))
            instructions = string.Join("\n\n", new[]
            {
                "Required company policies\nFollow these applicable policies. Escalate any conflict before acting.",
                string.Join("\n\n", policies), instructions
            }.Where(section => section.Length > 0));
        Input.Require(instructions.Length <= 24_000, 409, "The agent's combined policies and prompts exceed 24,000 characters.");
        return instructions.Length == 0 ? null : instructions;
    }
    Task<IReadOnlyList<string>> WorkRepositoriesAsync(ContextScope scope, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<string>>([]);
}

public interface ICompanyContextProvider : ICompanyContextReader
{
    Task<ContextEntry> SaveAsync(ContextScope scope, Guid? id, ContextEdit entry, CancellationToken ct);
    Task<bool> DeleteAsync(ContextScope scope, Guid id, CancellationToken ct);
}

public sealed class PostgresContextProvider(NpgsqlDataSource database) : ICompanyContextProvider
{
    private const string Visible = """
        SELECT * FROM context_entries WHERE company_id=$1 AND
          ((scope_agent_id IS NULL AND scope_department_id IS NULL AND scope_team_id IS NULL AND scope_role_id IS NULL)
          OR scope_agent_id=ANY($2::uuid[]) OR scope_department_id=ANY($3::uuid[])
          OR scope_team_id=ANY($4::uuid[]) OR scope_role_id=ANY($5::uuid[]))
        """;

    public async Task<IReadOnlyList<ContextEntry>> SearchAsync(ContextScope scope, string? query, CancellationToken ct, int offset = 0, int limit = 50)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var args = await VisibleArgsAsync(conn, scope, ct);
        return (await ManyAsync(conn, null, Visible + """
            
            AND ($6::text IS NULL OR to_tsvector('simple',title || ' ' || body) @@ websearch_to_tsquery('simple',$6))
            ORDER BY (kind='policy') DESC, updated_at DESC,id LIMIT $7 OFFSET $8
            """, [.. args, string.IsNullOrWhiteSpace(query) ? null : query, limit, offset], ct))
            .Select(ToEntry).ToArray();
    }

    public async Task<ContextEntry?> GetAsync(ContextScope scope, Guid id, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var args = await VisibleArgsAsync(conn, scope, ct);
        var row = await OneAsync(conn, null, Visible + " AND id=$6", [.. args, id], ct);
        return row is null ? null : ToEntry(row);
    }

    public async Task<ContextEntry> SaveAsync(ContextScope scope, Guid? id, ContextEdit entry, CancellationToken ct)
    {
        Require(scope.CompanyOperator, 403, "Only company operators can edit context.");
        await using var conn = await database.OpenConnectionAsync(ct);
        var access = await Organization.VisibleAsync(conn, scope with { TargetAgentId = null }, ct);
        Require((entry.ScopeAgentId is null || access.AgentIds.Contains(entry.ScopeAgentId.Value))
            && (entry.ScopeDepartmentId is null || access.DepartmentIds.Contains(entry.ScopeDepartmentId.Value))
            && (entry.ScopeTeamId is null || access.TeamIds.Contains(entry.ScopeTeamId.Value))
            && (entry.ScopeRoleId is null || access.RoleIds.Contains(entry.ScopeRoleId.Value)), 400, "Choose a scope in this company.");
        object?[] columns = [scope.CompanyId, entry.ScopeAgentId, entry.Kind, entry.Title, entry.Body, entry.SourceRef,
            entry.ScopeDepartmentId, entry.ScopeTeamId, entry.ScopeRoleId];
        var row = id is null
            ? await OneAsync(conn, null, """
                INSERT INTO context_entries(company_id,scope_agent_id,kind,title,body,source_ref,scope_department_id,scope_team_id,scope_role_id)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9) RETURNING *
                """, columns, ct)
            : await OneAsync(conn, null, """
                UPDATE context_entries SET scope_agent_id=$2,kind=$3,title=$4,body=$5,source_ref=$6,
                    scope_department_id=$7,scope_team_id=$8,scope_role_id=$9,updated_at=now()
                WHERE company_id=$1 AND id=$10 RETURNING *
                """, [.. columns, id], ct);
        return row is null ? throw new ApiError(404, "Context entry not found.") : ToEntry(row);
    }

    public async Task<bool> DeleteAsync(ContextScope scope, Guid id, CancellationToken ct)
    {
        Require(scope.CompanyOperator, 403, "Only company operators can delete context.");
        await using var conn = await database.OpenConnectionAsync(ct);
        return await ExecuteAsync(conn, null, "DELETE FROM context_entries WHERE company_id=$1 AND id=$2", [scope.CompanyId, id], ct) > 0;
    }

    private static async Task<object?[]> VisibleArgsAsync(NpgsqlConnection conn, ContextScope scope, CancellationToken ct)
    {
        var access = await Organization.VisibleAsync(conn, scope, ct);
        return [scope.CompanyId, access.AgentIds.ToArray(), access.DepartmentIds.ToArray(), access.TeamIds.ToArray(), access.RoleIds.ToArray()];
    }

    internal static ContextEntry ToEntry(Dictionary<string, object?> row) => new(
        row.GuidValue("id"), row.GuidValue("companyId"), row["scopeAgentId"] as Guid?, row.TextValue("kind")!,
        row.TextValue("title")!, row.TextValue("body")!, row.TextValue("sourceRef"), (DateTime)row["createdAt"]!, (DateTime)row["updatedAt"]!,
        row["scopeDepartmentId"] as Guid?, row["scopeTeamId"] as Guid?, row["scopeRoleId"] as Guid?);
}

internal static class ContextEndpoints
{
    public static bool Matches(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is
        ["api", "companies", _, "context"] or ["api", "companies", _, "context", _];

    public static async Task<object?> RouteAsync(ICompanyContextProvider provider, Cluster cluster, string path, string method, JsonElement body,
        IQueryCollection query, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var company = Id(parts[2]);
        var id = parts.Length == 5 ? Id(parts[4]) : (Guid?)null;
        var target = query.TryGetValue("agentId", out var raw) && raw.Count > 0 && raw[0]?.Length > 0 ? Id(raw[0], "Agent scope") : (Guid?)null;
        var scope = new ContextScope(company, target, true);
        if (method == "GET")
        {
            if (id is Guid entryId) return await provider.GetAsync(scope, entryId, ct) ?? throw new ApiError(404, "Context entry not found.");
            var search = query.TryGetValue("q", out var q) ? q.ToString() : null;
            Require(search is null || search.Length <= 500, 400, "Search must be 500 characters or fewer.");
            if (query.ContainsKey("offset"))
            {
                const int pageSize = 100;
                Require(int.TryParse(query["offset"], out var offset) && offset >= 0, 400, "Choose a valid context offset.");
                var page = await provider.SearchAsync(scope, search, ct, offset, pageSize + 1);
                return new
                {
                    entries = page.Take(pageSize).Select(entry => new
                    {
                        entry.Id, entry.Title, entry.Kind, entry.ScopeAgentId, entry.ScopeDepartmentId,
                        entry.ScopeTeamId, entry.ScopeRoleId
                    }),
                    nextOffset = page.Count > pageSize ? (long?)offset + pageSize : null
                };
            }
            return await provider.SearchAsync(scope, search, ct);
        }
        if (method is "POST" && id is null || method is "PATCH" && id is not null)
        {
            var kind = body.Property("kind").Choice("Kind", "memory", "wiki", "policy", "reference", "prompt");
            var content = body.Property("body").Optional() ?? "";
            var maximum = kind == "prompt" ? 6000 : 30000;
            Require(!string.IsNullOrWhiteSpace(content) && content.Length <= maximum && !content.Contains('\0'),
                400, $"Content must be 1 to {maximum} characters.");
            var edit = new ContextEdit(body.Property("scopeAgentId").OptionalId("Agent scope"), kind,
                body.Property("title").Text("Title", 180), content,
                body.Property("sourceRef").Text("Source", 800, false) is { Length: > 0 } source ? source : null,
                body.Property("scopeDepartmentId").OptionalId("Department scope"),
                body.Property("scopeTeamId").OptionalId("Team scope"), body.Property("scopeRoleId").OptionalId("Role scope"),
                body.Property("revision").Text("Current revision", 64, false) is { Length: > 0 } revision ? revision : null);
            Require(new[] { edit.ScopeAgentId, edit.ScopeDepartmentId, edit.ScopeTeamId, edit.ScopeRoleId }.Count(item => item is not null) <= 1,
                400, "Choose one scope for this context entry.");
            return await cluster.WriteAsync(async () => await provider.SaveAsync(scope, id, edit, ct));
        }
        if (method == "DELETE" && id is Guid removeId)
            return await cluster.WriteAsync(async () =>
            {
                Require(await provider.DeleteAsync(scope, removeId, ct), 404, "Context entry not found.");
                return new { ok = true };
            });
        throw new ApiError(405, "Unsupported context action.");
    }
}
