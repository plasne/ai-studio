using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

public sealed class ActivityWatchers(NpgsqlDataSource db)
{
    private static readonly string[] EventTypes =
        ["requested", "started", "succeeded", "failed", "canceled", "decision", "completed", "superseded",
            "ready", "approval_requested", "rejected"];

    private const string Evaluate = """
        WITH due AS MATERIALIZED (
          SELECT a.*
          FROM activities a
          WHERE a.status='running' AND a.started_at IS NOT NULL AND EXISTS (
            SELECT 1 FROM activity_watchers w
            WHERE w.company_id=a.company_id AND w.kind=a.kind AND (w.team_id IS NULL OR w.team_id=a.team_id)
              AND w.enabled AND w.retired_at IS NULL AND w.trigger='overdue'
              AND a.started_at + make_interval(secs => w.seconds) <= statement_timestamp()
              AND NOT EXISTS (SELECT 1 FROM activity_alerts seen WHERE seen.watcher_id=w.id
                AND seen.activity_id=a.id AND seen.revision=a.revision AND seen.match_key='overdue')
          )
          ORDER BY a.started_at,a.id LIMIT 100 FOR UPDATE OF a SKIP LOCKED
        ), candidates AS (
          SELECT w.company_id,w.id AS watcher_id,w.name AS watcher_name,a.id AS activity_id,
            a.title AS activity_title,a.revision,w.trigger,'overdue' AS event_type,NULL::uuid AS event_id,
            'overdue' AS match_key,a.started_at + make_interval(secs => w.seconds) AS matched_at,
            jsonb_build_object('kind',a.kind,'teamId',a.team_id,'status',a.status,'startedAt',a.started_at,
              'dueAt',a.started_at + make_interval(secs => w.seconds),'thresholdSeconds',w.seconds) AS evidence,
            format('Activity watcher "%s": %s is still running after %s seconds.',w.name,a.title,w.seconds) AS message,
            w.agent_id
          FROM due a JOIN activity_watchers w ON w.company_id=a.company_id AND w.kind=a.kind
            AND (w.team_id IS NULL OR w.team_id=a.team_id)
          WHERE w.enabled AND w.retired_at IS NULL AND w.trigger='overdue'
            AND a.started_at + make_interval(secs => w.seconds) <= statement_timestamp()
            AND NOT EXISTS (SELECT 1 FROM activity_alerts seen WHERE seen.watcher_id=w.id
              AND seen.activity_id=a.id AND seen.revision=a.revision AND seen.match_key='overdue')
          UNION ALL
          SELECT w.company_id,w.id,w.name,a.id,a.title,e.revision,w.trigger,e.event_type,e.id,e.id::text,e.occurred_at,
            jsonb_build_object('kind',a.kind,'teamId',a.team_id,'occurredAt',e.occurred_at,'eventEvidence',e.evidence),
            format('Activity watcher "%s": %s recorded %s.',w.name,a.title,e.event_type),w.agent_id
          FROM activity_watchers w
          JOIN activity_events e ON e.company_id=w.company_id AND e.event_type=w.event_type AND e.occurred_at>=w.armed_at
          JOIN activities a ON a.id=e.activity_id AND a.company_id=w.company_id AND a.kind=w.kind
            AND (w.team_id IS NULL OR w.team_id=a.team_id)
          WHERE w.enabled AND w.retired_at IS NULL AND w.trigger='event'
            AND NOT EXISTS (SELECT 1 FROM activity_alerts seen WHERE seen.watcher_id=w.id
              AND seen.activity_id=e.activity_id AND seen.revision=e.revision AND seen.match_key=e.id::text)
        ), delivered AS (
          INSERT INTO activity_alerts(company_id,watcher_id,watcher_name,activity_id,activity_title,revision,
            trigger,event_type,event_id,match_key,evidence,message,agent_id)
          SELECT c.company_id,c.watcher_id,c.watcher_name,c.activity_id,c.activity_title,c.revision,
            c.trigger,c.event_type,c.event_id,c.match_key,c.evidence,c.message,
            (SELECT id FROM agents a WHERE a.id=c.agent_id AND NOT a.execution_worker
              AND (w.team_id IS NULL OR a.team_id=w.team_id))
          FROM candidates c JOIN activity_watchers w ON w.id=c.watcher_id
          ORDER BY matched_at,watcher_id,activity_id,match_key LIMIT 200
          ON CONFLICT (watcher_id,activity_id,revision,match_key) DO NOTHING
          RETURNING id,company_id,watcher_id,activity_id,activity_title,revision,message,agent_id
        )
        SELECT d.*,w.action FROM delivered d JOIN activity_watchers w ON w.id=d.watcher_id
        """;

