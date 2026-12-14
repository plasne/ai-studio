using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;

namespace AiStudio;

internal sealed record SyncImage(string Revision, JsonElement? Data);
internal sealed record SyncOperation(Guid Id, string Method, string Path, JsonElement Body);
internal sealed record SyncReceipt(Guid Id, string Status, string? Error);

internal sealed partial class SyncStore(NpgsqlDataSource database)
{
    internal static readonly JsonSerializerOptions Wire = new(JsonSerializerDefaults.Web);
    private static readonly string[] Tables =
        ["companies", "departments", "teams", "roles", "agents", "context_entries", "company_work_repositories", "runners", "agent_chat_routes", "work", "runs", "context_policy_proposals", "messages", "chat_threads", "chat_members", "chat_posts", "chat_operations", "chat_post_images", "chat_post_receipts", "conversation_turns", "conversation_jobs", "pull_request_watches", "reviews", "schedules", "activity_people", "activity_person_roles", "activity_workflows", "activities", "activity_events", "activity_decisions", "activity_watchers", "activity_alerts", "sync_receipts"];
    private static readonly string SnapshotQuery = $"""
        WITH image AS (SELECT jsonb_build_object({string.Join(", ", Tables.Select(table =>
            $"'{table}', (SELECT COALESCE(jsonb_agg(to_jsonb(row) ORDER BY row.id), '[]') FROM {table} row)"))}) AS data)
        SELECT md5(data::text) AS revision,
          CASE WHEN md5(data::text) IS DISTINCT FROM $1 THEN data::text END AS data
        FROM image
        """;

    [GeneratedRegex(@"^/api/companies/([^/]+)/(work|messages)$", RegexOptions.CultureInvariant)]
    private static partial Regex OfflinePath();

    [GeneratedRegex("^[a-f0-9]{32}$", RegexOptions.CultureInvariant)]
    private static partial Regex RevisionFormat();

    internal static void Require(bool valid, int status, string message)
    {
        if (!valid) throw new ApiError(status, message);
    }

    internal static async Task<SyncImage> SnapshotAsync(NpgsqlConnection connection, NpgsqlTransaction? transaction,
        string? knownRevision, CancellationToken ct)
    {
        var row = (await Sql.OneAsync(connection, transaction, SnapshotQuery, [knownRevision], ct))!;
        var data = row["data"] is string raw ? Parse(raw) : (JsonElement?)null;
        return new SyncImage((string)row["revision"]!, data);
    }

    internal static async Task InstallAsync(NpgsqlConnection connection, NpgsqlTransaction transaction,
        SyncImage image, CancellationToken ct)
    {
        Require(RevisionFormat().IsMatch(image.Revision), 502, "Invalid sync revision.");
        Require(image.Data is { ValueKind: JsonValueKind.Object }, 502, "Invalid sync snapshot.");
        var data = image.Data!.Value;
        Require(Tables.All(table => data.TryGetProperty(table, out var records)
            ? records.ValueKind == JsonValueKind.Array : table is "chat_operations" or "pull_request_watches" or "conversation_jobs" or "chat_post_receipts" or "chat_post_images"),
            502, "Invalid sync snapshot.");
        await Sql.ExecuteAsync(connection, transaction, $"TRUNCATE {string.Join(", ", Tables)}", [], ct);
        foreach (var table in Tables)
        {
            if (!data.TryGetProperty(table, out var records) || records.GetArrayLength() == 0) continue;
            await Sql.ExecuteAsync(connection, transaction,
                $"INSERT INTO {table} SELECT * FROM jsonb_populate_recordset(NULL::{table}, $1::jsonb)",
                [records.GetRawText()], ct);
        }

        await Sql.ExecuteAsync(connection, transaction, """
            DELETE FROM sync_outbox o USING sync_receipts r WHERE o.id=r.id AND r.status='applied'
            """, [], ct);
    }

    private static async Task<Dictionary<string, object?>> ApplyAsync(NpgsqlConnection connection,
        NpgsqlTransaction transaction, string path, JsonElement body, Guid id, CancellationToken ct)
    {
        var match = OfflinePath().Match(path);
        Require(match.Success, 400, "Only new work items and messages can sync from an offline install.");
        Require(Guid.TryParse(match.Groups[1].Value, out var companyId), 400, "Company must be a UUID.");
        Require(await Sql.OneAsync(connection, transaction, "SELECT id FROM companies WHERE id=$1", [companyId], ct)
            is not null, 404, "Company not found.");
        var record = match.Groups[2].Value == "work"
            ? await StudioApi.AddWorkAsync(connection, transaction, companyId, body, id, ct)
            : await StudioApi.SendMessageAsync(connection, transaction, companyId, "human", "operator", body, id, ct);
        return record ?? throw new InvalidOperationException("The offline operation returned no record.");
    }

    internal async Task<object> QueueOfflineAsync(string path, JsonElement body, CancellationToken ct)
    {
        Require(OfflinePath().IsMatch(path), 409, "This action requires the current master.");
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        var id = Guid.NewGuid();
        await transaction.SaveAsync("validate_draft", ct);
        var record = await ApplyAsync(connection, transaction, path, body, id, ct);
        await transaction.RollbackAsync("validate_draft", ct);
        await Sql.ExecuteAsync(connection, transaction, """
            INSERT INTO sync_outbox(id,path,body,record) VALUES ($1,$2,$3::jsonb,$4::jsonb)
            """, [id, path, body.GetRawText(), JsonSerializer.Serialize(record, Wire)], ct);
        await transaction.CommitAsync(ct);
        record["syncStatus"] = "pending";
        return record;
    }

