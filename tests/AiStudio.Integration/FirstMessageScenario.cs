using System.Net;
using System.Text.Json;

internal static class FirstMessageScenario
{
    internal static async Task RunAsync(Peer peer)
    {
        var company = (await peer.CallAsync("/companies", new { name = "First message verification" })).Id();
        var companyPath = $"/companies/{company:D}";
        await peer.CallAsync(companyPath + "/context-repository", new { path = await peer.MakeRepositoryAsync("first-chat-company") });
        var chats = $"/chats/{company:D}";
        var endpoint = chats + "/first-message";
        var jo = await peer.CallAsync(chats + "/people", new { name = "Jo" });
        var joId = jo.GetProperty("person").Id();
        var joToken = jo.Text("token");
        var other = (await peer.CallAsync(chats + "/people", new { name = "Other" })).Text("token");
        var chosen = await AgentAsync("Editor");
        var duplicate = await AgentAsync("Editor");
        var scout = await AgentAsync("Scout");
        var live = await RunnerAsync("Available runner", chosen, duplicate, scout);

        var operationId = Guid.NewGuid();
        var group = new { operationId, people = new[] { joId }, agents = new[] { chosen, duplicate },
            body = "@Editor Please review this.", askAgents = new[] { chosen },
            mentions = new Dictionary<string, Guid> { ["Editor"] = chosen } };
        await peer.CallAsync(endpoint, new { operationId, group.people, group.agents, group.body, group.askAgents },
            expected: HttpStatusCode.BadRequest);
        Check(!(await peer.CallAsync(chats)).Records("threads").Any(), "An ambiguous mention leaves the chat list empty.");
        Check((await peer.CallAsync(endpoint + $"?operationId={operationId:D}")).GetProperty("delivery").ValueKind == JsonValueKind.Null,
            "Rejected sends have no committed delivery.");
        var results = await Task.WhenAll(peer.CallAsync(endpoint, group), peer.CallAsync(endpoint, group));
        var delivery = results[0].GetProperty("delivery");
        var thread = delivery.Id();
        var post = delivery.Id("postId");
        Check(results[1].GetProperty("delivery").Id() == thread &&
            results[1].GetProperty("delivery").Id("postId") == post &&
            (await peer.CallAsync(endpoint + $"?operationId={operationId:D}")).GetProperty("delivery").Id("postId") == post,
            "Concurrent sends and acknowledgment lookup return the original thread and post.");
        Check((await peer.CallAsync(endpoint + $"?operationId={operationId:D}", token: other)).GetProperty("delivery").ValueKind == JsonValueKind.Null,
            "Delivery receipts are actor scoped.");
        await peer.CallAsync(endpoint, new { operationId, group.people, group.agents, body = "Changed" }, expected: HttpStatusCode.Conflict);
        var detail = await peer.CallAsync($"{chats}/{thread:D}", token: joToken);
        Check(detail.GetProperty("chat").Text("title") == "Editor, Editor, Jo" &&
            detail.Records("members").Count() == 4 && detail.Records("posts").Single().Id() == post,
            "The fallback title, all members and one canonical first post are visible to the invited guest.");
        await peer.CallAsync($"{chats}/{thread:D}", token: other, expected: HttpStatusCode.NotFound);
        await VerifyTurnAsync(live, chosen, requested: true);
        Check((await ClaimAsync(live)).ValueKind == JsonValueKind.Null, "The duplicate agent receives no turn and the chosen agent receives one.");

        var groupDefault = await peer.CallAsync(endpoint, new { operationId = Guid.NewGuid(),
            title = "Read-only group", people = new[] { joId }, agents = new[] { scout }, body = "For your information." });
        await VerifyTurnAsync(live, scout, requested: false);
        Check(groupDefault.GetProperty("delivery").Id() != thread, "A group first message with no asks creates its own chat.");

        var away = await AgentAsync("Away");
        var removed = await RunnerAsync("Removed runner", away);
        await peer.CallAsync($"/runners/{removed.Id:D}", method: HttpMethod.Delete);
        var beforeReview = (await peer.CallAsync(chats)).Records("threads").Count();
        var groupReview = new[] { away, scout };
        await VerifyReviewAsync(groupReview, "Explicit", groupReview, new Dictionary<string, Guid>());
        await VerifyReviewAsync(groupReview, "@Away Mention", [scout], new Dictionary<string, Guid> { ["Away"] = away });
        await VerifyReviewAsync([away], "Direct", [], new Dictionary<string, Guid>());
        Check((await peer.CallAsync(chats)).Records("threads").Count() == beforeReview + 3,
            "Only explicit confirmations created chats.");
        Check((await ClaimAsync(live)).ValueKind == JsonValueKind.Null, "Each confirmed message enqueued the expected turns once.");

        var guest = (await peer.CallAsync(endpoint, new { operationId = Guid.NewGuid(), agents = new[] { scout },
            body = "Guest direct first message" }, token: joToken)).GetProperty("delivery");
        detail = await peer.CallAsync($"{chats}/{guest.Id():D}", token: joToken);
        Check(detail.Records("posts").Single().Text("authorName") == "Jo", "A guest first send is attributed to the guest.");
        await peer.CallAsync($"{chats}/{guest.Id():D}", expected: HttpStatusCode.NotFound);
        await VerifyTurnAsync(live, scout, requested: true);
        Console.WriteLine("PASS: atomic first sends, scoped receipts, concurrent replay, mention identity, reply availability and guest routing.");

        async Task VerifyReviewAsync(Guid[] agents, string body, Guid[] askAgents, Dictionary<string, Guid> mentions)
        {
            var count = (await peer.CallAsync(chats)).Records("threads").Count();
            var interrupted = await peer.CallAsync(endpoint, new { operationId = Guid.NewGuid(), agents, body, askAgents, mentions });
            var review = interrupted.GetProperty("replyReview");
            Check(review.Records("unavailable").Single().GetGuid() == away &&
                review.Records("available").Count() == (agents.Length == 2 ? 1 : 0) &&
                (await peer.CallAsync(chats)).Records("threads").Count() == count &&
                (await ClaimAsync(live)).ValueKind == JsonValueKind.Null,
                "A newly unavailable request stops creation and turn dispatch before confirmation.");
            var confirmed = (await peer.CallAsync(endpoint, new { operationId = Guid.NewGuid(), agents, body, askAgents, mentions,
                confirmedUnavailable = new[] { away } })).GetProperty("delivery");
            var created = await peer.CallAsync($"{chats}/{confirmed.Id():D}");
            Check(created.Records("members").Any(member => member.Text("id") == away.ToString("D")) &&
                created.Records("posts").Single().Id() == confirmed.Id("postId"), "Confirmation retains the unavailable agent in the audience.");
            if (agents.Length == 2) await VerifyTurnAsync(live, scout, requested: true);
        }

        async Task<Guid> AgentAsync(string name) =>
            (await peer.CallAsync(companyPath + "/agents", new { name, teamIds = Array.Empty<Guid>(), roleIds = Array.Empty<Guid>() })).Id();

        async Task<(Guid Id, string Token)> RunnerAsync(string name, params Guid[] agents)
        {
            var runner = await peer.CallAsync(companyPath + "/runners", new { name });
            var id = runner.Id();
            var token = runner.Text("token");
            await peer.CallAsync("/relay/heartbeat", new { profiles = new[] { new { id = "demo", harness = "demo", account = "Demo" } }, repositories = Array.Empty<string>() },
                token: token);
            foreach (var agent in agents)
                await peer.CallAsync(companyPath + $"/agents/{agent:D}/conversation", new { runnerId = id, profileId = "demo" });
            return (id, token);
        }

        async Task<JsonElement> ClaimAsync((Guid Id, string Token) runner) =>
            (await peer.CallAsync("/relay/claim", new { }, token: runner.Token)).GetProperty("conversation");

        async Task VerifyTurnAsync((Guid Id, string Token) runner, Guid agent, bool requested)
        {
            var turn = await ClaimAsync(runner);
            Check(turn.ValueKind != JsonValueKind.Null && turn.GetProperty("agent").Id() == agent &&
                turn.GetProperty("replyRequested").GetBoolean() == requested, "The first message reaches the intended agent with the expected reply policy.");
            await peer.CallAsync($"/relay/conversations/{turn.Id():D}/finish", new { leaseToken = turn.Text("leaseToken"),
                status = "succeeded", result = "NO_REPLY" }, token: runner.Token);
        }
    }

    private static void Check(bool condition, string expectation)
    {
        if (!condition) throw new InvalidOperationException(expectation);
    }
}
