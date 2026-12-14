using System.Globalization;
using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class ChatReplies
{
    private const string VisibleTurns = """
        FROM conversation_turns t
        LEFT JOIN conversation_jobs j ON j.id=t.tool_job_id
        LEFT JOIN conversation_turns origin ON origin.id=j.origin_turn_id
        JOIN chat_posts prompt ON prompt.id=COALESCE(origin.chat_post_id,t.chat_post_id)
        JOIN agents a ON a.id=t.agent_id
        LEFT JOIN agent_chat_routes route ON route.id=t.agent_id
        LEFT JOIN runners r ON r.id=route.runner_id AND r.revoked_at IS NULL
          AND r.profiles @> jsonb_build_array(jsonb_build_object('id',route.profile_id))
        WHERE t.chat_thread_id=$1 AND (t.chat_reply_requested OR t.tool_job_id IS NOT NULL)
        """;

    private const string SnapshotFields = """
        t.id AS turn_id,t.chat_thread_id AS thread_id,prompt.id AS prompt_post_id,t.agent_id,a.name AS agent_name,
        origin.id AS origin_turn_id,t.created_at,COALESCE(t.reply_attempt,1) AS attempt,
        COALESCE(t.reply_sequence,0) AS sequence,
        studio_chat_reply_state(t.status,t.reply_partial,t.final_chat_post_id,t.reply_sequence) AS state,
        COALESCE(t.reply_partial,'') AS partial_text,t.final_chat_post_id AS final_post_id,t.reply_failure AS failure_code,
        (t.status='succeeded' AND t.reply_sequence IS NULL) AS legacy_completion,
        (prompt.author=$2 AND prompt.kind='human' OR $2='operator') AND t.status IN ('queued','running') AS can_cancel,
        (prompt.author=$2 AND prompt.kind='human' OR $2='operator') AND t.status IN ('failed','canceled')
          AND r.id IS NOT NULL AND COALESCE(t.reply_retry_blocked,false)=false AS can_retry
        """;

    public static async Task<object> ListAsync(NpgsqlConnection conn, Guid thread, string actor, Guid? prompt, CancellationToken ct)
        => new { replies = await SnapshotsAsync(conn, null, thread, actor, prompt is Guid id ? [id] : [], prompt is null, ct) };

    public static Task<List<Dictionary<string, object?>>> SnapshotsAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid thread, string actor, Guid[] prompts, bool discover, CancellationToken ct)
        // Recent terminal activity includes an old turn whose retry finished while the browser was offline.
        => ManyAsync(conn, tx, $"""
            SELECT {SnapshotFields} {VisibleTurns} AND (
              prompt.id=ANY($3::uuid[]) OR $4 AND (t.status IN ('queued','running') OR t.id IN (
                SELECT recent.id FROM conversation_turns recent
                WHERE recent.chat_thread_id=$1 AND (recent.chat_reply_requested OR recent.tool_job_id IS NOT NULL)
                  AND recent.status NOT IN ('queued','running')
                ORDER BY COALESCE(recent.reply_finished_at,recent.created_at) DESC,recent.id DESC LIMIT 50
              )))
            ORDER BY t.created_at,t.id
            """, [thread, actor, prompts, discover], ct);

    public static async Task<object> ReplayAsync(NpgsqlConnection conn, Guid thread, Guid turn, string actor, string after, CancellationToken ct)
    {
        var cursor = 0;
        Require(after.Length == 0 || int.TryParse(after, NumberStyles.None, CultureInfo.InvariantCulture, out cursor),
            400, "The reply cursor must be a nonnegative sequence.");
        var snapshot = await OneAsync(conn, null, $"""
            SELECT {SnapshotFields},COALESCE(t.reply_events,'[]'::jsonb) AS replay
            {VisibleTurns} AND t.id=$3
            """, [thread, actor, turn], ct) ?? throw new ApiError(404, "Reply not found.");
        var history = snapshot.JsonValue("replay");
        snapshot.Remove("replay");
        var sequence = (int)snapshot["sequence"]!;
        var stale = cursor > sequence;
        var resetRequired = history.GetArrayLength() > 0 &&
            cursor < history[0].GetProperty("sequence").GetInt32()-1;
        var events = resetRequired || stale ? [] : history.EnumerateArray()
            .Where(item => item.GetProperty("sequence").GetInt32() > cursor).ToArray();
        return new { snapshot, events, resetRequired, stale };
    }

    public static async Task<object> ControlAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid thread, Guid turn,
        string actor, string action, JsonElement body, CancellationToken ct)
    {
        var attempt = PositiveInteger(body.Property("attempt"), "Attempt");
        var row = await OneAsync(conn, tx, $"""
            SELECT t.status,COALESCE(t.reply_attempt,1) AS attempt,t.reply_retry_blocked,
              prompt.kind,prompt.author,r.id AS runner_id,route.profile_id
            {VisibleTurns} AND t.id=$2 FOR UPDATE OF t
            """, [thread, turn], ct) ?? throw new ApiError(404, "Reply not found.");
        Require(actor == "operator" || row.TextValue("kind") == "human" && row.TextValue("author") == actor,
            403, "Only the prompt sender or operator can control this reply.");
        Require((int)row["attempt"]! == attempt, 409, "This reply attempt has changed. Refresh the chat.");
        var status = row.TextValue("status");
        if (action == "cancel")
        {
            if (status == "canceled") return new { attempt, state = "canceled" };
            Require(status is "queued" or "running", 409, "This reply is no longer active.");
            await ExecuteAsync(conn, tx, """
                UPDATE conversation_turns
                SET status='canceled',error=NULL,reply_failure=NULL,lease_token=NULL,lease_until=NULL WHERE id=$1
                """, [turn], ct);
            return new { attempt, state = "canceled" };
        }

        Require((status is "failed" or "canceled") && row["runnerId"] is Guid && row["replyRetryBlocked"] is not true,
            409, "This reply cannot be retried.");
        await ExecuteAsync(conn, tx, """
            UPDATE conversation_turns SET status='queued',runner_id=$2,profile_id=$3,reply_attempt=$4,
              reply_partial=NULL,reply_revision=NULL,reply_failure=NULL,error=NULL WHERE id=$1
            """, [turn, row["runnerId"], row["profileId"], attempt+1], ct);
        return new { attempt = attempt+1, state = "queued" };
    }

    public static int PositiveInteger(JsonElement value, string label)
    {
        var result = 0;
        Require(value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out result) && result > 0,
            400, $"{label} must be a positive integer.");
        return result;
    }

    public static async Task<object> PublishAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid id,
        Dictionary<string, object?> turn, JsonElement body, CancellationToken ct)
    {
        Require(turn["chatThreadId"] is Guid && (turn["chatReplyRequested"] is true || turn["toolJobId"] is Guid),
            409, "This turn has no public reply stream.");
        var revision = PositiveInteger(body.Property("revision"), "Revision");
        var text = body.Property("text").Optional() ?? throw new ApiError(400, "Reply text is required.");
        Require(text.Length <= 16000 && !text.Contains('\0') &&
            !AiStudio.Relay.ConversationHarness.NoReply.StartsWith(text.Trim(), StringComparison.Ordinal),
            400, "Send public answer text up to 16,000 characters.");
        var previous = turn["replyRevision"] as int? ?? 0;
        Require(revision > previous || revision == previous && text == turn.TextValue("replyPartial"),
            409, "This answer update is stale.");
        if (revision > previous)
            await ExecuteAsync(conn, tx, "UPDATE conversation_turns SET reply_revision=$2,reply_partial=$3 WHERE id=$1",
                [id, revision, text], ct);
        return new { revision };
    }
}