    public static bool Matches(string path) => path.Split('/', StringSplitOptions.RemoveEmptyEntries) is
        ["api", "companies", _, "activity-watchers", .. { Length: <= 1 }] or
        ["api", "companies", _, "activity-alerts"];

    public async Task<object?> RouteAsync(Cluster cluster, string path, string method, JsonElement body, CancellationToken ct)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var company = Id(parts[2], "Company");
        await using var conn = await db.OpenConnectionAsync(ct);
        await Organization.RequireCompanyAsync(conn, company, ct);

        if (method == "GET")
        {
            if (parts[3] == "activity-alerts")
                return await ManyAsync(conn, null, """
                    SELECT id,company_id,watcher_id,watcher_name,activity_id,activity_title,revision,
                      trigger,event_type,event_id,evidence,message,agent_id,follow_up_work_id,created_at
                    FROM activity_alerts WHERE company_id=$1 ORDER BY created_at DESC,id DESC LIMIT 250
                    """, [company], ct);
            if (parts.Length == 5)
                return await FindAsync(conn, null, company, Id(parts[4], "Watcher"), ct);
            return await ManyAsync(conn, null, """
                SELECT * FROM activity_watchers WHERE company_id=$1 AND retired_at IS NULL ORDER BY created_at,id
                """, [company], ct);
        }

        Require(parts[3] == "activity-watchers" &&
            (parts.Length == 4 && method == "POST" || parts.Length == 5 && method is "PATCH" or "DELETE"),
            405, "Unsupported activity watcher action.");

