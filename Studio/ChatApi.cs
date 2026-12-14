using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed class ChatApi(NpgsqlDataSource database)
{
    private const int PageSize = 40;
    private sealed record Identity(string Id, string Name, Guid? Company);
    // Match the history cursor order. A member's own posts never restore their list entry.
    private static string NewActivityAfter(string cursorAt, string cursorPost) => $$"""
        EXISTS (
            SELECT 1 FROM chat_posts v WHERE v.thread_id=m.thread_id
            AND (v.created_at,v.id)>({{cursorAt}},{{cursorPost}})
            AND (v.kind,v.author)<>(m.kind,m.participant)
        )
        """;
    private static readonly string ListVisibility =
        $"(m.hidden_through_at IS NULL OR {NewActivityAfter("m.hidden_through_at", "m.hidden_through_post")})";

    public static bool Matches(string path) => path.StartsWith("/api/chats/", StringComparison.Ordinal);

    public async Task<object> RouteAsync(Cluster cluster, HttpRequest request, string method, string token,
        bool isOperator, JsonElement body, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var parts = request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var identity = await IdentifyAsync(conn, token, isOperator, ct);
        if (parts is ["api", "chats", "session"] && method == "GET")
            return new { identity.Id, identity.Name, companyId = identity.Company };
        var hide = parts.Length == 5 && parts[4] == "hide" && method == "POST";
        Require(parts.Length is 3 or 4 || hide, 404, "Chat route not found.");
        var company = Id(parts[2], "Company");
        Require(identity.Company is null || identity.Company == company, 404, "Company not found.");
        await Organization.RequireCompanyAsync(conn, company, ct);
        if (method == "GET")
        {
            if (parts.Length == 3) return await ListAsync(conn, company, identity, ct);
            var thread = Id(parts[3], "Chat");
            if (!request.Query.TryGetValue("operationId", out var key))
                return await DetailAsync(conn, company, thread, identity, request.Query["before"].ToString(), ct);
            await RequireMemberAsync(conn, null, company, thread, identity, false, ct);
            var receipt = await ReadPostReceiptAsync(conn, null, company, identity.Id, Id(key.ToString(), "Operation"), ct);
            return new { postId = receipt?.GuidValue("threadId") == thread ? receipt.GuidValue("postId") : (Guid?)null };
        }

        Require(method == "POST", 405, "Use GET or POST.");
        return (await cluster.WriteAsync(async () =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            object result;
            if (parts.Length == 3)
                result = await CreateAsync(conn, tx, company, identity, body, ct);
            else if (parts.Length == 4 && parts[3] == "people")
            {
                Require(isOperator, 403, "Only the operator can add people.");
                result = await AddPersonAsync(conn, tx, company, body, ct);
            }
            else
            {
                var thread = Id(parts[3], "Chat");
                await RequireMemberAsync(conn, tx, company, thread, identity, true, ct);
                result = hide ? await HideAsync(conn, tx, thread, identity, body, ct)
                    : await SendAsync(conn, tx, company, thread, identity, body, ct);
            }
            await tx.CommitAsync(ct);
            return result;
        }))!;
    }

    private static async Task<Identity> IdentifyAsync(NpgsqlConnection conn, string token, bool isOperator, CancellationToken ct)
    {
        if (isOperator) return new("operator", "Operator", null);
        var person = await OneAsync(conn, null, """
            SELECT id,company_id,name FROM activity_people WHERE token_hash=$1 AND revoked_at IS NULL
            """, [Digest(token)], ct) ?? throw new ApiError(401, "Enter your personal chat token.");
        return new(person.GuidValue("id").ToString("D"), person.TextValue("name")!, person.GuidValue("companyId"));
    }

    private static async Task<object> ListAsync(NpgsqlConnection conn, Guid company, Identity identity, CancellationToken ct)
    {
        var rows = await ManyAsync(conn, null, $$"""
            SELECT t.id,t.title,t.updated_at,left(p.body,140) AS preview,
                {{ListVisibility}} AS visible,m.hidden_through_post::text AS hidden_through
            FROM chat_threads t
            JOIN chat_members m ON m.thread_id=t.id AND m.kind='human' AND m.participant=$2
            LEFT JOIN LATERAL (SELECT body FROM chat_posts WHERE thread_id=t.id ORDER BY created_at DESC,id DESC LIMIT 1) p ON true
            WHERE t.company_id=$1 ORDER BY t.updated_at DESC,t.id
            """, [company, identity.Id], ct);
        var threads = new List<Dictionary<string, object?>>();
        var hiddenThrough = new Dictionary<Guid, string>();
        foreach (var row in rows)
        {
            if (row.Remove("hiddenThrough", out var cursor) && cursor is string value)
                hiddenThrough[row.GuidValue("id")] = value;
            if (row.Remove("visible", out var visible) && visible is true) threads.Add(row);
        }
        return new
        {
            identity.Id,
            identity.Name,
            canAddPeople = identity.Company is null,
            people = await ManyAsync(conn, null, """
                SELECT id::text,name FROM activity_people WHERE company_id=$1 AND revoked_at IS NULL
                UNION ALL SELECT 'operator','Operator' ORDER BY name
                """, [company], ct),
            agents = await ManyAsync(conn, null, """
                SELECT a.id,a.name,EXISTS (SELECT 1 FROM agent_chat_routes cr
                  JOIN runners r ON r.id=cr.runner_id AND r.revoked_at IS NULL WHERE cr.id=a.id) AS can_reply
                FROM agents a WHERE a.company_id=$1 AND NOT a.execution_worker ORDER BY a.name
                """, [company], ct),
            threads,
            hiddenThrough
        };
    }

    private static async Task<Dictionary<string, object?>> RequireMemberAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid company, Guid thread, Identity identity, bool locked, CancellationToken ct) =>
        await OneAsync(conn, tx, """
            SELECT t.id,t.title,t.updated_at FROM chat_threads t JOIN chat_members m ON m.thread_id=t.id
            WHERE t.company_id=$1 AND t.id=$2 AND m.kind='human' AND m.participant=$3
            """ + (locked ? " FOR UPDATE OF t" : ""), [company, thread, identity.Id], ct)
        ?? throw new ApiError(404, "Chat not found.");

    private static async Task<object> HideAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid thread, Identity identity,
        JsonElement body, CancellationToken ct)
    {
        var lastSeen = body.Property("lastSeen").OptionalId("Last message");
        if (lastSeen is Guid post)
            Require(await OneAsync(conn, tx, "SELECT id FROM chat_posts WHERE thread_id=$1 AND id=$2",
                [thread, post], ct) is not null, 400, "That message does not belong to this chat.");

        // A null cursor means the member saw an empty thread. Replaying an older request
        // leaves any newer hide cursor in place. A hide defeated by a newer post
        // must not publish a draft invalidation cursor to this member's sessions.
        await ExecuteAsync(conn, tx, $$"""
            WITH cursor AS (
                SELECT COALESCE((SELECT created_at FROM chat_posts WHERE thread_id=$1 AND id=$3), '-infinity') AS at,
                    COALESCE($3::uuid, '00000000-0000-0000-0000-000000000000') AS post
            )
            UPDATE chat_members m SET hidden_through_at=c.at,hidden_through_post=c.post FROM cursor c
            WHERE m.thread_id=$1 AND m.kind='human' AND m.participant=$2
                AND (m.hidden_through_at IS NULL OR (m.hidden_through_at,m.hidden_through_post)<(c.at,c.post))
                AND NOT {{NewActivityAfter("c.at", "c.post")}}
            """, [thread, identity.Id, lastSeen], ct);
        return (await OneAsync(conn, tx, $$"""
            SELECT {{ListVisibility}} AS visible,m.hidden_through_post::text AS hidden_through
            FROM chat_threads t JOIN chat_members m ON m.thread_id=t.id
            WHERE t.id=$1 AND m.kind='human' AND m.participant=$2
            """, [thread, identity.Id], ct))!;
    }

    private static async Task<object> DetailAsync(NpgsqlConnection conn, Guid company, Guid thread, Identity identity,
        string before, CancellationToken ct)
    {
        var chat = await RequireMemberAsync(conn, null, company, thread, identity, false, ct);
        var olderThan = before.Length == 0 ? (Guid?)null : Id(before, "Message cursor");
        var rows = await ReadPostsAsync(conn, null, thread, olderThan, ct, identity.Id);
        return new
        {
            chat,
            posts = rows.Take(PageSize).Reverse().ToArray(),
            older = rows.Count > PageSize ? rows[PageSize - 1]["id"] : null,
            members = await ManyAsync(conn, null, """
                SELECT m.kind,m.participant AS id,
                  CASE WHEN m.participant='operator' THEN 'Operator' ELSE COALESCE(p.name,a.name,'Former participant') END AS name,
                  (r.id IS NOT NULL) AS can_reply
                FROM chat_members m LEFT JOIN activity_people p ON m.kind='human' AND p.id::text=m.participant
                LEFT JOIN agents a ON m.kind='agent' AND a.id::text=m.participant
                LEFT JOIN agent_chat_routes cr ON cr.id=a.id LEFT JOIN runners r ON cr.runner_id=r.id AND r.revoked_at IS NULL
                WHERE m.thread_id=$1 ORDER BY m.kind DESC,name
                """, [thread], ct),
            replies = await ManyAsync(conn, null, """
                SELECT DISTINCT ON (t.agent_id) a.name,t.status,t.error FROM conversation_turns t JOIN agents a ON a.id=t.agent_id
                WHERE t.chat_thread_id=$1 ORDER BY t.agent_id,t.created_at DESC,t.id DESC
                """, [thread], ct)
        };
    }

    private static Task<List<Dictionary<string, object?>>> ReadPostsAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid thread, Guid? before, CancellationToken ct, string? actor = null) => ManyAsync(conn, tx, """
        SELECT p.id,p.kind,p.author,p.author_name,p.body,p.created_at,r.operation_id
        FROM chat_posts p LEFT JOIN chat_post_receipts r ON r.post_id=p.id AND r.actor=$4::text
        WHERE p.thread_id=$1 AND (
          $2::uuid IS NULL OR (p.created_at,p.id)<(SELECT created_at,id FROM chat_posts WHERE thread_id=$1 AND id=$2))
        ORDER BY p.created_at DESC,p.id DESC LIMIT $3
        """, [thread, before, PageSize + 1, actor], ct);

    private static async Task<object> CreateAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, Identity identity,
        JsonElement body, CancellationToken ct, Guid? agentParticipant = null)
    {
        var humans = Members(body, "people");
        var people = (agentParticipant is null ? humans.Append(identity.Id) : humans)
            .Select(person => person == "operator" ? person : Id(person, "Person").ToString("D")).Distinct().ToArray();
        var selectedAgents = Members(body, "agents").Select(value => Id(value, "Agent"));
        var agents = (agentParticipant is Guid member ? selectedAgents.Append(member) : selectedAgents).Distinct().ToArray();
        Require(people.Length + agents.Length >= 2, 400, "Choose at least one other participant.");
        var peopleIds = people.Where(person => person != "operator").Select(person => Id(person, "Person")).ToArray();
        Require((await ManyAsync(conn, tx, """
            SELECT id FROM activity_people WHERE company_id=$1 AND revoked_at IS NULL AND id=ANY($2::uuid[])
            """, [company, peopleIds], ct)).Count == peopleIds.Length, 400, "Choose active people from this company.");
        Require((await ManyAsync(conn, tx, """
            SELECT id FROM agents WHERE company_id=$1 AND NOT execution_worker AND id=ANY($2::uuid[])
            """, [company, agents], ct)).Count == agents.Length, 400, "Choose agents from this company.");
        var thread = (await OneAsync(conn, tx, "INSERT INTO chat_threads(company_id,title) VALUES ($1,$2) RETURNING id",
            [company, body.Property("title").Text("Chat name", 160)], ct))!.GuidValue("id");
        await ExecuteAsync(conn, tx, """
            INSERT INTO chat_members(thread_id,kind,participant)
            SELECT $1,'human',person FROM unnest($2::text[]) person
            UNION ALL SELECT $1,'agent',agent::text FROM unnest($3::uuid[]) agent
            """, [thread, people, agents], ct);
        if (agentParticipant is not null)
        {
            var message = body.Property("body").Text("Message", 20000);
            var post = await AddPostAsync(conn, tx, thread, "agent", identity.Id, identity.Name, message, ct);
            await QueueRepliesAsync(conn, tx, thread, post, message, body, agentParticipant, ct);
        }
        return new { id = thread };
    }

    private static Task<Dictionary<string, object?>?> ReadPostReceiptAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid company, string actor, Guid operation, CancellationToken ct) => OneAsync(conn, tx, """
        SELECT thread_id,post_id,fingerprint FROM chat_post_receipts WHERE company_id=$1 AND actor=$2 AND operation_id=$3
        """, [company, actor, operation], ct);

    private static async Task<object> SendAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, Guid thread, Identity identity,
        JsonElement body, CancellationToken ct)
    {
        var message = body.Property("body").Text("Message", 20000);
        Guid? operation = null;
        string? fingerprint = null;
        if (body.Property("operationId").ValueKind != JsonValueKind.Undefined)
        {
            operation = Id(body.Property("operationId").Optional(), "Operation");
            var asks = Members(body, "askAgents").Select(value => Id(value, "Agent")).Distinct().Order().ToArray();
            fingerprint = Digest(JsonSerializer.Serialize(new { thread, message, asks }));
            await ExecuteAsync(conn, tx, "SELECT pg_advisory_xact_lock(hashtextextended($1,0))",
                [$"chat-post:{company:D}:{identity.Id}:{operation:D}"], ct);
            var receipt = await ReadPostReceiptAsync(conn, tx, company, identity.Id, operation.Value, ct);
            if (receipt is not null)
            {
                Require(receipt.TextValue("fingerprint") == fingerprint, 409, "This operation already sent a different message.");
                return new { id = receipt.GuidValue("postId") };
            }
        }
        var post = await AddPostAsync(conn, tx, thread, "human", identity.Id, identity.Name, message, ct);
        await QueueRepliesAsync(conn, tx, thread, post, message, body, null, ct);
        if (operation.HasValue)
            await ExecuteAsync(conn, tx, """
                INSERT INTO chat_post_receipts(company_id,actor,operation_id,fingerprint,thread_id,post_id)
                VALUES ($1,$2,$3,$4,$5,$6)
                """, [company, identity.Id, operation, fingerprint, thread, post], ct);
        return new { id = post };
    }

    private static async Task QueueRepliesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid thread, Guid post,
        string message, JsonElement body, Guid? senderAgent, CancellationToken ct, bool requestMentionReplies = true)
    {
        var members = await ManyAsync(conn, tx, """
            SELECT m.kind,m.participant,CASE WHEN m.participant='operator' THEN 'Operator' ELSE COALESCE(p.name,a.name) END AS name
            FROM chat_members m LEFT JOIN activity_people p ON m.kind='human' AND p.id::text=m.participant AND p.revoked_at IS NULL
            LEFT JOIN agents a ON m.kind='agent' AND a.id::text=m.participant WHERE m.thread_id=$1
            """, [thread], ct);
        var participants = members.Where(member => member.TextValue("kind") == "agent")
            .Select(member => Id(member.TextValue("participant"), "Agent")).Where(agent => agent != senderAgent).ToArray();
        var explicitReplies = Members(body, "askAgents").Select(value => Id(value, "Agent")).ToArray();
        Require(explicitReplies.All(participants.Contains), 400, "Ask other agents in this chat to reply.");
        var mentioned = MatchNames(members, message);
        var mentionedAgents = members.Where(member => member.TextValue("kind") == "agent" &&
            mentioned.Contains(member.TextValue("name") ?? "")).Select(member => Id(member.TextValue("participant"), "Agent"));
        var addressed = explicitReplies.Concat(mentionedAgents).ToHashSet();
        var explicitlyAddressed = mentioned.Count > 0 || explicitReplies.Length > 0 ||
            Regex.IsMatch(message, @"(?<!\S)@[\p{L}\p{N}]", RegexOptions.CultureInvariant);
        var wake = members.Count > 2 && explicitlyAddressed ? participants.Where(addressed.Contains).ToArray() : participants;
        var directHumanChat = senderAgent is null && members.Count == 2 && participants.Length == 1;
        var replies = requestMentionReplies
            ? wake.Where(agent => addressed.Contains(agent) || directHumanChat).ToArray()
            : [];
        await ExecuteAsync(conn, tx, """
            UPDATE chat_posts SET wake_agents=$2::uuid[],reply_agents=$3::uuid[] WHERE id=$1
            """, [post, wake, replies], ct);
        await ExecuteAsync(conn, tx, """
            INSERT INTO conversation_turns(agent_id,runner_id,profile_id,chat_thread_id,chat_post_id,chat_reply_requested)
            SELECT cr.id,cr.runner_id,cr.profile_id,$1,$2,cr.id=ANY($4::uuid[]) FROM agent_chat_routes cr
            JOIN runners r ON r.id=cr.runner_id AND r.revoked_at IS NULL WHERE cr.id=ANY($3::uuid[])
            """, [thread, post, wake, replies], ct);
    }

    private static HashSet<string> MatchNames(List<Dictionary<string, object?>> members, string message)
    {
        if (!message.Contains('@')) return [];
        var names = members.Select(member => member.TextValue("name")).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => name.Length).Select(Regex.Escape).ToArray();
        if (names.Length == 0) return [];
        return Regex.Matches(message, $@"(?<!\S)@({string.Join('|', names)})(?=$|[\s.,!?:;)])",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(250))
            .Select(match => match.Groups[1].Value).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static async Task<Guid> AddPostAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid thread, string kind,
        string author, string name, string text, CancellationToken ct)
    {
        await ExecuteAsync(conn, tx, "UPDATE chat_threads SET updated_at=clock_timestamp() WHERE id=$1", [thread], ct);
        var post = await OneAsync(conn, tx, """
            INSERT INTO chat_posts(thread_id,kind,author,author_name,body) VALUES ($1,$2,$3,$4,$5) RETURNING id
            """, [thread, kind, author, name, text], ct);
        return post!.GuidValue("id");
    }

    internal static Task QueueReadingAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid thread, Guid post, Guid sender,
        string message, CancellationToken ct) => QueueRepliesAsync(conn, tx, thread, post, message, default, sender, ct, requestMentionReplies: false);

    internal static Task CatchUpAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid agent, CancellationToken ct) =>
        ExecuteAsync(conn, tx, """
            INSERT INTO conversation_turns(agent_id,runner_id,profile_id,chat_thread_id,chat_post_id,chat_reply_requested)
            SELECT cr.id,cr.runner_id,cr.profile_id,p.thread_id,p.id,cr.id=ANY(p.reply_agents)
            FROM agent_chat_routes cr JOIN chat_posts p ON cr.id=ANY(p.wake_agents)
            WHERE cr.id=$1
            ORDER BY p.created_at,p.id ON CONFLICT (agent_id,chat_post_id) WHERE chat_post_id IS NOT NULL
            DO UPDATE SET runner_id=EXCLUDED.runner_id,profile_id=EXCLUDED.profile_id
            WHERE conversation_turns.status='queued'
            """, [agent], ct);

    internal static async Task<object> AgentToolAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, Guid agent,
        string action, JsonElement body, CancellationToken ct)
    {
        var record = (await OneAsync(conn, tx, """
            SELECT name,CASE WHEN execution_worker THEN COALESCE(parent_id,id) ELSE id END AS participant
            FROM agents WHERE company_id=$1 AND id=$2
            """, [company, agent], ct))!;
        var member = record.GuidValue("participant");
        var identity = new Identity(agent.ToString("D"), record.TextValue("name")!, company);
        if (action == "chat_directory")
            return new
            {
                people = await ManyAsync(conn, tx, """
                    SELECT id::text,name FROM activity_people WHERE company_id=$1 AND revoked_at IS NULL
                    UNION ALL SELECT 'operator','Operator' ORDER BY name
                    """, [company], ct),
                agents = await ManyAsync(conn, tx, "SELECT id,name FROM agents WHERE company_id=$1 AND NOT execution_worker ORDER BY name",
                    [company], ct)
            };
        if (action == "chat_start") return await CreateAsync(conn, tx, company, identity, body, ct, member);
        if (action == "chat_list")
            return new { threads = await ManyAsync(conn, tx, """
                SELECT t.id,t.title,t.updated_at FROM chat_threads t JOIN chat_members m ON m.thread_id=t.id
                WHERE t.company_id=$1 AND m.kind='agent' AND m.participant=$2::text ORDER BY t.updated_at DESC,t.id
                """, [company, member], ct) };
        var thread = Id(body.Property("threadId").Optional(), "Chat");
        Require(await OneAsync(conn, tx, """
            SELECT t.id FROM chat_threads t JOIN chat_members m ON m.thread_id=t.id
            WHERE t.company_id=$1 AND t.id=$2 AND m.kind='agent' AND m.participant=$3::text
            """, [company, thread, member], ct) is not null, 404, "Chat not found.");
        if (action == "chat_read")
        {
            var before = body.Property("before").OptionalId("Message cursor");
            var posts = await ReadPostsAsync(conn, tx, thread, before, ct);
            return new { posts = posts.Take(PageSize).Reverse().ToArray(), older = posts.Count > PageSize ? posts[PageSize - 1]["id"] : null };
        }
        var message = body.Property("body").Text("Message", 20000);
        var post = await AddPostAsync(conn, tx, thread, "agent", identity.Id, identity.Name, message, ct);
        await QueueRepliesAsync(conn, tx, thread, post, message, body, member, ct);
        return new { id = post };
    }

    private static async Task<object> AddPersonAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        JsonElement body, CancellationToken ct)
    {
        var repository = await CompanyConfiguration.RequireCheckoutAsync(conn, tx, company, ct);
        var token = Token();
        var person = await OneAsync(conn, tx, """
            INSERT INTO activity_people(company_id,name,token_hash) VALUES ($1,$2,$3) RETURNING id,name
            """, [company, body.Property("name").Text("Name", 160), Digest(token)], ct);
        await CompanyConfiguration.RecordAsync(conn, tx, company, repository, "add chat participant", ct);
        return new { person, token };
    }

    private static string[] Members(JsonElement body, string key)
    {
        var values = body.Property(key);
        if (values.ValueKind == JsonValueKind.Undefined) return [];
        Require(values.ValueKind == JsonValueKind.Array && values.GetArrayLength() <= 50, 400, "Choose up to 50 participants.");
        return values.EnumerateArray().Select(value => value.Text("Participant", 36)).Distinct(StringComparer.Ordinal).ToArray();
    }
}
