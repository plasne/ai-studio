using System.Text.Json;
using Npgsql;
using static AiStudio.ActivityEngine;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed class ActivityApi(NpgsqlDataSource database)
{
    public static bool Matches(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) switch
    {
        ["api", "companies", _, "activities" or "activity-workflows" or "activity-people", ..] => true,
        _ => false
    };

    public static bool IsApprovals(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is
        ["api", "approvals"] or ["api", "approvals", _];

    public async Task<object?> RouteAsync(Cluster cluster, string path, string method, JsonElement body, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var company = Id(parts[2], "Company");
        await using var conn = await database.OpenConnectionAsync(ct);
        await Organization.RequireCompanyAsync(conn, company, ct);

        if (method == "GET")
        {
            if (parts is ["api", "companies", _, "activity-workflows"])
                return await ManyAsync(conn, null, "SELECT * FROM activity_workflows WHERE company_id=$1 ORDER BY active DESC,kind,version DESC", [company], ct);
            if (parts is ["api", "companies", _, "activity-people"])
                return await ManyAsync(conn, null, """
                    SELECT p.id,p.name,p.revoked_at,p.created_at,COALESCE(
                      (SELECT jsonb_agg(jsonb_build_object('roleId', r.role_id, 'teamId', r.team_id) ORDER BY r.id)
                        FROM activity_person_roles r WHERE r.person_id=p.id),'[]'::jsonb) AS roles
                    FROM activity_people p WHERE p.company_id=$1 ORDER BY p.name,p.id
                    """, [company], ct);
            if (parts is ["api", "companies", _, "activities"])
                return await ManyAsync(conn, null, """
                    SELECT * FROM activities WHERE company_id=$1 ORDER BY created_at DESC,id DESC LIMIT 150
                    """, [company], ct);
            if (parts is ["api", "companies", _, "activities", var id])
            {
                var activity = await LoadAsync(conn, null, Id(id, "Activity"), company, ct);
                return new
                {
                    activity,
                    workflow = await WorkflowAsync(conn, null, activity, ct),
                    events = await ManyAsync(conn, null, """
                        SELECT * FROM activity_events WHERE activity_id=$1 ORDER BY occurred_at DESC,id DESC LIMIT 150
                        """, [activity["id"]], ct),
                    decisions = await ManyAsync(conn, null, """
                        SELECT d.*,p.name AS person_name FROM activity_decisions d JOIN activity_people p ON p.id=d.person_id
                        WHERE d.activity_id=$1 ORDER BY d.created_at DESC,d.id DESC
                        """, [activity["id"]], ct)
                };
            }
        }

        return await cluster.WriteAsync(async () =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            var repository = parts[3] is "activity-workflows" or "activity-people"
                ? await CompanyConfiguration.RequireCheckoutAsync(conn, tx, company, ct) : null;
            object? result;
            try
            {
                if (method == "POST" && parts is ["api", "companies", _, "activities"])
                {
                    var team = body.Property("teamId").OptionalId("Team");
                    await ValidateTeamAsync(conn, tx, company, team, ct);
                    result = await CreateAsync(conn, tx, company, team, Kind(body.Property("kind"), generic: true),
                        ReadSubject(body), "generic", null, ct);
                }
                else if (method == "POST" && parts is ["api", "companies", _, "activities", var id, "transition"])
                    result = await TransitionAsync(conn, tx, company, Id(id, "Activity"), body, ct);
                else if (method == "POST" && parts is ["api", "companies", _, "activity-workflows"])
                    result = await SaveWorkflowAsync(conn, tx, company, body, ct);
                else if (method == "DELETE" && parts is ["api", "companies", _, "activity-workflows", var workflowId])
                {
                    Require(await ExecuteAsync(conn, tx, "UPDATE activity_workflows SET active=false WHERE id=$1 AND company_id=$2 AND active",
                        [Id(workflowId), company], ct) > 0, 404, "Active workflow not found.");
                    result = new { ok = true };
                }
                else if (method == "POST" && parts is ["api", "companies", _, "activity-people"])
                {
                    var team = body.Property("teamId").OptionalId("Team");
                    var role = Id(body.Property("roleId").Optional(), "Approval role");
                    await ValidateRoleAsync(conn, tx, company, team, role, ct);
                    var token = Token();
                    var person = (await OneAsync(conn, tx, """
                        INSERT INTO activity_people(company_id,name,token_hash) VALUES ($1,$2,$3)
                        RETURNING id,name,created_at
                        """, [company, body.Property("name").Text("Approver name", 180), Digest(token)], ct))!;
                    await InsertRoleAsync(conn, tx, person.GuidValue("id"), role, team, ct);
                    person["token"] = token;
                    person["roleId"] = role;
                    person["teamId"] = team;
                    result = person;
                }
                else if (method == "POST" && parts is ["api", "companies", _, "activity-people", var personId, "roles"])
                {
                    var person = Id(personId, "Approver");
                    Require(await OneAsync(conn, tx, "SELECT id FROM activity_people WHERE id=$1 AND company_id=$2 AND revoked_at IS NULL FOR SHARE",
                        [person, company], ct) is not null, 404, "Approver not found.");
                    var team = body.Property("teamId").OptionalId("Team");
                    var role = Id(body.Property("roleId").Optional(), "Approval role");
                    await ValidateRoleAsync(conn, tx, company, team, role, ct);
                    await InsertRoleAsync(conn, tx, person, role, team, ct);
                    result = new { ok = true };
                }
                else if (method == "DELETE" && parts is ["api", "companies", _, "activity-people", var revokeId])
                {
                    Require(await ExecuteAsync(conn, tx, "UPDATE activity_people SET revoked_at=now() WHERE id=$1 AND company_id=$2 AND revoked_at IS NULL",
                        [Id(revokeId), company], ct) > 0, 404, "Active approver not found.");
                    result = new { ok = true };
                }
                else throw new ApiError(404, "Activity endpoint not found.");
            }
            catch (PostgresException error) when (error.SqlState == PostgresErrorCodes.UniqueViolation)
            {
                throw new ApiError(409, "An active workflow already applies to this activity type and team. Replace that workflow to create a new version.");
            }
            if (repository is not null)
                await CompanyConfiguration.RecordAsync(conn, tx, company, repository, $"update {parts[3]}", ct);
            await tx.CommitAsync(repository is null ? ct : CancellationToken.None);
            return result;
        });
    }

    public async Task<object?> ApprovalsAsync(Cluster cluster, string path, string method, string token, JsonElement body, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        Require(token.Length > 0, 401, "Enter your personal approval token.");
        await using var conn = await database.OpenConnectionAsync(ct);
        if (method == "GET" && parts.Length == 2)
        {
            var person = await PersonAsync(conn, null, token, ct);
            var waiting = await ManyAsync(conn, null, """
                SELECT a.* FROM activities a JOIN activity_workflows w ON w.id=a.workflow_id
                WHERE a.company_id=$1 AND a.status='awaiting_approval' AND EXISTS (
                   SELECT 1 FROM activity_person_roles pr WHERE pr.person_id=$2
                     AND pr.role_id=(w.steps->a.step_index->>'roleId')::uuid
                     AND (pr.team_id IS NULL OR pr.team_id=a.team_id))
                ORDER BY a.created_at DESC,a.id DESC LIMIT 100
                """, [person["companyId"], person["id"]], ct);
            var list = new List<object>();
            foreach (var activity in waiting)
            {
                var step = ParseSteps(await WorkflowAsync(conn, null, activity, ct)).ElementAtOrDefault((int)activity["stepIndex"]!);
                if (step?.RoleId is not null) list.Add(new { activity, step, approver = person });
            }
            return list;
        }
        Require(method == "POST" && parts.Length == 3, 405, "Use GET or POST.");
        var activityId = Id(parts[2], "Activity");
        return await cluster.WriteAsync(async () =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            var person = await PersonAsync(conn, tx, token, ct);
            var activity = await LoadAsync(conn, tx, activityId, person.GuidValue("companyId"), ct);
            var revision = body.Property("revision");
            Require(revision.ValueKind == JsonValueKind.Number && revision.TryGetInt32(out var number) && number == (int)activity["revision"]!,
                409, "The activity evidence changed. Reopen this request before deciding.");
            Require(activity.TextValue("status") == "awaiting_approval", 409, "This approval is no longer pending.");
            var steps = ParseSteps(await WorkflowAsync(conn, tx, activity, ct));
            var current = (int)activity["stepIndex"]!;
            var step = steps.ElementAtOrDefault(current);
            Require(step?.RoleId is not null && step.Id == body.Property("stepId").Optional(), 409, "This approval step has changed.");
            var allowed = await OneAsync(conn, tx, """
                SELECT id FROM activity_person_roles WHERE person_id=$1 AND role_id=$2
                AND (team_id IS NULL OR team_id=$3) LIMIT 1
                """, [person["id"], step!.RoleId, activity["teamId"]], ct);
            Require(allowed is not null, 403, "Your assigned role cannot approve this activity.");
            var decision = body.Property("decision").Choice("Decision", "approve", "reject");
            var note = body.Property("note").Text("Decision note", 10000, false);
            await ExecuteAsync(conn, tx, """
                INSERT INTO activity_decisions(activity_id,revision,step_id,person_id,decision,note) VALUES ($1,$2,$3,$4,$5,$6)
                """, [activityId, activity["revision"], step.Id, person["id"], decision, note], ct);
            await EventAsync(conn, tx, activity, "decision", new { stepId = step.Id, personId = person["id"], decision, note }, ct);
            Dictionary<string, object?> updated;
            if (decision == "reject")
                updated = await StateAsync(conn, tx, activity, "rejected", new { stepId = step.Id }, ct);
            else
            {
                var next = Advance(steps, activity.JsonValue("checks"), current + 1);
                updated = (await OneAsync(conn, tx,
                    "UPDATE activities SET status=$2,step_index=$3 WHERE id=$1 RETURNING *",
                    [activityId, next.Status, next.Index], ct))!;
                await ReadyEventAsync(conn, tx, updated, ct);
            }
            await tx.CommitAsync(ct);
            return updated;
        });
    }

    private static async Task<Dictionary<string, object?>> PersonAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, string token, CancellationToken ct) =>
        await OneAsync(conn, tx, "SELECT id,name,company_id FROM activity_people WHERE token_hash=$1 AND revoked_at IS NULL"
            + (tx is null ? "" : " FOR SHARE"), [Digest(token)], ct) ??
            throw new ApiError(401, "That personal approval token is invalid or has been revoked.");

    private static Task<int> InsertRoleAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid person, Guid role, Guid? team, CancellationToken ct) =>
        ExecuteAsync(conn, tx, "INSERT INTO activity_person_roles(person_id,role_id,team_id) VALUES ($1,$2,$3) ON CONFLICT DO NOTHING",
            [person, role, team], ct);

    private static async Task<Dictionary<string, object?>> LoadAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid id, Guid company, CancellationToken ct) =>
        await OneAsync(conn, tx, "SELECT * FROM activities WHERE id=$1 AND company_id=$2" + (tx is null ? "" : " FOR UPDATE"),
            [id, company], ct) ?? throw new ApiError(404, "Activity not found.");

    private static async Task<object?> SaveWorkflowAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, JsonElement body, CancellationToken ct)
    {
        var kind = Kind(body.Property("kind"));
        Require(kind != Run, 400, "Use run-review for gates and run for execution watchers.");
        var team = body.Property("teamId").OptionalId("Team");
        await ValidateTeamAsync(conn, tx, company, team, ct);
        var items = body.Property("steps");
        Require(items.ValueKind == JsonValueKind.Array && items.GetArrayLength() is >= 1 and <= 12, 400, "Define between 1 and 12 workflow steps.");
        var steps = new List<Step>();
        foreach (var item in items.EnumerateArray())
        {
            var type = item.Property("type").Choice("Step type", "check", "approval");
            var label = item.Property("label").Text("Step label", 180);
            var id = $"step-{steps.Count + 1}";
            if (type == "check")
                steps.Add(new(id, type, label, Kind(item.Property("key"))));
            else
            {
                var roleId = Id(item.Property("roleId").Optional(), "Approval role");
                await ValidateRoleAsync(conn, tx, company, team, roleId, ct);
                steps.Add(new(id, type, label, RoleId: roleId));
            }
        }
        var replaced = body.Property("replacesId").OptionalId("Prior workflow");
        if (replaced is not null)
            Require(await ExecuteAsync(conn, tx, """
                UPDATE activity_workflows SET active=false
                WHERE id=$1 AND company_id=$2 AND kind=$3 AND team_id IS NOT DISTINCT FROM $4::uuid AND active
                """, [replaced, company, kind, team], ct) > 0, 409, "Choose the active workflow in the same scope.");
        return await OneAsync(conn, tx, """
            INSERT INTO activity_workflows(company_id,team_id,kind,name,version,steps)
            SELECT $1,$2::uuid,$3,$4,COALESCE(max(version),0)+1,$5 FROM activity_workflows
            WHERE company_id=$1 AND kind=$3 AND team_id IS NOT DISTINCT FROM $2::uuid
            RETURNING *
            """, [company, team, kind, body.Property("name").Text("Workflow name", 180), JsonSerializer.SerializeToElement(steps, Wire)], ct);
    }

    private static async Task<object> TransitionAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, Guid id,
        JsonElement body, CancellationToken ct)
    {
        var activity = await LoadAsync(conn, tx, id, company, ct);
        Require(activity.TextValue("sourceType") == "generic", 409, "This activity is controlled by its linked feature.");
        var action = body.Property("action").Choice("Action", "start", "succeed", "fail", "cancel", "revise");
        var state = activity.TextValue("status");
        if (action == "revise")
        {
            Require(state is "pending" or "awaiting_approval" or "ready" or "rejected", 409, "Only an unstarted activity can be revised.");
            var subject = ReadSubject(body, activity);
            var next = Advance(ParseSteps(await WorkflowAsync(conn, tx, activity, ct)), subject.Checks, 0);
            var revised = (await OneAsync(conn, tx, """
                UPDATE activities SET title=$2,reference=$3,evidence=$4,checks=$5,revision=revision+1,
                   step_index=$6,status=$7,finished_at=NULL WHERE id=$1 RETURNING *
                """, [id, subject.Title, subject.Reference, subject.Evidence, subject.Checks, next.Index, next.Status], ct))!;
            await EventAsync(conn, tx, revised, "superseded", new
            {
                previousRevision = activity["revision"], previousTitle = activity["title"],
                previousReference = activity["reference"], previousEvidence = activity["evidence"], previousChecks = activity["checks"]
            }, ct);
            await ReadyEventAsync(conn, tx, revised, ct);
            return revised;
        }
        if (action == "start") Require(state == "ready", 409, "Complete the current workflow gates before starting.");
        if (action is "succeed" or "fail") Require(state == "running", 409, "Start the activity before recording its outcome.");
        if (action == "cancel") Require(state is "pending" or "awaiting_approval" or "ready" or "running", 409, "The activity has already finished.");
        var nextState = action switch { "start" => "running", "succeed" => "succeeded", "fail" => "failed", _ => "canceled" };
        return await StateAsync(conn, tx, activity, nextState, new { note = body.Property("note").Text("Note", 10000, false) }, ct);
    }
}
