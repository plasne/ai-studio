using System.Text.Json;
using System.Text.RegularExpressions;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed partial class ChatApi
{
    private sealed record Participant(string Id, string Name, bool IsAgent);

    private static object? FirstMessageDelivery(Dictionary<string, object?>? receipt) =>
        receipt?["firstMessage"] is not true ? null : new { id = receipt.GuidValue("threadId"), postId = receipt.GuidValue("postId") };

    private static async Task<object> SendFirstMessageAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        Identity identity, JsonElement body, CancellationToken ct)
    {
        var operation = Id(body.Property("operationId").Optional(), "Operation");
        var title = body.Property("title").Text("Chat name", 160, required: false);
        var attachmentIds = ChatPostImages.AttachmentIds(body);
        var draft = attachmentIds.Length == 0 ? (Guid?)null : Id(body.Property("draftId").Optional(), "Draft");
        var message = body.Property("body").Text("Message", 20000, required: attachmentIds.Length == 0);
        var people = Members(body, "people").Append(identity.Id)
            .Select(person => person == "operator" ? person : Id(person, "Person").ToString("D"))
            .Distinct().Order(StringComparer.Ordinal).ToArray();
        var agents = AgentIds(body, "agents");
        var asks = AgentIds(body, "askAgents");
        var confirmedUnavailable = AgentIds(body, "confirmedUnavailable");
        var mentions = ReadMentionSelections(body);
        var fingerprint = Digest(draft is null
            ? JsonSerializer.Serialize(new { title, message, people, agents, asks, confirmedUnavailable, mentions })
            : JsonSerializer.Serialize(new { title, message, people, agents, asks, confirmedUnavailable, mentions, draft, attachmentIds }));

        // Wait for any concurrent use of this key before reading its committed result.
        await ExecuteAsync(conn, tx, "SELECT pg_advisory_xact_lock(hashtextextended($1,0))",
            [$"chat-post:{company:D}:{identity.Id}:{operation:D}"], ct);
        var receipt = await ReadPostReceiptAsync(conn, tx, company, identity.Id, operation, ct);
        if (receipt is not null)
        {
            Require(receipt["firstMessage"] is true && receipt.TextValue("fingerprint") == fingerprint, 409, "This operation already sent a different first message.");
            return new { delivery = FirstMessageDelivery(receipt) };
        }

        var members = await ReadParticipantsAsync(conn, tx, company, people, agents, ct);
        Require(asks.All(agents.Contains), 400, "Ask only agents in this chat to reply.");
        var mentioned = ResolveFirstMessageMentions(members.Where(member => member.Id != identity.Id).ToArray(), message, mentions);
        var addressed = asks.Concat(mentioned.Where(member => member.IsAgent).Select(member => Id(member.Id))).ToHashSet();
        var direct = members.Length == 2 && agents.Length == 1;
        var requested = direct ? agents : agents.Where(addressed.Contains).ToArray();
        var wake = direct || (mentioned.Count == 0 && asks.Length == 0) ? agents : requested;
        var available = (await ManyAsync(conn, tx, $"""
            SELECT cr.id FROM agent_chat_routes cr JOIN runners r ON r.id=cr.runner_id AND r.revoked_at IS NULL
            WHERE cr.id=ANY($1::uuid[]) AND {HasConversationProfile} FOR SHARE OF cr,r
            """, [wake], ct)).Select(row => row.GuidValue("id")).ToHashSet();
        Require(confirmedUnavailable.All(requested.Contains), 400, "Confirm reply changes for requested agents only.");
        var unavailable = requested.Where(agent => !available.Contains(agent)).ToArray();
        var effective = requested.Except(unavailable).ToArray();
        if (!unavailable.SequenceEqual(confirmedUnavailable))
            return new { replyReview = new { unavailable, available = effective } };

        var attachmentReview = await ChatPostImages.ReviewAsync(conn, tx, requested, attachmentIds, ct);
        if (attachmentReview is not null) return new { attachmentReview };

        if (title.Length == 0)
        {
            title = string.Join(", ", members.Where(member => member.Id != identity.Id).Select(member => member.Name));
            if (title.Length > 160) title = title[..(char.IsHighSurrogate(title[159]) ? 159 : 160)];
        }
        var thread = await InsertThreadAsync(conn, tx, company, people, agents, title, ct);
        var post = await AddPostAsync(conn, tx, thread, "human", identity.Id, identity.Name, message, ct);
        if (draft is Guid draftId)
            await ChatPostImages.CommitAsync(conn, tx, company, identity.Id, new(draftId, "draft"), attachmentIds, post, ct);
        await QueueTurnsAsync(conn, tx, thread, post, wake, effective, ct, wake.Where(available.Contains).ToArray());
        await ExecuteAsync(conn, tx, """
            INSERT INTO chat_post_receipts(company_id,actor,operation_id,fingerprint,thread_id,post_id,first_message)
            VALUES ($1,$2,$3,$4,$5,$6,true)
            """, [company, identity.Id, operation, fingerprint, thread, post], ct);
        return new { delivery = new { id = thread, postId = post } };
    }

    private static SortedDictionary<string, string?> ReadMentionSelections(JsonElement body)
    {
        var selections = body.Property("mentions");
        Require(selections.ValueKind is JsonValueKind.Undefined or JsonValueKind.Object, 400, "Expected mention identities.");
        return selections.ValueKind == JsonValueKind.Object
            ? new SortedDictionary<string, string?>(selections.EnumerateObject().GroupBy(item => item.Name, StringComparer.Ordinal)
                .ToDictionary(items => items.Key, items => items.Last().Value.Optional(), StringComparer.Ordinal), StringComparer.Ordinal)
            : new SortedDictionary<string, string?>(StringComparer.Ordinal);
    }

    private static Guid[] AgentIds(JsonElement body, string key) =>
        Members(body, key).Select(value => Id(value, "Agent")).Distinct().Order().ToArray();

    private static HashSet<Participant> ResolveFirstMessageMentions(Participant[] members, string message,
        IReadOnlyDictionary<string, string?> selections)
    {
        if (!message.Contains('@')) return [];
        var names = members.Select(member => member.Name).Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(name => name.Length)
            .Select(name => Regex.Escape(name) + @"(?=$|[\s.,!?:;)])");
        var pattern = @"(?<!\S)@(" + string.Join('|', names.Append(@"[\p{L}\p{N}][^\s.,!?:;)]*")) + ")";
        var resolved = new HashSet<Participant>();
        foreach (Match match in Regex.Matches(message, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
                     TimeSpan.FromMilliseconds(250)))
        {
            var name = match.Groups[1].Value;
            var candidates = members.Where(member => string.Equals(member.Name, name, StringComparison.OrdinalIgnoreCase)).ToArray();
            selections.TryGetValue(name, out var selection);
            var member = selection is null && candidates.Length == 1 ? candidates[0] :
                candidates.SingleOrDefault(candidate => candidate.Id == selection);
            Require(member is not null, 400, $"Choose an identity for @{name} or use plain text.");
            resolved.Add(member!);
        }
        return resolved;
    }

    private static async Task<Participant[]> ReadParticipantsAsync(NpgsqlConnection conn, NpgsqlTransaction tx,
        Guid company, string[] people, Guid[] agents, CancellationToken ct)
    {
        Require(people.Length + agents.Length >= 2, 400, "Choose at least one other participant.");
        var peopleIds = people.Where(person => person != "operator").Select(person => Id(person, "Person")).ToArray();
        var humanRows = await ManyAsync(conn, tx, """
            SELECT id,name FROM activity_people WHERE company_id=$1 AND revoked_at IS NULL AND id=ANY($2::uuid[]) FOR SHARE
            """, [company, peopleIds], ct);
        Require(humanRows.Count == peopleIds.Length, 400, "Choose active people from this company.");
        var agentRows = await ManyAsync(conn, tx, """
            SELECT id,name FROM agents WHERE company_id=$1 AND NOT execution_worker AND id=ANY($2::uuid[]) FOR SHARE
            """, [company, agents], ct);
        Require(agentRows.Count == agents.Length, 400, "Choose agents from this company.");
        return humanRows.Select(row => new Participant(row.GuidValue("id").ToString("D"), row.TextValue("name")!, false))
            .Concat(agentRows.Select(row => new Participant(row.GuidValue("id").ToString("D"), row.TextValue("name")!, true)))
            .Concat(people.Contains("operator") ? [new Participant("operator", "Operator", false)] : [])
            .OrderBy(member => member.Name, StringComparer.OrdinalIgnoreCase).ThenBy(member => member.Id, StringComparer.Ordinal)
            .ToArray();
    }

    private static async Task<Guid> InsertThreadAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        string[] people, Guid[] agents, string title, CancellationToken ct)
    {
        var thread = (await OneAsync(conn, tx, "INSERT INTO chat_threads(company_id,title) VALUES ($1,$2) RETURNING id",
            [company, title], ct))!.GuidValue("id");
        await ExecuteAsync(conn, tx, """
            INSERT INTO chat_members(thread_id,kind,participant)
            SELECT $1,'human',person FROM unnest($2::text[]) person
            UNION ALL SELECT $1,'agent',agent::text FROM unnest($3::uuid[]) agent
            """, [thread, people, agents], ct);
        return thread;
    }
}
