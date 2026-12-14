using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed class Organization(NpgsqlDataSource database)
{
    public static bool Matches(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is
        ["api", "companies", _, "organization"] or ["api", "companies", _, "organization", _] or
        ["api", "companies", _, "organization", "agents" or "departments" or "teams" or "roles" or "repositories", _];

    public async Task<object?> RouteAsync(Cluster cluster, string path, string method, JsonElement body, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var company = Id(parts[2]);
        await using var conn = await database.OpenConnectionAsync(ct);
        await RequireCompanyAsync(conn, company, ct);
        if (method == "GET" && parts.Length == 4)
            return new
            {
                departments = await ManyAsync(conn, null, "SELECT * FROM departments WHERE company_id=$1 ORDER BY lower(name),id", [company], ct),
                teams = await ManyAsync(conn, null, "SELECT * FROM teams WHERE company_id=$1 ORDER BY lower(name),id", [company], ct),
                roles = await ManyAsync(conn, null, "SELECT * FROM roles WHERE company_id=$1 ORDER BY lower(name),id", [company], ct)
            };
        return await cluster.WriteAsync(async () =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            var repository = await CompanyConfiguration.RequireCheckoutAsync(conn, tx, company, ct);
            try
            {
                object? result;
                if (method == "DELETE" && parts.Length == 6)
                {
                    await DeleteItemAsync(conn, tx, company, repository, parts[4], parts[5], ct);
                    result = new { ok = true };
                }
                else if (method == "PATCH" && parts is ["api", "companies", _, "organization", "agents", var agentId])
                {
                    var assignment = await AgentAssignmentsAsync(conn, tx, company, body, null, null, ct);
                    result = await OneAsync(conn, tx, """
                        UPDATE agents SET team_id=$3,role_id=$4,role=$5,team_ids=$6::uuid[],role_ids=$7::uuid[]
                        WHERE id=$1 AND company_id=$2 AND NOT execution_worker RETURNING *
                        """, [Id(agentId), company, assignment.TeamId, assignment.RoleId, assignment.RoleName ?? "",
                            assignment.TeamIds, assignment.RoleIds], ct)
                        ?? throw new ApiError(404, "Agent not found.");
                }
                else if (method == "PATCH" && parts is ["api", "companies", _, "organization", "roles", var roleId])
                {
                    result = await OneAsync(conn, tx, """
                        UPDATE roles SET worker_eligible=$3 WHERE id=$1 AND company_id=$2 RETURNING *
                        """, [Id(roleId), company, WorkerEligibility(body, required: true)], ct)
                        ?? throw new ApiError(404, "Role not found.");
                }
                else
                {
                    if (method != "POST" || parts.Length != 5) throw new ApiError(405, "Unsupported organization action.");
                    result = await AddUnitAsync(conn, tx, company, parts[4], body, ct);
                }
                await CompanyConfiguration.RecordAsync(conn, tx, company, repository, $"update {parts[4]}", ct);
                await tx.CommitAsync(CancellationToken.None);
                return result;
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new ApiError(409, "That name is already used at this level of the organization.");
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.ForeignKeyViolation)
            {
                throw new ApiError(409, "This item is still used by another organization item or activity record.");
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.LockNotAvailable)
            {
                throw new ApiError(409, "Work for this repository is changing. Try removing the repository again.");
            }
        });
    }

    private static async Task DeleteItemAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        GitContextRepository repository, string section, string key, CancellationToken ct)
    {
        if (section == "repositories")
        {
            await ManyAsync(conn, tx, "SELECT id FROM work WHERE company_id=$1 AND repository=$2 ORDER BY id FOR UPDATE NOWAIT",
                [company, key], ct);
            Require(await OneAsync(conn, tx, """
                SELECT r.id FROM runs r JOIN work w ON w.id=r.work_id
                WHERE w.company_id=$1 AND w.repository=$2 LIMIT 1
                """, [company, key], ct) is null, 409, "This repository has run history.");
            Require(await OneAsync(conn, tx, """
                SELECT s.id FROM schedules s JOIN work w ON w.id=s.work_id
                WHERE w.company_id=$1 AND w.repository=$2 AND s.enabled LIMIT 1
                """, [company, key], ct) is null, 409, "Disable the repository's work schedules before removing it.");
            Require(await OneAsync(conn, tx, """
                SELECT id FROM work WHERE company_id=$1 AND repository=$2 AND tracker IS NULL LIMIT 1
                """, [company, key], ct) is null, 409, "Change the repository on its internal work items before removing it.");
            await ExecuteAsync(conn, tx, "UPDATE work SET repository=NULL WHERE company_id=$1 AND repository=$2",
                [company, key], ct);
            Require(await ExecuteAsync(conn, tx, "DELETE FROM company_work_repositories WHERE company_id=$1 AND alias=$2",
                [company, key], ct) == 1, 404, "Work repository not found.");
            return;
        }
        var id = Id(key, "Organization item");
        var files = await GitContextProcess.TextAsync(repository.Path,
            ["ls-tree", "-r", "--name-only", repository.Revision!, "--", $"context/{section}/{id:D}", $"{section}/{id:D}"], ct);
        Require(files.Length == 0, 409, "Remove or move this item's context and skills before deleting it.");
        if (section is "roles" or "teams")
        {
            var memberships = section == "roles" ? RoleIds : TeamIds;
            Require(await OneAsync(conn, tx, $"SELECT id FROM agents a WHERE company_id=$1 AND $2=ANY({memberships}) LIMIT 1",
                [company, id], ct) is null, 409, "Remove this assignment from its agents before deleting it.");
        }
        if (section == "roles")
            Require(await OneAsync(conn, tx, """
                SELECT id FROM activity_workflows w WHERE company_id=$1 AND EXISTS (
                  SELECT 1 FROM jsonb_array_elements(w.steps) step WHERE step->>'roleId'=$2::text)
                LIMIT 1
                """, [company, id], ct) is null, 409, "This role is used by an approval workflow.");
        if (section == "agents")
        {
            Require(await OneAsync(conn, tx, """
                SELECT m.id FROM chat_members m JOIN chat_threads t ON t.id=m.thread_id
                WHERE t.company_id=$1 AND m.kind='agent' AND m.participant=$2::text LIMIT 1
                """, [company, id], ct) is null, 409, "This agent is a participant in a chat.");
            Require(await OneAsync(conn, tx, """
                SELECT id FROM messages WHERE company_id=$1 AND
                  ((from_type='agent' AND from_id=$2::text) OR (to_type='agent' AND to_id=$2::text)) LIMIT 1
                """, [company, id], ct) is null, 409, "This agent has message history.");
            await ExecuteAsync(conn, tx, """
                DELETE FROM agent_chat_routes WHERE id=$2 AND EXISTS (
                  SELECT 1 FROM agents WHERE id=$2 AND company_id=$1 AND NOT execution_worker)
                """, [company, id], ct);
        }
        var command = section switch
        {
            "departments" => "DELETE FROM departments WHERE company_id=$1 AND id=$2",
            "teams" => "DELETE FROM teams WHERE company_id=$1 AND id=$2",
            "roles" => "DELETE FROM roles WHERE company_id=$1 AND id=$2",
            "agents" => "DELETE FROM agents WHERE company_id=$1 AND id=$2 AND NOT execution_worker",
            _ => throw new ApiError(404, "Unknown organization section.")
        };
        Require(await ExecuteAsync(conn, tx, command, [company, id], ct) == 1, 404, "Organization item not found.");
    }

    public static async Task RequireCompanyAsync(NpgsqlConnection conn, Guid company, CancellationToken ct) =>
        Require(await OneAsync(conn, null, "SELECT id FROM companies WHERE id=$1", [company], ct) is not null, 404, "Company not found.");

    private static async Task<object?> AddUnitAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, string section,
        JsonElement body, CancellationToken ct)
    {
        var name = body.Property("name").Text("Name", 160);
        var department = section switch
        {
            "departments" => body.Property("parentId").OptionalId("Parent department"),
            "teams" => Id(body.Property("departmentId").Optional(), "Department"),
            "roles" => body.Property("departmentId").OptionalId("Role department"),
            _ => throw new ApiError(404, "Unknown organization section.")
        };
        await RequireDepartmentAsync(conn, tx, company, department, ct);
        return section switch
        {
            "departments" => await OneAsync(conn, tx,
                "INSERT INTO departments(company_id,parent_id,name) VALUES ($1,$2,$3) RETURNING *", [company, department, name], ct),
            "teams" => await OneAsync(conn, tx,
                "INSERT INTO teams(company_id,department_id,name) VALUES ($1,$2,$3) RETURNING *", [company, department, name], ct),
            _ => await OneAsync(conn, tx, "INSERT INTO roles(company_id,department_id,name,description,worker_eligible) VALUES ($1,$2,$3,$4,$5) RETURNING *",
                [company, department, name, body.Property("description").Text("Description", 12000, false), WorkerEligibility(body)], ct)
        };
    }

    private static bool? WorkerEligibility(JsonElement body, bool required = false)
    {
        var value = body.Property("workerEligible").ValueKind;
        Require(value is JsonValueKind.True or JsonValueKind.False || !required && value == JsonValueKind.Undefined,
            400, "Choose whether this role can staff temporary workers.");
        return value == JsonValueKind.False ? false : null;
    }

    private static async Task RequireDepartmentAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, Guid? department, CancellationToken ct)
    {
        if (department is not null)
            Require(await OneAsync(conn, tx, "SELECT id FROM departments WHERE id=$1 AND company_id=$2", [department, company], ct) is not null,
                400, "Choose a department in this company.");
    }

    public sealed record Assignment(Guid? TeamId, Guid? RoleId, string? RoleName);

    public sealed record AgentAssignments(Guid? TeamId, Guid? RoleId, string? RoleName, Guid[]? TeamIds = null, Guid[]? RoleIds = null);

    public static async Task<AgentAssignments> AgentAssignmentsAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid company,
        JsonElement body, Guid? parent, Guid? forcedParent, CancellationToken ct)
    {
        if (forcedParent is Guid owner)
        {
            var memberships = await OneAsync(conn, tx, """
                SELECT team_id,role_id,team_ids,role_ids,role FROM agents WHERE id=$1 AND company_id=$2
                """, [owner, company], ct) ?? throw new ApiError(404, "Parent agent not found.");
            return new(memberships["teamId"] as Guid?, memberships["roleId"] as Guid?,
                memberships["roleId"] is null ? null : memberships.TextValue("role"),
                memberships["teamIds"] as Guid[], memberships["roleIds"] as Guid[]);
        }
        if (body.Property("teamIds").ValueKind == JsonValueKind.Undefined &&
            body.Property("roleIds").ValueKind == JsonValueKind.Undefined)
        {
            // Existing clients can still submit a single assignment.
            if (body.Property("teamId").ValueKind == JsonValueKind.Undefined &&
                body.Property("roleId").ValueKind == JsonValueKind.Undefined && parent is null)
                return new(null, null, null);
            var legacy = await AssignmentAsync(conn, tx, company, body, parent, false, ct);
            return new(legacy.TeamId, legacy.RoleId, legacy.RoleName);
        }
        var teams = ReadIds("teamIds", "Team");
        var roles = ReadIds("roleIds", "Role");
        var teamRows = await ManyAsync(conn, tx, "SELECT id FROM teams WHERE company_id=$1 AND id=ANY($2::uuid[])", [company, teams], ct);
        var roleRows = await ManyAsync(conn, tx, "SELECT id,name FROM roles WHERE company_id=$1 AND id=ANY($2::uuid[])", [company, roles], ct);
        Require(teamRows.Count == teams.Length && roleRows.Count == roles.Length, 400, "Choose teams and roles in this company.");
        var primaryRole = roles.Length > 0 ? roleRows.Single(row => row.GuidValue("id") == roles[0]).TextValue("name") : null;
        return new(teams.Length > 0 ? teams[0] : null, roles.Length > 0 ? roles[0] : null, primaryRole, teams, roles);

        Guid[] ReadIds(string key, string label)
        {
            var value = body.Property(key);
            if (value.ValueKind == JsonValueKind.Undefined) return [];
            Require(value.ValueKind == JsonValueKind.Array, 400, $"Provide a list of {label.ToLowerInvariant()} IDs.");
            return value.EnumerateArray().Select(item => Id(item.Optional(), label)).Distinct().ToArray();
        }
    }

    public static async Task<Assignment> AssignmentAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid company, JsonElement body,
        Guid? parent, bool requireBoth, CancellationToken ct)
    {
        var team = body.Property("teamId").OptionalId("Team");
        var role = body.Property("roleId").OptionalId("Role");
        if (team is null && role is null && parent is Guid parentId)
        {
            var fields = await OneAsync(conn, tx, "SELECT team_id,role_id FROM agents WHERE id=$1 AND company_id=$2", [parentId, company], ct);
            team = fields?.GetValueOrDefault("teamId") as Guid?;
            role = fields?.GetValueOrDefault("roleId") as Guid?;
        }
        if (team is null && role is null)
        {
            var configured = await OneAsync(conn, tx, "SELECT id FROM teams WHERE company_id=$1 LIMIT 1", [company], ct) is not null;
            Require(!requireBoth && !configured, 400, "Choose both a team and a role.");
            return new(null, null, null);
        }
        Require(team is not null && role is not null, 400, "Choose both a team and a role.");
        var available = await OneAsync(conn, tx, """
            WITH RECURSIVE chain(id,parent_id) AS (
              SELECT d.id,d.parent_id FROM teams t JOIN departments d ON d.id=t.department_id
              WHERE t.id=$1 AND t.company_id=$2 AND d.company_id=$2
              UNION
              SELECT d.id,d.parent_id FROM departments d JOIN chain c ON c.parent_id=d.id WHERE d.company_id=$2
            )
            SELECT name FROM roles WHERE id=$3 AND company_id=$2 AND EXISTS (SELECT 1 FROM chain)
            AND (department_id IS NULL OR department_id IN (SELECT id FROM chain))
            """, [team, company, role], ct);
        Require(available is not null, 400, "Choose a role in the company or in the team's department or an ancestor.");
        return new(team, role, available!.TextValue("name"));
    }

    private const string TeamIds = "COALESCE(a.team_ids,array_remove(ARRAY[a.team_id],NULL::uuid))";
    private const string RoleIds = "COALESCE(a.role_ids,array_remove(ARRAY[a.role_id],NULL::uuid))";

    internal static async Task RequireEligibleInheritedRolesAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid agent, CancellationToken ct) =>
        Require(await OneAsync(conn, tx, $"""
            SELECT r.id FROM agents a JOIN roles r ON r.id=ANY({RoleIds}) AND r.company_id=a.company_id
            WHERE a.id=$1 AND r.worker_eligible=false LIMIT 1
            """, [agent], ct) is null, 409, "Choose an eligible temporary role instead of inheriting a standing-only role.");

    internal sealed record WorkerRole(Guid RoleId, string RoleName, Guid? TeamId, string? TeamName,
        DepartmentPosition[] DepartmentPath, string Description);

    internal sealed record DepartmentPosition(Guid Id, string Name);

    internal static async Task<object> DirectoryAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, CancellationToken ct) =>
        new
        {
            people = await ManyAsync(conn, tx, """
                SELECT id::text,name FROM activity_people WHERE company_id=$1 AND revoked_at IS NULL
                UNION ALL SELECT 'operator','Operator' ORDER BY name,id
                """, [company], ct),
            agents = await StandingAgentsAsync(conn, tx, company, ct)
        };

    private static Task<List<Dictionary<string, object?>>> StandingAgentsAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid company, CancellationToken ct) =>
        ManyAsync(conn, tx, $"""
            WITH RECURSIVE paths AS (
              SELECT id,company_id,jsonb_build_array(jsonb_build_object('id',id,'name',name)) AS path
              FROM departments WHERE company_id=$1 AND parent_id IS NULL
              UNION ALL
              SELECT d.id,d.company_id,p.path || jsonb_build_array(jsonb_build_object('id',d.id,'name',d.name))
              FROM departments d JOIN paths p ON p.id=d.parent_id AND p.company_id=d.company_id
            )
            SELECT a.id,a.name,a.role AS role,manager.name AS reports_to,manager.id AS manager_id,
              COALESCE(roles.items,'[]'::jsonb) AS roles,COALESCE(teams.items,'[]'::jsonb) AS teams
            FROM agents a LEFT JOIN agents manager ON manager.id=a.parent_id AND NOT manager.execution_worker
            CROSS JOIN LATERAL (
              SELECT jsonb_agg(jsonb_build_object('id',r.id,'name',r.name,'departmentPath',COALESCE(p.path,'[]'::jsonb))
                ORDER BY x.position) AS items
              FROM unnest({RoleIds}) WITH ORDINALITY x(id,position) JOIN roles r ON r.id=x.id AND r.company_id=a.company_id
              LEFT JOIN paths p ON p.id=r.department_id
            ) roles
            CROSS JOIN LATERAL (
              SELECT jsonb_agg(jsonb_build_object('id',t.id,'name',t.name,'departmentPath',COALESCE(p.path,'[]'::jsonb))
                ORDER BY x.position) AS items
              FROM unnest({TeamIds}) WITH ORDINALITY x(id,position) JOIN teams t ON t.id=x.id AND t.company_id=a.company_id
              LEFT JOIN paths p ON p.id=t.department_id
            ) teams
            WHERE a.company_id=$1 AND NOT a.execution_worker ORDER BY lower(a.name),a.id
            """, [company], ct);

    internal static async Task<WorkerRole[]> WorkerRolesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        Guid agent, CancellationToken ct)
    {
        var rows = await ManyAsync(conn, tx, $"""
            WITH RECURSIVE assigned_teams AS (
              SELECT t.id,t.name,t.department_id FROM agents a
              JOIN teams t ON t.id=ANY({TeamIds}) AND t.company_id=a.company_id
              WHERE a.id=$1 AND a.company_id=$2
            ), chain(team_id,id,parent_id) AS (
              SELECT t.id,d.id,d.parent_id FROM assigned_teams t JOIN departments d ON d.id=t.department_id AND d.company_id=$2
              UNION
              SELECT c.team_id,d.id,d.parent_id FROM chain c JOIN departments d ON d.id=c.parent_id AND d.company_id=$2
            ), paths AS (
              SELECT id,jsonb_build_array(jsonb_build_object('Id',id,'Name',name)) AS path
              FROM departments WHERE company_id=$2 AND parent_id IS NULL
              UNION ALL
              SELECT d.id,p.path || jsonb_build_array(jsonb_build_object('Id',d.id,'Name',d.name))
              FROM departments d JOIN paths p ON p.id=d.parent_id WHERE d.company_id=$2
            ), scopes AS (
              SELECT id,name,department_id FROM assigned_teams
              UNION ALL SELECT NULL::uuid,NULL::text,NULL::uuid WHERE NOT EXISTS (SELECT 1 FROM assigned_teams)
            )
            SELECT r.id AS role_id,r.name AS role_name,s.id AS team_id,s.name AS team_name,
              COALESCE(p.path,'[]'::jsonb) AS department_path,left(r.description,500) AS description
            FROM scopes s CROSS JOIN roles r LEFT JOIN paths p ON p.id=r.department_id
            WHERE r.company_id=$2 AND COALESCE(r.worker_eligible,true)
              AND (r.department_id IS NULL OR EXISTS (
                SELECT 1 FROM chain c WHERE c.team_id=s.id AND c.id=r.department_id
              ))
            ORDER BY s.name,r.name,r.id
            """, [agent, company], ct);
        return rows.Select(row => new WorkerRole(row.GuidValue("roleId"), row.TextValue("roleName")!,
            row["teamId"] as Guid?, row.TextValue("teamName"),
            row.JsonValue("departmentPath").Deserialize<DepartmentPosition[]>()!, row.TextValue("description")!)).ToArray();
    }

    private const string DepartmentChain = $"""
        WITH RECURSIVE chain(id,name,parent_id,company_id,depth) AS (
          SELECT d.id,d.name,d.parent_id,d.company_id,0 FROM agents a
          JOIN teams t ON t.id=ANY({TeamIds}) AND t.company_id=a.company_id
          JOIN departments d ON d.id=t.department_id AND d.company_id=a.company_id WHERE a.id=$1
          UNION
          SELECT d.id,d.name,d.parent_id,d.company_id,c.depth+1 FROM departments d JOIN chain c ON d.id=c.parent_id
            AND d.company_id=c.company_id WHERE c.depth<100
        ), department_scopes AS (
          SELECT id,name,max(depth) AS depth FROM chain GROUP BY id,name
        )
        """;

    public static Task<Dictionary<string, object?>?> DescribeAgentAsync(
        NpgsqlConnection conn, NpgsqlTransaction? tx, Guid agent, CancellationToken ct) =>
        OneAsync(conn, tx, $"""
            {DepartmentChain}
            SELECT a.id,a.company_id,a.name,COALESCE(roles.names,a.role) AS role,a.parent_id,a.execution_worker,a.role_id,a.team_id,a.model_preferences,
                {TeamIds} AS team_ids,{RoleIds} AS role_ids,teams.memberships AS teams,roles.memberships AS roles,
                r.department_id AS role_department_id, t.name AS team_name,
                (SELECT COALESCE(jsonb_agg(jsonb_build_object('id',id,'name',name) ORDER BY depth DESC,id),'[]'::jsonb)
                    FROM department_scopes) AS department_chain,
                concat_ws(E'\n', NULLIF(a.responsibilities,''), roles.descriptions,
                    CASE WHEN teams.names IS NOT NULL THEN 'Teams: ' || teams.names END,
                    (SELECT 'Departments: ' || string_agg(name,' / ' ORDER BY depth DESC,id) FROM department_scopes)) AS responsibilities
            FROM agents a LEFT JOIN roles r ON a.role_id=r.id LEFT JOIN teams t ON t.id=a.team_id
            CROSS JOIN LATERAL (
                SELECT string_agg(t.name,', ' ORDER BY x.ordinality) AS names,
                  COALESCE(jsonb_agg(jsonb_build_object('id',t.id,'name',t.name) ORDER BY x.ordinality),'[]'::jsonb) AS memberships
                FROM unnest({TeamIds}) WITH ORDINALITY x(id,ordinality) JOIN teams t ON t.id=x.id AND t.company_id=a.company_id
            ) teams
            CROSS JOIN LATERAL (
                SELECT string_agg(r.name,', ' ORDER BY x.ordinality) AS names,
                  string_agg(NULLIF(r.description,''),E'\n' ORDER BY x.ordinality) AS descriptions,
                  COALESCE(jsonb_agg(jsonb_build_object('id',r.id,'name',r.name) ORDER BY x.ordinality),'[]'::jsonb) AS memberships
                FROM unnest({RoleIds}) WITH ORDINALITY x(id,ordinality) JOIN roles r ON r.id=x.id AND r.company_id=a.company_id
            ) roles
            WHERE a.id=$1
            """, [agent], ct);

    internal static Guid[] DepartmentOrder(Dictionary<string, object?> agent) =>
        agent.JsonValue("departmentChain").EnumerateArray().Select(item => item.GetProperty("id").GetGuid()).ToArray();

    public static async Task<string[]> SkillDirectoriesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid agent, CancellationToken ct)
    {
        var scopes = await ManyAsync(conn, tx, $"""
            {DepartmentChain}
            SELECT kind,id FROM (
                SELECT 'roles' AS kind,x.id,1 AS priority,x.ordinality AS position
                  FROM agents a CROSS JOIN LATERAL unnest({RoleIds}) WITH ORDINALITY x(id,ordinality) WHERE a.id=$1
                UNION ALL SELECT 'teams',x.id,2,x.ordinality
                  FROM agents a CROSS JOIN LATERAL unnest({TeamIds}) WITH ORDINALITY x(id,ordinality) WHERE a.id=$1
                UNION ALL SELECT 'departments',id,3,depth FROM department_scopes
            ) scopes ORDER BY priority,position,id
            """, [agent], ct);
        return scopes.Select(row => $"{row.TextValue("kind")}/{row.GuidValue("id"):D}/.agents/skills").ToArray();
    }

    public static async Task<GitContextAccess> VisibleAsync(
        NpgsqlConnection conn, ContextScope scope, CancellationToken ct)
    {
        await RequireCompanyAsync(conn, scope.CompanyId, ct);
        if (scope.TargetAgentId is not Guid agent)
        {
            Require(scope.CompanyOperator, 403, "An agent identity is required.");
            return new(
                await IdsAsync("SELECT id FROM agents WHERE company_id=$1"),
                await IdsAsync("SELECT id FROM departments WHERE company_id=$1"),
                await IdsAsync("SELECT id FROM teams WHERE company_id=$1"),
                await IdsAsync("SELECT id FROM roles WHERE company_id=$1"));
        }
        var record = await OneAsync(conn, null, $"""
            SELECT {TeamIds} AS team_ids,{RoleIds} AS role_ids FROM agents a WHERE id=$1 AND company_id=$2
            """, [agent, scope.CompanyId], ct)
            ?? throw new ApiError(404, "Agent scope not found in this company.");
        HashSet<Guid> teams = [.. (Guid[])record["teamIds"]!];
        HashSet<Guid> roles = [.. (Guid[])record["roleIds"]!];
        var departments = (await ManyAsync(conn, null, $"{DepartmentChain} SELECT id FROM department_scopes", [agent], ct))
            .Select(row => row.GuidValue("id")).ToHashSet();
        var agents = await IdsAsync("""
            WITH RECURSIVE chain(id,parent_id) AS (
              SELECT id,parent_id FROM agents WHERE company_id=$1 AND id=$2
              UNION
              SELECT a.id,a.parent_id FROM agents a JOIN chain c ON c.parent_id=a.id WHERE a.company_id=$1
            )
            SELECT id FROM chain
            """, agent);
        return new(agents, departments, teams, roles);

        async Task<HashSet<Guid>> IdsAsync(string query, params object?[] values) =>
            (await ManyAsync(conn, null, query, [scope.CompanyId, .. values], ct))
                .Select(row => row.GuidValue("id")).ToHashSet();
    }

    internal static async Task<Guid?> TeamForActionAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid company,
        Guid agent, JsonElement body, CancellationToken ct)
    {
        var row = await OneAsync(conn, tx, $"""
            SELECT {TeamIds} AS team_ids FROM agents a WHERE id=$1 AND company_id=$2
            """, [agent, company], ct);
        var memberships = row?["teamIds"] as Guid[] ?? [];
        var requested = body.Property("teamId").OptionalId("Team");
        if (requested is Guid team)
        {
            Require(memberships.Contains(team), 403, "Choose a team assigned to this agent.");
            return team;
        }
        Require(memberships.Length < 2, 400, "Provide teamId for this agent's team action.");
        return memberships.Length == 1 ? memberships[0] : null;
    }
}
