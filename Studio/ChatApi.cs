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

    public static bool Matches(string path) => path.StartsWith("/api/chats/", StringComparison.Ordinal);

    public async Task<object> RouteAsync(Cluster cluster, HttpRequest request, string method, string token,
        bool isOperator, JsonElement body, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var parts = request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var identity = await IdentifyAsync(conn, token, isOperator, ct);
        if (parts is ["api", "chats", "session"] && method == "GET")
            return new { identity.Name, companyId = identity.Company };
        Require(parts.Length is 3 or 4 || parts.Length == 5 && parts[4] == "hide" && method == "POST", 404, "Chat route not found.");
        var company = Id(parts[2], "Company");
        Require(identity.Company is null || identity.Company == company, 404, "Company not found.");
        await Organization.RequireCompanyAsync(conn, company, ct);
        if (method == "GET")
            return parts.Length == 3 ? await ListAsync(conn, company, identity, ct)
                : await DetailAsync(conn, company, Id(parts[3], "Chat"), identity, request.Query["before"].ToString(), ct);

        Require(method == "POST", 405, "Use GET or POST.");
        return (await cluster.WriteAsync(async () =>
        {
            await using var tx = await conn.BeginTransactionAsync(ct);
            var operation = parts.Length != 4 || parts[3] != "people"
                ? body.Property("operationId").OptionalId("Chat operation") : null;
            var fingerprint = operation.HasValue ? Digest($"{request.Path.Value}\n{body.GetRawText()}") : "";
            if (operation is Guid key)
            {
                await ExecuteAsync(conn, tx, "SELECT pg_advisory_xact_lock(hashtextextended($1,0))",
                    [$"{company:D}:{identity.Id}:{key:D}"], ct);
                var prior = await OneAsync(conn, tx, """
                    SELECT fingerprint,result FROM chat_operations WHERE company_id=$1 AND actor=$2 AND operation_id=$3
                    """, [company, identity.Id, key], ct);
                if (prior is not null)
                {
                    Require(prior.TextValue("fingerprint") == fingerprint, 409, "That message operation already has a different payload.");
                    return prior.JsonValue("result");
                }
            }
            object result;
            if (parts.Length == 3)
                result = await CreateAsync(conn, tx, company, identity, body, ct);
            else if (parts[3] == "people")
            {
                Require(isOperator, 403, "Only the operator can add people.");
                result = await AddPersonAsync(conn, tx, company, body, ct);
            }
            else
            {
                var thread = Id(parts[3], "Chat");
                await RequireMemberAsync(conn, tx, company, thread, identity, true, ct);
                result = parts.Length == 5 ? await HideAsync(conn, tx, thread, identity, body, ct)
                    : await SendAsync(conn, tx, thread, identity, body, ct);
            }
            if (operation is Guid operationId)
                await ExecuteAsync(conn, tx, """
                    INSERT INTO chat_operations(company_id,actor,operation_id,fingerprint,result) VALUES($1,$2,$3,$4,$5)
                    """, [company, identity.Id, operationId, fingerprint, JsonSerializer.SerializeToElement(result)], ct);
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

    private static async Task<object> ListAsync(NpgsqlConnection conn, Guid company, Identity identity, CancellationToken ct) => new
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
              JOIN runners r ON r.id=cr.runner_id AND r.revoked_at IS NULL
              WHERE cr.id=a.id AND studio_runner_profile_available(r.profiles,cr.profile_id,true)) AS can_reply
            FROM agents a WHERE a.company_id=$1 AND NOT a.execution_worker ORDER BY a.name
            """, [company], ct),
        threads = await ManyAsync(conn, null, """
            SELECT t.id,t.title,t.updated_at,left(p.body,140) AS preview, participants.names AS participants FROM chat_threads t
            JOIN chat_members m ON m.thread_id=t.id AND m.kind='human' AND m.participant=$2
            LEFT JOIN LATERAL (SELECT body FROM chat_posts WHERE thread_id=t.id ORDER BY created_at DESC,id DESC LIMIT 1) p ON true
            CROSS JOIN LATERAL (
              SELECT array_agg(COALESCE(a.name,h.name,'Operator') ORDER BY n.kind,n.participant) AS names
              FROM chat_members n LEFT JOIN agents a ON n.kind='agent' AND n.participant=a.id::text
              LEFT JOIN activity_people h ON n.kind='human' AND n.participant=h.id::text
              WHERE n.thread_id=t.id AND n.participant<>$2
            ) participants
            WHERE t.company_id=$1 AND (m.hidden_at IS NULL OR EXISTS (
                SELECT 1 FROM chat_posts v WHERE v.thread_id=t.id AND v.author<>$2 AND v.created_at>m.hidden_at
            )) ORDER BY t.updated_at DESC,t.id
            """, [company, identity.Id], ct),
    };

    private static async Task<Dictionary<string, object?>> RequireMemberAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid company, Guid thread, Identity identity, bool locked, CancellationToken ct) =>
        await OneAsync(conn, tx, """
            SELECT t.id,t.title FROM chat_threads t JOIN chat_members m ON m.thread_id=t.id
            WHERE t.company_id=$1 AND t.id=$2 AND m.kind='human' AND m.participant=$3
            """ + (locked ? " FOR UPDATE OF t" : ""), [company, thread, identity.Id], ct)
        ?? throw new ApiError(404, "Chat not found.");

    private static async Task<object> DetailAsync(NpgsqlConnection conn, Guid company, Guid thread, Identity identity,
        string before, CancellationToken ct)
    {
        var chat = await RequireMemberAsync(conn, null, company, thread, identity, false, ct);
        var olderThan = before.Length == 0 ? (Guid?)null : Id(before, "Message cursor");
        var rows = await ReadPostsAsync(conn, null, thread, olderThan, ct);
        var posts = rows.Take(PageSize).Reverse().ToArray();
        foreach (var post in posts)
            if (post.TextValue("kind") == "agent" && post.TextValue("body") is string markdown)
                post["bodyHtml"] = DocumentMarkdown.Html(markdown);
        return new
        {
            chat,
            posts,
            older = rows.Count > PageSize ? rows[PageSize - 1]["id"] : null,
            members = await ManyAsync(conn, null, """
                SELECT m.kind,m.participant AS id,
                  CASE WHEN m.participant='operator' THEN 'Operator' ELSE COALESCE(p.name,a.name,'Former participant') END AS name,
                  studio_runner_profile_available(r.profiles,cr.profile_id,true) AS can_reply
                FROM chat_members m LEFT JOIN activity_people p ON m.kind='human' AND p.id::text=m.participant
                LEFT JOIN agents a ON m.kind='agent' AND a.id::text=m.participant
                LEFT JOIN agent_chat_routes cr ON cr.id=a.id LEFT JOIN runners r ON cr.runner_id=r.id AND r.revoked_at IS NULL
                WHERE m.thread_id=$1 ORDER BY m.kind DESC,name
                """, [thread], ct),
            replies = await ManyAsync(conn, null, """
                SELECT DISTINCT ON (t.agent_id) a.name,t.status,t.error FROM conversation_turns t JOIN agents a ON a.id=t.agent_id
                WHERE t.chat_thread_id=$1 AND t.chat_reply_requested AND (t.status <> 'queued' OR EXISTS (
                    SELECT 1 FROM runners r WHERE r.id=t.runner_id AND r.revoked_at IS NULL
                        AND studio_runner_profile_available(r.profiles,t.profile_id,true)
                )) ORDER BY t.agent_id,t.created_at DESC,t.id DESC
                """, [thread], ct)
        };
    }

    private static Task<List<Dictionary<string, object?>>> ReadPostsAsync(NpgsqlConnection conn, NpgsqlTransaction? tx,
        Guid thread, Guid? before, CancellationToken ct) => ManyAsync(conn, tx, """
        SELECT id,kind,author,author_name,body,created_at FROM chat_posts p WHERE p.thread_id=$1 AND (
          $2::uuid IS NULL OR (p.created_at,p.id)<(SELECT created_at,id FROM chat_posts WHERE thread_id=$1 AND id=$2))
        ORDER BY p.created_at DESC,p.id DESC LIMIT $3
        """, [thread, before, PageSize + 1], ct);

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
        Guid? postId = null;
        if (agentParticipant is not null || body.Property("body").ValueKind != JsonValueKind.Undefined)
        {
            var message = body.Property("body").Text("Message", 20000);
            postId = await AddPostAsync(conn, tx, thread, agentParticipant is null ? "human" : "agent",
                identity.Id, identity.Name, message, ct);
            await QueueRepliesAsync(conn, tx, thread, postId.Value, message, body, agentParticipant, ct);
        }
        return new { id = thread, postId };
    }

    private static async Task<object> HideAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid thread, Identity identity,
        JsonElement body, CancellationToken ct)
    {
        var lastSeen = body.Property("lastSeen").OptionalId("Last message");
        Require(lastSeen is null || await OneAsync(conn, tx, "SELECT id FROM chat_posts WHERE id=$1 AND thread_id=$2",
            [lastSeen, thread], ct) is not null, 400, "That message does not belong to this chat.");
        await ExecuteAsync(conn, tx, """
            UPDATE chat_members SET hidden_at=GREATEST(hidden_at,COALESCE(
                (SELECT created_at FROM chat_posts WHERE thread_id=$1 AND id=$3::uuid), '-infinity'::timestamptz))
            WHERE thread_id=$1 AND kind='human' AND participant=$2
            """, [thread, identity.Id, lastSeen], ct);
        var visibility = await OneAsync(conn, tx, """
            SELECT EXISTS (
                SELECT 1 FROM chat_posts p WHERE p.thread_id=m.thread_id AND p.author<>$2 AND p.created_at>m.hidden_at
            ) AS visible FROM chat_members m
            WHERE m.thread_id=$1 AND m.kind='human' AND m.participant=$2
            """, [thread, identity.Id], ct);
        return new { ok = true, visible = visibility?["visible"] is true };
    }

    private static async Task<object> SendAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid thread, Identity identity,
        JsonElement body, CancellationToken ct)
    {
        var message = body.Property("body").Text("Message", 20000);
        var post = await AddPostAsync(conn, tx, thread, "human", identity.Id, identity.Name, message, ct);
        await QueueRepliesAsync(conn, tx, thread, post, message, body, null, ct);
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
            JOIN runners r ON r.id=cr.runner_id AND r.revoked_at IS NULL
            WHERE cr.id=ANY($3::uuid[]) AND studio_runner_profile_available(r.profiles,cr.profile_id,true)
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

    internal static async Task<Guid> RequestReviewAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        Guid requester, Guid participant, Guid reviewer, string title, string message, CancellationToken ct, Guid? thread = null) =>
        (await RequestAgentAsync(conn, tx, company, requester, participant, reviewer, title, message, ct, thread)).Thread;

    internal static async Task<(Guid Thread, Guid Post)> RequestAgentAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        Guid requester, Guid participant, Guid recipient, string title, string message, CancellationToken ct, Guid? existingThread = null)
    {
        var author = await OneAsync(conn, tx, "SELECT name FROM agents WHERE id=$1 AND company_id=$2", [requester, company], ct)
            ?? throw new ApiError(404, "The requesting agent is unavailable.");
        var thread = existingThread ?? (await OneAsync(conn, tx, "INSERT INTO chat_threads(company_id,title) VALUES ($1,$2) RETURNING id",
            [company, title], ct))!.GuidValue("id");
        await ExecuteAsync(conn, tx, """
            INSERT INTO chat_members(thread_id,kind,participant)
            SELECT $1,'agent',member::text FROM unnest($2::uuid[]) member
            ON CONFLICT DO NOTHING
            """, [thread, new[] { participant, recipient }.Distinct().ToArray()], ct);
        var post = await AddPostAsync(conn, tx, thread, "agent", requester.ToString("D"), author.TextValue("name")!, message, ct);
        await ExecuteAsync(conn, tx, """
            UPDATE chat_posts SET wake_agents=ARRAY[$2::uuid],reply_agents=ARRAY[$2::uuid] WHERE id=$1
            """, [post, recipient], ct);
        await CatchUpAsync(conn, tx, recipient, ct);
        return (thread, post);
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
            JOIN runners r ON r.id=cr.runner_id AND r.revoked_at IS NULL
            WHERE cr.id=$1 AND studio_runner_profile_available(r.profiles,cr.profile_id,true)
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