        return await cluster.WriteAsync(async () =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            var repository = await CompanyConfiguration.RequireCheckoutAsync(conn, tx, company, ct);
            if (method == "DELETE")
            {
                var retired = await OneAsync(conn, tx, """
                    UPDATE activity_watchers SET enabled=false,retired_at=statement_timestamp(),updated_at=statement_timestamp()
                    WHERE company_id=$1 AND id=$2 AND retired_at IS NULL RETURNING *
                    """, [company, Id(parts[4], "Watcher")], ct);
                Require(retired is not null, 404, "Watcher not found.");
                await CompanyConfiguration.RecordAsync(conn, tx, company, repository, "retire activity watcher", ct);
                await tx.CommitAsync(CancellationToken.None);
                return retired;
            }

            var previous = parts.Length == 5 ? await FindAsync(conn, tx, company, Id(parts[4], "Watcher"), ct) : null;
            var rule = ParseRule(body, previous);
            await ActivityEngine.ValidateTeamAsync(conn, tx, company, rule.TeamId, ct);
            if (rule.AgentId is Guid agent)
                Require(await OneAsync(conn, tx, """
                    SELECT id FROM agents WHERE id=$1 AND company_id=$2 AND NOT execution_worker
                    AND ($3::uuid IS NULL OR team_id=$3)
                    """, [agent, company, rule.TeamId], ct) is not null, 400,
                    "Choose a conversational agent within the watcher's scope.");

            var args = new object?[] { company, rule.Name, rule.Kind, rule.TeamId, rule.Trigger, rule.Seconds, rule.EventType, rule.Enabled, rule.AgentId, rule.Action };
            var written = previous is null ? await OneAsync(conn, tx, """
                INSERT INTO activity_watchers(company_id,name,kind,team_id,trigger,seconds,event_type,enabled,agent_id,action)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,$10) RETURNING *
                """, args, ct) : await OneAsync(conn, tx, """
                UPDATE activity_watchers SET name=$2,kind=$3,team_id=$4,trigger=$5,seconds=$6,event_type=$7,enabled=$8,agent_id=$9,action=$10,
                  updated_at=statement_timestamp(),
                  armed_at=CASE WHEN kind IS DISTINCT FROM $3 OR team_id IS DISTINCT FROM $4 OR trigger IS DISTINCT FROM $5
                      OR event_type IS DISTINCT FROM $7 OR NOT enabled AND $8 THEN statement_timestamp() ELSE armed_at END
                WHERE company_id=$1 AND id=$11 RETURNING *
                """, [.. args, previous.GuidValue("id")], ct);
            await CompanyConfiguration.RecordAsync(conn, tx, company, repository, "save activity watcher", ct);
            await tx.CommitAsync(CancellationToken.None);
            return written;
        });
    }

    public async Task TickAsync(CancellationToken ct)
    {
        await using var conn = await db.OpenConnectionAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var alerts = await ManyAsync(conn, tx, Evaluate, [], ct);
        foreach (var alert in alerts)
        {
            var id = alert.GuidValue("id");
            var company = alert.GuidValue("companyId");
            var agent = alert["agentId"] as Guid?;
            var message = $"{alert["message"]}\nActivity {alert["activityId"]} · revision {alert["revision"]}";
            if (alert.TextValue("action") == "create-task")
            {
                var title = $"Follow up: {alert["activityTitle"]}";
                await StudioApi.AddWorkAsync(conn, tx, company, JsonSerializer.SerializeToElement(new
                {
                    title = title[..Math.Min(title.Length, 240)], description = message, agentId = agent
                }), id, ct);
                await ExecuteAsync(conn, tx, "UPDATE activity_alerts SET follow_up_work_id=$1 WHERE id=$1", [id], ct);
                message += $"\nFollow-up task {id:D}";
            }
            await StudioApi.SendMessageAsync(conn, tx, company, "human", "Activity watcher", JsonSerializer.SerializeToElement(new
            {
                toType = agent is null ? "human" : "agent", toId = agent?.ToString() ?? "operator", body = message
            }), id, ct);
        }
        await tx.CommitAsync(ct);
    }

    private static async Task<Dictionary<string, object?>> FindAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid company, Guid watcher, CancellationToken ct) => await OneAsync(conn, tx,
            "SELECT * FROM activity_watchers WHERE company_id=$1 AND id=$2 AND retired_at IS NULL" + (tx is null ? "" : " FOR UPDATE"),
            [company, watcher], ct) ?? throw new ApiError(404, "Watcher not found.");

    private static Rule ParseRule(JsonElement body, Dictionary<string, object?>? previous)
    {
        Require(body.ValueKind == JsonValueKind.Object, 400, "Provide the watcher fields as a JSON object.");

        JsonElement Field(string name) => body.Property(name) is { ValueKind: not JsonValueKind.Undefined } provided
            ? provided : JsonSerializer.SerializeToElement(previous?.GetValueOrDefault(name));

        var name = Field("name").Text("Watcher name", 160);
        var kind = ActivityEngine.Kind(Field("kind"));
        var team = Field("teamId").OptionalId("Team");
        var agent = Field("agentId").OptionalId("Agent");
        var actionField = Field("action");
        var action = actionField.ValueKind == JsonValueKind.Null ? "notify" : actionField.Choice("Watcher action", "notify", "create-task");
        var trigger = Field("trigger").Choice("Trigger", "event", "overdue");
        var enabled = Field("enabled") switch
        {
            { ValueKind: JsonValueKind.True or JsonValueKind.Null } => true,
            { ValueKind: JsonValueKind.False } => false,
            _ => throw new ApiError(400, "Enabled must be true or false."),
        };
        if (trigger == "event") return new(name, kind, team, trigger, null, Field("eventType").Choice("Activity event", EventTypes), enabled, agent, action);

        var duration = Field("seconds");
        if (duration.ValueKind != JsonValueKind.Number || !duration.TryGetInt32(out var seconds) || seconds is < 1 or > 31536000)
            throw new ApiError(400, "The overdue threshold must be 1 to 31536000 seconds.");
        return new(name, kind, team, trigger, seconds, null, enabled, agent, action);
    }

    private sealed record Rule(string Name, string Kind, Guid? TeamId, string Trigger, int? Seconds, string? EventType, bool Enabled,
        Guid? AgentId, string Action);
}
