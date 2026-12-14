using System.Text.Json;
using AiStudio.Relay;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class ConversationApi
{
    public static async Task<object> RouteAsync(NpgsqlConnection conn, Guid company, Guid agent, string method, JsonElement body, CancellationToken ct)
    {
        var record = await OneAsync(conn, null, "SELECT execution_worker FROM agents WHERE id=$1 AND company_id=$2", [agent, company], ct)
            ?? throw new ApiError(404, "Agent not found.");
        Require(record["executionWorker"] is false, 409, "Execution subagents do not have a parent conversation profile.");
        if (method == "GET")
        {
            var route = await OneAsync(conn, null, "SELECT runner_id,profile_id FROM agent_chat_routes WHERE id=$1", [agent], ct);
            var turns = await ManyAsync(conn, null, """
                SELECT id,status,error,created_at FROM conversation_turns WHERE agent_id=$1 AND chat_thread_id IS NULL
                ORDER BY created_at DESC LIMIT 10
                """, [agent], ct);
            return new { route, turns };
        }
        Require(method == "POST", 405, "Use GET or POST.");
        var runnerId = Id(body.Property("runnerId").Optional(), "Runner");
        var profileId = body.Property("profileId").Text("Profile", 100);
        await using var tx = await conn.BeginTransactionAsync(ct);
        var runner = await OneAsync(conn, tx, """
            SELECT profiles FROM runners WHERE id=$1 AND company_id=$2 AND revoked_at IS NULL FOR UPDATE
            """, [runnerId, company], ct);
        Require(runner is not null && runner.JsonValue("profiles").EnumerateArray().Any(p =>
            p.Property("id").Optional() == profileId && ModelRouting.SupportsConversation(p)),
            400, "Choose a runner profile that supports conversations.");
        await ExecuteAsync(conn, tx, """
            INSERT INTO agent_chat_routes(id,runner_id,profile_id) VALUES ($1,$2,$3)
            ON CONFLICT(id) DO UPDATE SET runner_id=EXCLUDED.runner_id,profile_id=EXCLUDED.profile_id
            """, [agent, runnerId, profileId], ct);
        await QueueAsync(conn, tx, company, agent, ct);
        await ChatApi.CatchUpAsync(conn, tx, agent, ct);
        await ExecuteAsync(conn, tx, """
            UPDATE conversation_turns SET runner_id=$2,profile_id=$3
            WHERE agent_id=$1 AND status='queued'
            """, [agent, runnerId, profileId], ct);
        await ConversationJobs.QueueResultsAsync(conn, tx, agent, ct);
        await tx.CommitAsync(ct);
        return new { ok = true };
    }

    public static Task<int> QueueAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid company, Guid agent, CancellationToken ct) =>
        ExecuteAsync(conn, tx, """
            INSERT INTO conversation_turns(agent_id,runner_id,profile_id)
            SELECT c.id,c.runner_id,c.profile_id FROM agent_chat_routes c
            JOIN runners r ON r.id=c.runner_id AND r.revoked_at IS NULL
            WHERE c.id=$1 AND studio_runner_profile_available(r.profiles,c.profile_id,true) AND EXISTS (
              SELECT 1 FROM messages WHERE company_id=$2 AND to_type='agent' AND to_id=$3 AND delivered_at IS NULL
            )
            ON CONFLICT DO NOTHING
            """, [agent, company, agent.ToString()], ct);

    public static async Task<object?> ClaimAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runnerId,
        string[] profiles, ICompanyContextReader context, CancellationToken ct)
    {
        var next = await OneAsync(conn, tx, """
            SELECT c.id,c.agent_id,c.chat_thread_id,c.chat_post_id,c.chat_reply_requested,c.tool_job_id
            FROM conversation_turns c JOIN agents a ON a.id=c.agent_id
            WHERE c.runner_id=$1 AND c.status='queued' AND c.profile_id=ANY($2::text[])
              AND NOT EXISTS (SELECT 1 FROM conversation_turns active WHERE active.agent_id=c.agent_id AND active.status='running')
            ORDER BY c.created_at,c.id LIMIT 1 FOR UPDATE OF c,a SKIP LOCKED
            """, [runnerId, profiles], ct);
        if (next is null) return null;
        var agent = (await Organization.DescribeAgentAsync(conn, tx, next.GuidValue("agentId"), ct))!;
        Require(agent["executionWorker"] is false, 409, "Execution workers cannot claim conversation turns.");
        if (next["toolJobId"] is Guid job)
            return await ClaimResultAsync(conn, tx, next, job, agent, context, ct);
        if (next["chatThreadId"] is Guid thread)
        {
            var group = (await OneAsync(conn, tx, """
                UPDATE conversation_turns SET status='running',lease_token=gen_random_uuid(),lease_until=now()+interval '45 seconds'
                WHERE id=$1 RETURNING id,lease_token,profile_id,runner_id
                """, [next["id"]], ct))!;
            group["agent"] = agent;
            group["replyRequested"] = next["chatReplyRequested"] is true;
            group["streamReply"] = group["replyRequested"];
            if (group["replyRequested"] is true)
                group["images"] = await ManyAsync(conn, tx, """
                    SELECT id,file_name,content_type,byte_count FROM chat_post_images WHERE post_id=$1 ORDER BY position
                    """, [next["chatPostId"]], ct);
            group["threadTitle"] = (await OneAsync(conn, tx, "SELECT title FROM chat_threads WHERE id=$1", [thread], ct))!.TextValue("title");
            group["messages"] = await ManyAsync(conn, tx, """
                SELECT kind AS from_type,author_name AS from_name,body,is_prompt FROM (
                  SELECT p.*,p.id=$2 AS is_prompt FROM chat_posts p WHERE p.thread_id=$1 AND
                    (p.created_at,p.id)<=(SELECT created_at,id FROM chat_posts WHERE id=$2)
                  ORDER BY p.created_at DESC,p.id DESC LIMIT 30
                ) history ORDER BY created_at,id
                """, [thread, next["chatPostId"]], ct);
            var groupScope = new ContextScope(agent.GuidValue("companyId"), agent.GuidValue("id"), false);
            group["instructions"] = await context.InstructionsAsync(groupScope, Organization.DepartmentOrder(agent), ct);
            return group;
        }
        var threadAddress = agent.GuidValue("id").ToString();
        var inbox = await ManyAsync(conn, tx, """
            SELECT id,from_type,body FROM messages
            WHERE company_id=$1 AND to_type='agent' AND to_id=$2 AND delivered_at IS NULL ORDER BY created_at LIMIT 24
            """, [agent["companyId"], threadAddress], ct);
        var history = await ManyAsync(conn, tx, """
            SELECT from_type,body FROM (
              SELECT id,from_type,body,created_at FROM messages WHERE company_id=$1 AND (
                (to_type='agent' AND to_id=$2 AND delivered_at IS NOT NULL) OR (from_type='agent' AND from_id=$2)
              ) ORDER BY created_at DESC,id DESC LIMIT 12
            ) history ORDER BY created_at,id
            """, [agent["companyId"], threadAddress], ct);
        var turn = (await OneAsync(conn, tx, """
            UPDATE conversation_turns SET status='running',lease_token=gen_random_uuid(),lease_until=now()+interval '45 seconds',
              message_ids=$2 WHERE id=$1 RETURNING id,lease_token,profile_id,runner_id
            """, [next["id"], inbox.Select(row => row.GuidValue("id")).ToArray()], ct))!;
        var scope = new ContextScope(agent.GuidValue("companyId"), agent.GuidValue("id"), false);
        var visible = await context.SearchAsync(scope, null, ct);
        turn["instructions"] = await context.InstructionsAsync(scope, Organization.DepartmentOrder(agent), ct);
        turn["agent"] = agent;
        turn["messages"] = history.Concat(inbox).ToList();
        turn["context"] = string.Join("\n\n", visible.Where(entry => entry.Kind is not ("prompt" or "policy")).Take(8).Select(entry =>
            $"[{entry.Kind}] {entry.Title} ({entry.Id}; {entry.GitPath ?? entry.SourceRef ?? "company context"}; revision {entry.Revision ?? "current"})\n{entry.Body[..Math.Min(entry.Body.Length, 600)]}"));
        return turn;
    }

    private static async Task<object> ClaimResultAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Dictionary<string, object?> next, Guid job, Dictionary<string, object?> agent, ICompanyContextReader context, CancellationToken ct)
    {
        var origin = (await OneAsync(conn, tx, """
            SELECT j.result,c.chat_post_id,c.message_ids FROM conversation_jobs j
            JOIN conversation_turns c ON c.id=j.origin_turn_id WHERE j.id=$1
            """, [job], ct))!;
        var claimed = (await OneAsync(conn, tx, """
            UPDATE conversation_turns SET status='running',lease_token=gen_random_uuid(),lease_until=now()+interval '45 seconds',tool_attempts=tool_attempts+1
            WHERE id=$1 RETURNING id,lease_token,profile_id,runner_id
            """, [next["id"]], ct))!;
        var scope = new ContextScope(agent.GuidValue("companyId"), agent.GuidValue("id"), false);
        claimed["agent"] = agent;
        claimed["toolResult"] = origin.JsonValue("result");
        claimed["replyRequested"] = true;
        claimed["instructions"] = await context.InstructionsAsync(scope, Organization.DepartmentOrder(agent), ct);
        if (next["chatThreadId"] is Guid thread)
        {
            claimed["streamReply"] = true;
            claimed["threadTitle"] = (await OneAsync(conn, tx, "SELECT title FROM chat_threads WHERE id=$1", [thread], ct))!.TextValue("title");
            claimed["originalRequest"] = (await OneAsync(conn, tx, "SELECT body FROM chat_posts WHERE id=$1 AND thread_id=$2",
                [origin["chatPostId"], thread], ct))?.TextValue("body");
            claimed["messages"] = await ManyAsync(conn, tx, """
                SELECT kind AS from_type,author_name AS from_name,body FROM (
                  SELECT kind,author_name,body,created_at,id FROM chat_posts WHERE thread_id=$1
                  ORDER BY created_at DESC,id DESC LIMIT 14
                ) history ORDER BY created_at,id
                """, [thread], ct);
        }
        else
        {
            var address = agent.GuidValue("id").ToString("D");
            var original = await ManyAsync(conn, tx, "SELECT body FROM messages WHERE id=ANY($1::uuid[]) ORDER BY created_at,id",
                [origin["messageIds"]], ct);
            claimed["originalRequest"] = string.Join("\n", original.TakeLast(4)
                .Select(message => ConversationJobs.Clip(message.TextValue("body")!, 750)));
            claimed["messages"] = await ManyAsync(conn, tx, """
                SELECT from_type,body FROM (
                  SELECT id,from_type,body,created_at FROM messages WHERE company_id=$1 AND (
                    (to_type='agent' AND to_id=$2) OR (from_type='agent' AND from_id=$2)
                  ) ORDER BY created_at DESC,id DESC LIMIT 14
                ) history ORDER BY created_at,id
                """, [agent["companyId"], address], ct);
        }
        return claimed;
    }

    public static async Task<object> UpdateAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid runner, Guid id, string action,
        JsonElement body, CancellationToken ct)
    {
        var turn = await OneAsync(conn, tx, """
            SELECT c.*,a.company_id FROM conversation_turns c JOIN agents a ON a.id=c.agent_id
            WHERE c.id=$1 AND c.runner_id=$2 AND c.lease_token=$3 AND c.status='running' AND c.lease_until>now()
            FOR UPDATE OF c
            """, [id, runner, Id(body.Property("leaseToken").Optional(), "Lease token")], ct)
            ?? throw new ApiError(409, "The conversation lease is no longer valid.");
        if (action == "renew")
        {
            await ExecuteAsync(conn, tx, "UPDATE conversation_turns SET lease_until=now()+interval '45 seconds' WHERE id=$1", [id], ct);
            return new { cancelRequested = false };
        }
        if (action == "image")
        {
            Require(turn["chatReplyRequested"] is true && turn["chatPostId"] is Guid, 404, "Image not found.");
            return await ChatPostImages.ReadAsync(conn, tx, Id(body.Property("id").Optional(), "Image"),
                ChatPostImages.Offset(body), null, turn.GuidValue("chatPostId"), ct);
        }
        if (action == "reply")
            return await ChatReplies.PublishAsync(conn, tx, id, turn, body, ct);
        Require(action == "finish", 404, "Conversation action not found.");
        var status = body.Property("status").Choice("Status", "succeeded", "failed", "canceled");
        var text = body.Property("result").Text("Reply", 20000, status == "succeeded");
        var error = body.Property("error").Text("Error", 2000, false);
        if (turn["chatThreadId"] is Guid thread)
        {
            Guid? finalPost = null;
            if (status == "succeeded" && text != ConversationHarness.NoReply)
            {
                var agent = turn.GuidValue("agentId");
                var name = (await OneAsync(conn, tx, "SELECT name FROM agents WHERE id=$1", [agent], ct))!.TextValue("name")!;
                finalPost = await ChatApi.AddPostAsync(conn, tx, thread, "agent", agent.ToString("D"), name, text, ct);
                await ChatApi.QueueReadingAsync(conn, tx, thread, finalPost.Value, agent, text, ct);
            }
            await ExecuteAsync(conn, tx, """
                UPDATE conversation_turns SET status=$2,error=$3,lease_token=NULL,lease_until=NULL,
                  final_chat_post_id=$4,reply_failure=CASE WHEN $2='failed' THEN 'generation_failed' END,
                  reply_partial=CASE WHEN $2='succeeded' THEN NULL ELSE reply_partial END
                WHERE id=$1
                """, [id, status, error, finalPost], ct);
            return new { ok = true };
        }
        if (status == "canceled" && turn["toolJobId"] is Guid && turn["toolAttempts"] is int attempts && attempts < 3)
            status = "queued";
        await ExecuteAsync(conn, tx, """
            UPDATE conversation_turns SET status=$2,error=$3,lease_token=NULL,lease_until=NULL WHERE id=$1
            """, [id, status, error], ct);
        if (status == "succeeded")
        {
            var agent = turn.GuidValue("agentId");
            var company = turn.GuidValue("companyId");
            if (turn["toolJobId"] is Guid && text.Equals(ConversationHarness.NoReply, StringComparison.Ordinal))
                return new { ok = true };
            await ExecuteAsync(conn, tx, """
                UPDATE messages SET delivered_at=COALESCE(delivered_at,now()) WHERE company_id=$1 AND id=ANY($2::uuid[])
                """, [company, turn["messageIds"]], ct);
            await StudioApi.SendMessageAsync(conn, tx, company, "agent", agent.ToString(),
                JsonSerializer.SerializeToElement(new { toType = "human", toId = "operator", body = text }), ct: ct);
            await QueueAsync(conn, tx, company, agent, ct);
        }
        return new { ok = true };
    }
}