    internal async Task<SyncOperation[]> PendingOperationsAsync(CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var rows = await Sql.ManyAsync(connection, null, """
            SELECT id,path,body::text AS body FROM sync_outbox
            WHERE status='pending' ORDER BY created_at,id LIMIT 25
            """, [], ct);
        return rows.Select(row => new SyncOperation((Guid)row["id"]!, "POST", (string)row["path"]!,
            Parse((string)row["body"]!))).ToArray();
    }

    internal static SyncOperation[] ReadOperations(JsonElement operations)
    {
        Require(operations.ValueKind == JsonValueKind.Array && operations.GetArrayLength() <= 25, 400,
            "Send at most 25 sync operations.");
        return operations.EnumerateArray().Select(operation =>
        {
            Require(operation.ValueKind == JsonValueKind.Object, 400, "Invalid sync operation.");
            Require(operation.TryGetProperty("method", out var method) && method.ValueKind == JsonValueKind.String
                && method.GetString() == "POST", 400, "Invalid sync method.");
            Require(operation.TryGetProperty("path", out var path) && path.ValueKind == JsonValueKind.String,
                400, "Invalid sync path.");
            Require(operation.TryGetProperty("body", out var body) && body.ValueKind == JsonValueKind.Object,
                400, "Invalid sync body.");
            var id = Guid.Empty;
            Require(operation.TryGetProperty("id", out var identifier) && identifier.ValueKind == JsonValueKind.String
                && identifier.TryGetGuid(out id), 400, "Operation must be a UUID.");
            return new SyncOperation(id, "POST", path.GetString()!, body);
        }).ToArray();
    }

    internal async Task<SyncReceipt[]> ApplyOperationsAsync(SyncOperation[] operations, CancellationToken ct)
    {
        var receipts = new List<SyncReceipt>(operations.Length);
        await using var connection = await database.OpenConnectionAsync(ct);
        foreach (var operation in operations)
        {
            await using var transaction = await connection.BeginTransactionAsync(ct);
            // Duplicate deliveries to different requests must share a transaction fence.
            await Sql.ExecuteAsync(connection, transaction,
                "SELECT pg_advisory_xact_lock(hashtextextended($1, 47689))", [operation.Id.ToString()], ct);
            var row = await Sql.OneAsync(connection, transaction, "SELECT * FROM sync_receipts WHERE id=$1",
                [operation.Id], ct);
            if (row is not null)
            {
                receipts.Add(new SyncReceipt(operation.Id, (string)row["status"]!, row["error"] as string));
                await transaction.CommitAsync(ct);
                continue;
            }

            await transaction.SaveAsync("apply_operation", ct);
            string? errorText = null;
            try
            {
                await ApplyAsync(connection, transaction, operation.Path, operation.Body, operation.Id, ct);
            }
            catch (ApiError exception)
            {
                await transaction.RollbackAsync("apply_operation", ct);
                errorText = exception.Message;
            }

            var status = errorText is null ? "applied" : "rejected";
            await Sql.ExecuteAsync(connection, transaction, """
                INSERT INTO sync_receipts(id,status,error) VALUES ($1,$2,$3)
                """, [operation.Id, status, errorText], ct);
            await transaction.CommitAsync(ct);
            receipts.Add(new SyncReceipt(operation.Id, status, errorText));
        }

        return receipts.ToArray();
    }

    internal async Task AcceptReceiptsAsync(IEnumerable<SyncReceipt> receipts, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        foreach (var receipt in receipts)
        {
            if (receipt.Status is not ("applied" or "rejected")) continue;
            await Sql.ExecuteAsync(connection, transaction, """
                UPDATE sync_outbox SET status=$2,error=$3 WHERE id=$1
                """, [receipt.Id, receipt.Status, receipt.Error], ct);
        }

        await transaction.CommitAsync(ct);
    }

    internal async Task OverlayDraftsAsync(Guid companyId, Dictionary<string, object?> company, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var drafts = await Sql.ManyAsync(connection, null, """
            SELECT record::text AS record,status,error FROM sync_outbox
            WHERE record->>'companyId'=$1 ORDER BY created_at,id
            """, [companyId.ToString()], ct);
        foreach (var type in new[] { "work", "messages" })
        {
            if (!company.TryGetValue(type, out var list) || list is not System.Collections.IEnumerable rows) continue;
            var records = rows.Cast<object>().ToList();
            var ids = records.OfType<Dictionary<string, object?>>().Select(record => record["id"]?.ToString()).ToHashSet();
            foreach (var draft in drafts)
            {
                var record = AsDraft(draft);
                if ((type == "work") != record.ContainsKey("kind") || !ids.Add(record["id"]?.ToString())) continue;
                records.Insert(0, record);
            }

            company[type] = records;
        }
    }

    internal async Task<object?> DraftWorkAsync(Guid id, CancellationToken ct)
    {
        await using var connection = await database.OpenConnectionAsync(ct);
        var row = await Sql.OneAsync(connection, null, """
            SELECT record::text AS record,status,error FROM sync_outbox WHERE id=$1 AND record ? 'kind'
            """, [id], ct);
        return row is null ? null : new
        {
            work = AsDraft(row),
            runs = Array.Empty<object>(),
            schedules = Array.Empty<object>(),
            reviews = Array.Empty<object>(),
        };
    }

    private static Dictionary<string, object?> AsDraft(Dictionary<string, object?> row)
    {
        var record = JsonSerializer.Deserialize<Dictionary<string, object?>>((string)row["record"]!, Wire)!;
        record["syncStatus"] = row["status"];
        record["syncError"] = row["error"];
        return record;
    }

    internal static JsonElement Parse(string value)
    {
        using var document = JsonDocument.Parse(value);
        return document.RootElement.Clone();
    }
}
