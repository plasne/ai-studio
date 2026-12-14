using System.Net;
using System.Text.Json;

internal static class ChatScenario
{
    internal static async Task RunAsync(Peer peer, bool verifyBackgroundTools = false)
    {
        var company = (await peer.CallAsync("/companies", new { name = "Group chat verification" })).Id();
        var companyPath = $"/companies/{company:D}";
        var chats = $"/chats/{company:D}";
        var checkout = await peer.MakeRepositoryAsync("chat-company");
        await peer.CallAsync(companyPath + "/context-repository", new { path = checkout });
        var participant = await peer.CallAsync(chats + "/people", new { name = "Alex" });
        var guestToken = participant.Text("token");
        var person = participant.GetProperty("person").Id();
        var outsider = (await peer.CallAsync(chats + "/people", new { name = "Outside" })).Text("token");
        Check((await peer.CallAsync("/chats/session", token: guestToken)).Id("companyId") == company,
            "Personal chat credentials are tied to the company.");

        var agents = new List<Guid>();
        foreach (var name in new[] { "Planner", "Reviewer", "Observer" })
        {
            var agent = await peer.CallAsync(companyPath + "/agents", new { name, teamIds = Array.Empty<Guid>(), roleIds = Array.Empty<Guid>() });
            agents.Add(agent.Id());
        }
        if (verifyBackgroundTools)
        {
            var templates = (await peer.CallAsync("/document-templates")).EnumerateArray().ToArray();
            Check(templates.Select(item => item.Text("kind")).ToHashSet().IsSupersetOf(["prompt", "policy", "wiki"]),
                "The published app supplies templates for prompts, policies, and context.");
            var template = templates.Single(item => item.Text("title") == "GitHub Work Delivery");
            var title = template.Text("title");
            var body = template.Text("body") + "\n\nKeep the review notes short.";
            var saved = await peer.CallAsync(companyPath + "/context", new { title, body, kind = "policy", scopeAgentId = agents[0] });
            var contextPath = companyPath + $"/context/{saved.Id():D}";
            var policy = await peer.CallAsync(contextPath + $"?agentId={agents[0]:D}");
            Check(policy.Text("body") == body && policy.Id("scopeAgentId") == agents[0] && policy.Text("revision").Length > 0,
                "A customized template is saved as a scoped policy in the company repository.");
            await peer.CallAsync(contextPath + $"?agentId={agents[1]:D}", expected: HttpStatusCode.NotFound);
        }
        var runner = await peer.CallAsync(companyPath + "/runners", new { name = "Group chat runner" });
        var runnerId = runner.Id();
        var runnerToken = runner.Text("token");
        await peer.CallAsync("/relay/heartbeat", new
        {
            profiles = new[]
            {
                new { id = "demo", harness = "demo", account = "Demo" },
                new { id = "codex-chat", harness = "codex", account = "Codex chat account" }
            },
            repositories = new[] { "product" }
        }, token: runnerToken);
        foreach (var agent in agents)
            await peer.CallAsync(companyPath + $"/agents/{agent:D}/conversation", new { runnerId, profileId = "demo" });

        var thread = (await peer.CallAsync(chats, new { title = "Release planning", people = new[] { person }, agents })).Id();
        var group = $"{chats}/{thread:D}";
        Check((await peer.CallAsync(chats, token: guestToken)).Records("threads").Single().Id() == thread,
            "Invited people see their group chat.");
        Check(!(await peer.CallAsync(chats, token: outsider)).Records("threads").Any(), "Other people see no group chat.");
        await peer.CallAsync(group, expected: HttpStatusCode.NotFound, token: outsider);
        var request = (await peer.CallAsync(group, new { body = "@Reviewer Can you review this plan?" }, token: guestToken)).Id();
        await peer.CallAsync(group + "/hide", new { lastSeen = request }, token: guestToken);
        Check(!(await peer.CallAsync(chats, token: guestToken)).Records("threads").Any(),
            "A hide is visible to a fresh list request from the same account.");
        var reviewer = await ClaimAsync();
        Check(reviewer.GetProperty("agent").Id() == agents[1] && reviewer.GetProperty("replyRequested").GetBoolean() &&
            reviewer.Records("messages").Single().Text("fromName") == "Alex", "@mentions wake the named agent with the group history.");
        Check((await ClaimAsync()).ValueKind == JsonValueKind.Null, "Other agents sleep when a post is addressed.");
        await FinishAsync(reviewer, "Here are the review notes.");
        Check((await peer.CallAsync(chats, token: guestToken)).Records("threads").Single().Id() == thread,
            "A reply from an agent restores the same chat, even when the request was already queued before hiding.");
        var readers = new HashSet<Guid>();
        for (var index = 0; index < 2; index++)
        {
            var read = await ClaimAsync();
            Check(!read.GetProperty("replyRequested").GetBoolean(), "Other agents wake to read an unaddressed reply.");
            readers.Add(read.GetProperty("agent").Id());
            await FinishAsync(read, "NO_REPLY");
        }
        Check(readers.SetEquals([agents[0], agents[2]]) &&
            (await peer.CallAsync(group, token: guestToken)).Records("posts").Count() == 2 &&
            (await ClaimAsync()).ValueKind == JsonValueKind.Null, "Read receipts stay private and do not wake anyone again.");

        var task = (await peer.CallAsync(companyPath + "/work", new { title = "Use the chat tools", agentId = agents[0] })).Id();
        await peer.CallAsync($"/work/{task:D}/run", new { runnerId, profileId = "demo" });
        var run = (await peer.CallAsync("/relay/claim", new { }, token: runnerToken)).GetProperty("run");
        var tool = $"/run-tools/{run.Id():D}";
        var leaseToken = run.Text("leaseToken");
        var directory = await peer.CallAsync(tool + "/chat_directory", new { }, token: leaseToken);
        Check(directory.Records("people").Any(item => item.Text("name") == "Alex"), "Agents can look up people to invite.");
        var reachable = await peer.CallAsync(tool + "/chat_list", new { }, token: leaseToken);
        Check(reachable.Records("threads").Single().Id() == thread, "A worker can see its parent agent's threads.");
        await peer.CallAsync(tool + "/chat_send", new { threadId = thread, body = "@Reviewer Please verify the result." }, token: leaseToken);
        var named = await ClaimAsync();
        Check(named.GetProperty("agent").Id() == agents[1], "An agent's @mention wakes the named peer.");
        await FinishAsync(named, "@Planner Verified.");
        var addressedRead = await ClaimAsync();
        Check(addressedRead.GetProperty("agent").Id() == agents[0] && !addressedRead.GetProperty("replyRequested").GetBoolean(),
            "An automated reply can direct a read without requiring a response.");
        await FinishAsync(addressedRead, "One clarification.");
        Check((await peer.CallAsync(group)).Records("posts").Last().Text("body") == "One clarification.",
            "An agent can post a reply even when a reply was not explicitly requested.");
        await FinishAsync(await ClaimAsync(), "NO_REPLY");
        await FinishAsync(await ClaimAsync(), "NO_REPLY");
        var privateThread = (await peer.CallAsync(tool + "/chat_start", new
        {
            title = "Agent-only chat", agents = new[] { agents[1] }, body = "Coordination note"
        }, token: leaseToken)).Id();
        Check((await peer.CallAsync(chats)).Records("threads").Single().Id() == thread, "The operator does not see agent-only chats.");
        await peer.CallAsync($"{chats}/{privateThread:D}", expected: HttpStatusCode.NotFound, token: guestToken);
        Check((await peer.CallAsync(tool + "/chat_read", new { threadId = privateThread }, token: leaseToken)).Records("posts").Any(),
            "An agent can read the private chat it started.");
        await FinishAsync(await ClaimAsync(), "NO_REPLY");
        await peer.CallAsync($"/relay/runs/{run.Id():D}/finish", new { leaseToken, status = "succeeded" }, token: runnerToken);
        for (var index = 0; index < 39; index++)
            await peer.CallAsync(group, new { body = $"@Operator Update {index}" }, token: guestToken);
        var latest = await peer.CallAsync(group, token: guestToken);
        Check(latest.Records("posts").Count() == 40 && latest.GetProperty("older").ValueKind == JsonValueKind.String,
            "Long conversations return a cursor for earlier history.");
        var older = await peer.CallAsync(group + "?before=" + latest.Text("older"), token: guestToken);
        Check(older.Records("posts").First().Text("body").StartsWith("@Reviewer Can you", StringComparison.Ordinal),
            "Earlier messages remain available.");
        await peer.CallAsync(companyPath + $"/agents/{agents[0]:D}/conversation", new { runnerId, profileId = "codex-chat" });
        var direct = (await peer.CallAsync(chats, new { title = "Direct conversation", agents = new[] { agents[0] } })).Id();
        await peer.CallAsync($"{chats}/{direct:D}", new { body = "Hello?" });
        var directReply = await ClaimAsync();
        Check(directReply.GetProperty("agent").Id() == agents[0] && directReply.GetProperty("replyRequested").GetBoolean() &&
            directReply.Text("profileId") == "codex-chat", "A one-to-one message requests a reply and is claimed with the selected Codex profile.");
        await FinishAsync(directReply, "Hello.");
        Check((await peer.CallAsync($"{chats}/{direct:D}")).Records("posts").Count() == 2,
            "The one-to-one reply appears in the chat.");
        await peer.CallAsync($"{chats}/{direct:D}", new { body = "@Operator Thanks." });
        var directRead = await ClaimAsync();
        Check(directRead.GetProperty("agent").Id() == agents[0], "A one-to-one message always reaches its agent.");
        await FinishAsync(directRead, "NO_REPLY");
        Check((await peer.CallAsync($"{chats}/{direct:D}")).Records("posts").Count() == 3,
            "An agent can choose to pass even when a reply was requested.");
        if (verifyBackgroundTools) await VerifyBackgroundToolsAsync();
        await VerifyPersonalHideAsync();
        Console.WriteLine("PASS: group chat membership, agent tools, wake and mention routing, and durable history.");

        async Task VerifyPersonalHideAsync()
        {
            var other = await peer.CallAsync(chats + "/people", new { name = "Sam" });
            var otherToken = other.Text("token");
            var otherPerson = other.GetProperty("person").Id();
            var target = (await peer.CallAsync(chats, new { title = "Duplicate title", people = new[] { person, otherPerson } })).Id();
            var path = $"{chats}/{target:D}";
            var duplicate = (await peer.CallAsync(chats, new { title = "Duplicate title", people = new[] { person } })).Id();
            var unrelated = (await peer.CallAsync($"{chats}/{duplicate:D}", new { body = "Different chat" })).Id();
            var first = (await peer.CallAsync(path, new { body = "Keep this history" }, token: otherToken)).Id();

            await peer.CallAsync(path + "/hide", new { lastSeen = first }, token: outsider, expected: HttpStatusCode.NotFound);
            await peer.CallAsync(path + "/hide", new { lastSeen = unrelated }, token: guestToken, expected: HttpStatusCode.BadRequest);
            Check(await ListedAsync(guestToken), "A rejected request leaves the chat visible.");

            var hidden = await peer.CallAsync(path + "/hide", new { lastSeen = first }, token: guestToken);
            Check(!hidden.GetProperty("visible").GetBoolean() && hidden.Id("hiddenThrough") == first &&
                !await ListedAsync(guestToken) && await ListedAsync(otherToken),
                "Hiding changes only the acting member's new list requests.");
            var guestList = await peer.CallAsync(chats, token: guestToken);
            var otherList = await peer.CallAsync(chats, token: otherToken);
            Check(guestList.Records("threads").Any(item => item.Id() == duplicate) &&
                guestList.GetProperty("hiddenThrough").Id(target.ToString()) == first &&
                !otherList.GetProperty("hiddenThrough").TryGetProperty(target.ToString(), out _),
                "Visibility and cursor invalidation are scoped to the target chat and authenticated account.");
            Check((await peer.CallAsync(path, token: otherToken)).Records("posts").Single().Id() == first,
                "The other participant retains the same shared history.");
            await peer.CallAsync(path, new { body = "An existing session is still allowed to send" }, token: guestToken);
            Check(!await ListedAsync(guestToken), "A post from the acting account does not restore its list entry.");

            var restore = (await peer.CallAsync(path, new { body = "New activity from another member" }, token: otherToken)).Id();
            var retry = await peer.CallAsync(path + "/hide", new { lastSeen = first }, token: guestToken);
            Check(retry.GetProperty("visible").GetBoolean() && await ListedAsync(guestToken) &&
                (await peer.CallAsync(path, token: guestToken)).Records("posts").Select(post => post.Id()).Contains(first),
                "A newer post restores the same chat with its history, including on retry with the captured cursor.");
            var newer = (await peer.CallAsync(path, new { body = "Posted while confirmation was open" }, token: otherToken)).Id();
            var racedHide = await peer.CallAsync(path + "/hide", new { lastSeen = restore }, token: guestToken);
            var racedList = await peer.CallAsync(chats, token: guestToken);
            Check(racedHide.GetProperty("visible").GetBoolean() && racedHide.Id("hiddenThrough") == first &&
                racedList.GetProperty("hiddenThrough").Id(target.ToString()) == first,
                "A newer post defeats an attempted hide without advancing the previous draft invalidation cursor.");

            await peer.CallAsync(path + "/hide", new { lastSeen = newer }, token: guestToken);
            var stale = await peer.CallAsync(path + "/hide", new { lastSeen = first }, token: guestToken);
            Check(!stale.GetProperty("visible").GetBoolean() && stale.Id("hiddenThrough") == newer,
                "An older retry cannot move a newer hide cursor backwards.");

            var empty = (await peer.CallAsync(chats, new { title = "Empty chat", people = new[] { person } })).Id();
            var emptyHide = await peer.CallAsync($"{chats}/{empty:D}/hide", new { lastSeen = (Guid?)null }, token: guestToken);
            Check(!emptyHide.GetProperty("visible").GetBoolean(), "A chat with no posts can be hidden.");
            await peer.CallAsync($"{chats}/{empty:D}", new { body = "First activity" });
            var raced = await peer.CallAsync($"{chats}/{empty:D}/hide", new { lastSeen = (Guid?)null }, token: guestToken);
            Check(raced.GetProperty("visible").GetBoolean(), "A first post from another member wins against an empty cursor.");
            Console.WriteLine("PASS: personal hide membership, isolation, durable list state, restoration, and retries.");

            async Task<bool> ListedAsync(string token) =>
                (await peer.CallAsync(chats, token: token)).Records("threads").Any(item => item.Id() == target);
        }

        async Task VerifyBackgroundToolsAsync()
        {
            var organization = companyPath + "/organization";
            var engineering = (await peer.CallAsync(organization + "/departments", new { name = "Engineering" })).Id();
            var team = (await peer.CallAsync(organization + "/teams", new { name = "Product", departmentId = engineering })).Id();
            var coordinator = (await peer.CallAsync(organization + "/roles", new { name = "Product Owner", departmentId = engineering })).Id();
            var engineer = (await peer.CallAsync(organization + "/roles", new { name = "Software Engineer", departmentId = engineering })).Id();
            var otherDepartment = (await peer.CallAsync(organization + "/departments", new { name = "Other department" })).Id();
            var unrelated = (await peer.CallAsync(organization + "/roles", new { name = "Other role", departmentId = otherDepartment })).Id();
            await peer.CallAsync(organization + $"/agents/{agents[0]:D}",
                new { teamIds = new[] { team }, roleIds = new[] { coordinator } }, method: HttpMethod.Patch);
            await peer.CallAsync(companyPath + "/context", new
            {
                title = "Engineer working style", kind = "prompt", body = "Validate through the normal user path.", scopeRoleId = engineer
            });
            await peer.CallAsync(companyPath + "/context", new
            {
                title = "Owner working style", kind = "prompt", body = "Coordinate delivery decisions.", scopeRoleId = coordinator
            });
            await peer.CallAsync(companyPath + "/context", new
            {
                title = "Product team policy", kind = "policy", body = "Record implementation evidence.", scopeTeamId = team
            });
            var checkout = await peer.MakeRepositoryAsync("product-checkout", "git@github.com:example/product.git", commit: false);
            var repositoryPath = companyPath + "/work-repositories";
            var linked = await peer.CallAsync(repositoryPath, new { path = checkout });
            Check(linked.Text("alias") == "product" &&
                (await peer.CallAsync(companyPath)).Records("issueRepositories")
                    .Any(repository => repository.Text("alias") == "product" && repository.Text("trackerRepository") == "example/product"),
                "Linking an uncommitted repository by folder alone infers the alias and GitHub origin.");
            await peer.CallAsync(repositoryPath, new { path = checkout }, expected: HttpStatusCode.Conflict);
            await peer.CallAsync(repositoryPath, new { alias = "product", path = checkout });
            var directPath = $"{chats}/{direct:D}";
            await peer.CallAsync(directPath, new { body = "How much work is available?" });
            var lookup = await ClaimAsync();
            var query = new { mode = "count" };
            var pending = await CallToolAsync(lookup, "issues", query);
            Check(pending.Text("status") == "pending" && pending.Id() == (await CallToolAsync(lookup, "issues", query)).Id(),
                "A repeating tool call does not queue duplicate work.");
            await FinishAsync(lookup, "I’m checking.");
            await CallToolAsync(lookup, "issues", query, HttpStatusCode.Conflict);
            await peer.CallAsync(directPath, new { body = "What else can you do while you check?" });
            var newer = await ClaimAsync();
            Check(newer.Records("messages").Last().Text("body").Contains("while you check"),
                "A newer message can be claimed before the GitHub request finishes.");
            await Task.Delay(3500);
            Check((await ClaimAsync()).ValueKind == JsonValueKind.Null, "Completion waits for the active chat turn to finish.");
            await FinishAsync(newer, "I can still talk.");
            var resumed = await WaitForChatAsync();
            var result = resumed.GetProperty("toolResult");
            Check(result.Id() == pending.Id() && result.GetProperty("result").GetProperty("count").GetInt32() == 246 &&
                resumed.Text("originalRequest").Contains("How much work is available") &&
                resumed.Records("messages").Any(message => message.Text("body") == "I can still talk."),
                "Completion rehydrates the same agent with the original request, exact count, and newer history.");
            await FinishAsync(resumed, "246 open issues.");
            Check((await peer.CallAsync(directPath)).Records("posts").Last().Text("body") == "246 open issues.",
                "The result is posted back to the originating chat.");

            var newIssue = new { repository = "product", title = "Redesign the chat", body = "Include a compact layout.", labels = new[] { "design" } };
            await peer.CallAsync(group, new { body = "@Reviewer Create a GitHub issue." }, token: guestToken);
            var guestRequest = await ClaimAsync();
            await CallToolAsync(guestRequest, "issue_create", newIssue, HttpStatusCode.Forbidden);
            await FinishAsync(guestRequest, "NO_REPLY");

            await peer.CallAsync(directPath, new { body = "File an issue to redesign the chat." });
            var create = await ClaimAsync();
            await CallToolAsync(create, "issue_create", new { repository = "product" }, HttpStatusCode.BadRequest);
            var creating = await CallToolAsync(create, "issue_create", newIssue);
            Check(creating.Text("status") == "pending" && creating.Id() == (await CallToolAsync(create, "issue_create", newIssue)).Id(),
                "Authorized issue creation queues once for the same request and arguments.");
            await FinishAsync(create, "I’m filing it.");
            var created = await WaitForChatAsync();
            var createdIssue = created.GetProperty("toolResult").GetProperty("result");
            Check(createdIssue.GetProperty("number").GetInt32() == 43 && createdIssue.Text("url").EndsWith("/43") &&
                createdIssue.Text("state") == "open" && createdIssue.GetProperty("unappliedFields").GetArrayLength() == 0,
                "GitHub issue creation returns the new issue number, URL, and applied fields to the chat.");
            Check(!(await peer.CallAsync(companyPath)).Records("work").Any(item =>
                item.TryGetProperty("trackerUrl", out var url) && url.ValueKind == JsonValueKind.String && url.GetString()!.EndsWith("/43")),
                "Filing an issue does not create an AI Studio run record.");
            await FinishAsync(created, "I opened issue #43.");

            await peer.CallAsync(directPath, new { body = "Start a worker on issue 42." });
            var source = await ClaimAsync();
            var choices = (await CallToolAsync(source, "worker_roles", new { })).Records("roles").ToArray();
            Check(choices.Any(item => item.Id("roleId") == engineer && item.Id("teamId") == team) &&
                choices.All(item => item.Id("roleId") != unrelated), "Worker role discovery stays within the parent's team scope.");
            Check((await CallToolAsync(source, "chat_directory", new { })).Records("agents").Any(item => item.Id() == agents[1]),
                "The parent can discover standing agents for consultation.");
            await CallToolAsync(source, "start_subagent", new
            {
                title = "Implement change", objective = "Use the smallest implementation.",
                context = "The operator chose the blue theme. Validate against the golden screenshot.",
                repository = "product", number = 42, roleId = engineer, teamId = team
            });
            await FinishAsync(source, "I’m queuing it.");
            var confirmation = await WaitForChatAsync();
            var started = confirmation.GetProperty("toolResult").GetProperty("result");
            var job = started.Id("runId");
            var execution = (await peer.CallAsync("/relay/claim", new { lane = "work" }, token: runnerToken)).GetProperty("run");
            Check(execution.Id() == job && execution.Text("parentBrief").Contains("blue theme") &&
                execution.GetProperty("agent").GetProperty("executionWorker").GetBoolean() &&
                execution.GetProperty("work").Text("trackerUrl").EndsWith("/42") &&
                execution.GetProperty("agent").Id("roleId") == engineer &&
                execution.Text("instructions").Contains("Engineer working style") &&
                execution.Text("instructions").Contains("Product team policy") &&
                !execution.Text("instructions").Contains("Owner working style"),
                "The issue-linked execution child receives its selected role prompt and brief.");
            await FinishAsync(confirmation, "Your subagent is queued.");

            await peer.CallAsync(directPath, new { body = "Close issue 42." });
            var whileWorking = (await peer.CallAsync("/relay/claim", new { lane = "chat" }, token: runnerToken)).GetProperty("conversation");
            await CallToolAsync(whileWorking, "issue_update", new { repository = "product", number = 42, state = "closed" });
            await FinishAsync(whileWorking, "I’ll check whether it can be closed.");
            var blocked = await WaitForChatAsync();
            Check(blocked.GetProperty("toolResult").Text("error").Contains("approved"), "Closing an issue waits for tracked work approval.");
            await FinishAsync(blocked, "Approval is still pending.");
            await peer.CallAsync($"/relay/runs/{job:D}/finish", new { leaseToken = execution.Text("leaseToken"), status = "failed" }, token: runnerToken);
            await peer.CallAsync($"/work/{started.Id("workId"):D}/run", new { runnerId, profileId = "codex-chat" });
            var retry = (await peer.CallAsync("/relay/claim", new { lane = "work" }, token: runnerToken)).GetProperty("run");
            Check(retry.GetProperty("agent").Id() == execution.GetProperty("agent").Id() &&
                retry.GetProperty("agent").Id("roleId") == engineer && retry.Text("parentBrief") == execution.Text("parentBrief"),
                "Retry keeps the selected role, worker identity, and brief.");
            await peer.CallAsync($"/relay/runs/{retry.Id():D}/finish", new { leaseToken = retry.Text("leaseToken"), status = "succeeded" }, token: runnerToken);
            await peer.CallAsync($"/work/{started.Id("workId"):D}/review", new { decision = "approve" });

            await peer.CallAsync(directPath, new { body = "Now close the approved issue." });
            var close = await ClaimAsync();
            await CallToolAsync(close, "issue_update", new { repository = "product", number = 42, state = "closed" });
            await FinishAsync(close, "I’m closing it.");
            var closed = await WaitForChatAsync();
            Check(closed.GetProperty("toolResult").GetProperty("result").Text("state") == "closed",
                "The authorized issue update runs in the background and returns its verified state.");
            await FinishAsync(closed, "The issue is closed.");

            await peer.CallAsync(directPath, new { body = "Ask Reviewer for design input." });
            var consultation = await ClaimAsync();
            await CallToolAsync(consultation, "chat_start", new
            {
                title = "Design consultation", agents = new[] { agents[1] }, askAgents = new[] { agents[1] },
                body = "Please review the design."
            });
            await FinishAsync(consultation, "I asked for a design review.");
            var design = await ClaimAsync();
            Check(design.GetProperty("agent").Id() == agents[1] && design.Text("threadTitle") == "Design consultation",
                "The parent can consult a standing agent through chat tools.");
            await FinishAsync(design, "Use the existing layout.");
            var response = await ClaimAsync();
            Check(response.GetProperty("agent").Id() == agents[0] && response.Records("messages").Last().Text("body") == "Use the existing layout.",
                "The standing agent's response wakes the parent.");
            await FinishAsync(response, "NO_REPLY");
            Console.WriteLine("PASS: durable issue operations, chat rehydration, role-specific workers, and standing-agent consultation.");
        }

        async Task<JsonElement> WaitForChatAsync()
        {
            for (var attempt = 0; attempt < 80; attempt++)
            {
                var next = (await peer.CallAsync("/relay/claim", new { lane = "chat" }, token: runnerToken)).GetProperty("conversation");
                if (next.ValueKind != JsonValueKind.Null) return next;
                await Task.Delay(100);
            }
            throw new InvalidOperationException("No background result reached the chat.");
        }

        Task<JsonElement> CallToolAsync(JsonElement turn, string tool, object payload, HttpStatusCode expected = HttpStatusCode.OK) =>
            peer.CallAsync($"/run-tools/conversation/{turn.Id():D}/{tool}", payload, token: turn.Text("leaseToken"), expected: expected);

        async Task<JsonElement> ClaimAsync() => (await peer.CallAsync("/relay/claim", new { }, token: runnerToken))
            .GetProperty("conversation");

        Task<JsonElement> FinishAsync(JsonElement turn, string result) =>
            peer.CallAsync($"/relay/conversations/{turn.Id():D}/finish",
                new { leaseToken = turn.Text("leaseToken"), status = "succeeded", result }, token: runnerToken);
    }

    private static void Check(bool condition, string expectation)
    {
        if (!condition) throw new InvalidOperationException(expectation);
    }
}
