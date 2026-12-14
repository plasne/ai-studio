using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Npgsql;

var projectRoot = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
var configuration = Directory.GetParent(AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar))!.Name;
var activitiesOnly = args.Contains("--activities-only", StringComparer.Ordinal);
var chatsOnly = args.Contains("--chats-only", StringComparer.Ordinal);
var selectedAssembly = args.SingleOrDefault(arg => arg is not ("--activities-only" or "--chats-only"));
var appAssembly = selectedAssembly is not null
    ? Path.GetFullPath(selectedAssembly)
    : Path.Combine(projectRoot, "Studio", "bin", configuration, "net10.0", "ai-studio.dll");
var database = TestDatabase(projectRoot);
var adminToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var clusterToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(12) };
await using var first = await Peer.CreateAsync(appAssembly, database, http, adminToken, clusterToken);
await using var second = await Peer.CreateAsync(appAssembly, database, http, adminToken, clusterToken, first.Origin);

if (chatsOnly) await first.ConfigureChatTrackerAsync();
await first.StartAsync(testProviderPath: chatsOnly ? first.TestProviderPath : null);
if (chatsOnly)
{
    await FirstMessageScenario.RunAsync(first);
    await ChatImageDeliveryScenario.RunAsync(first);
    await ChatScenario.RunAsync(first, verifyBackgroundTools: true);
    if (Environment.GetEnvironmentVariable("STUDIO_TEST_IMAGE_BROWSER") == "1")
    {
        var browser = new ProcessStartInfo("node", [Path.Combine(projectRoot, "tests", "chat-images.cjs")])
            { UseShellExecute = false, WorkingDirectory = projectRoot };
        browser.Environment["STUDIO_ORIGIN"] = first.Origin;
        browser.Environment["STUDIO_TEST_TOKEN"] = adminToken;
        browser.Environment["STUDIO_TEST_ASSEMBLY"] = appAssembly;
        using var process = Process.Start(browser) ?? throw new InvalidOperationException("Could not launch image browser test.");
        await process.WaitForExitAsync();
        Check(process.ExitCode == 0, "Chat image browser verification failed.");
    }

    return;
}
if (activitiesOnly)
{
    await second.StartAsync();
    await ActivitiesScenario.RunAsync(first, second);
    return;
}

var initialMaster = await first.CallAsync("/sync");
Check(initialMaster.Text("role") == "master", "First node starts as master.");
await FirstMessageScenario.RunAsync(first);
await ChatScenario.RunAsync(first);
var companyId = (await first.CallAsync("/companies", new { name = "Sync verification" })).Id();
var companyPath = $"/companies/{companyId}";
if (Environment.GetEnvironmentVariable("AI_STUDIO_TEST_ISSUE") is { Length: > 0 } testIssue)
{
    var trackerCompany = (await first.CallAsync("/companies", new { name = "Work tracker verification" })).Id();
    var companyRepo = await first.MakeRepositoryAsync("tracker-company");
    var trackerCompanyPath = $"/companies/{trackerCompany}";
    await RunGitAsync(companyRepo, "remote", "add", "origin", "git@github.com:cli/cli.git");
    var contextCheckout = await first.CallAsync(trackerCompanyPath + "/context-repository", new { path = companyRepo });
    var contextAlias = contextCheckout.Text("alias");
    var issueUri = new Uri(testIssue);
    var segments = issueUri.AbsolutePath.Trim('/').Split('/');
    var trackerRepository = string.Join('/', segments.Take(2));
    await first.CallAsync(trackerCompanyPath + "/work-repositories", new { alias = "product", trackerRepository });
    var issueRepositories = (await first.CallAsync(trackerCompanyPath)).Records("issueRepositories").ToArray();
    Check(issueRepositories.Any(repo => repo.Text("alias") == contextAlias && repo.Text("trackerRepository") == "cli/cli"),
        "The already-linked company checkout is an issue source through its GitHub origin.");
    var trackerPath = trackerCompanyPath + "/tracked-issues/product";
    var browserPath = trackerCompanyPath + "/issue-browser";
    var labelSources = (await first.CallAsync(trackerCompanyPath + "/issue-labels")).EnumerateArray().ToArray();
    Check(labelSources.Any(source => source.Text("repository") == "product" && source.Records("labels").Any()) &&
        labelSources.Any(source => source.Text("repository") == contextAlias && source.Records("labels").Any()) &&
        labelSources.All(source => source.GetProperty("error").ValueKind == JsonValueKind.Null),
        "The label catalog reads labels from each connected repository.");
    var merged = await first.CallAsync(browserPath, new { status = "open" });
    Check(!merged.Records("errors").Any() && merged.GetProperty("next").TryGetProperty(contextAlias, out _) &&
        merged.GetProperty("next").TryGetProperty("product", out _), "The issue browser merges all connected repositories.");
    var page = await first.CallAsync(browserPath, new { repository = "product" });
    Check(page.Records("issues").Any() && page.Records("issues").All(item => item.GetProperty("issue").Text("state") == "open"),
        "The repository browser defaults to open issues.");
    var issue = page.Records("issues").Select(item => item.GetProperty("issue")).Single(item => item.Text("url") == testIssue);
    var issueIds = new HashSet<string>();
    for (var pageIndex = 0; pageIndex < 5; pageIndex++)
    {
        if (pageIndex > 0) page = await first.CallAsync(browserPath, new
        {
            repository = "product", status = "open", cursor = page.GetProperty("next")
        });
        Check(page.Records("issues").All(item => item.Text("repository") == "product" &&
            issueIds.Add(item.GetProperty("issue").Text("id"))), "Repository pages advance without duplicating issues.");
    }
    Check(issueIds.Count > 100, "Issue pagination reaches beyond the previous 100-issue limit.");
    var closed = await first.CallAsync(browserPath, new { repository = "product", status = "closed" });
    Check(closed.Records("issues").Any() && closed.Records("issues").All(item => item.GetProperty("issue").Text("state") == "closed"),
        "The GitHub state filter returns closed issues.");
    var missingLabel = await first.CallAsync(browserPath, new { repository = "product", labels = new[] { "ai-studio-nonexistent-filter-test" } });
    Check(!missingLabel.Records("errors").Any() && !missingLabel.Records("issues").Any(), "The label filter runs against GitHub.");
    Check(!(await first.CallAsync(trackerCompanyPath)).Records("work").Any(),
        "Browsing the connected repository creates no execution records.");
    var issueSelection = new { number = issue.GetProperty("number").GetInt32() };
    var linkedIssue = await first.CallAsync(trackerPath, issueSelection);
    var relinkedIssue = await first.CallAsync(trackerPath, issueSelection);
    var refreshedIssue = await first.CallAsync($"/work/{linkedIssue.Id()}/refresh-issue", new { });
    Check(linkedIssue.Text("tracker") == "github" && linkedIssue.Text("trackerUrl") == testIssue &&
        linkedIssue.Text("repository") == "product" && linkedIssue.Id() == relinkedIssue.Id() &&
        refreshedIssue.Id() == linkedIssue.Id(), "Selecting and refreshing a repository issue preserve one execution record.");
    await first.CallAsync($"/work/{linkedIssue.Id()}", new { title = "Local edit" }, expected: HttpStatusCode.Conflict,
        method: HttpMethod.Patch);
    var removeProduct = trackerCompanyPath + "/organization/repositories/product";
    await first.CallAsync(removeProduct, method: HttpMethod.Delete);
    var detached = (await first.CallAsync($"/work/{linkedIssue.Id()}")).GetProperty("work");
    Check(detached.GetProperty("repository").ValueKind == JsonValueKind.Null && detached.Text("trackerUrl") == testIssue,
        "A prepared issue with no runs does not block repository removal and keeps its GitHub reference.");
    await first.CallAsync(trackerCompanyPath + "/work-repositories", new { alias = "product", trackerRepository });
    var preparedAgain = await first.CallAsync(trackerPath, issueSelection);
    Check(preparedAgain.Id() == linkedIssue.Id() && preparedAgain.Text("repository") == "product",
        "Preparing the same issue after reconnecting reuses its execution record.");
    var testRunner = await first.CallAsync(trackerCompanyPath + "/runners", new { name = "Tracker test runner" });
    await first.CallAsync("/relay/heartbeat", new
    {
        profiles = new[] { new { id = "demo", harness = "demo", account = "Demo" } },
        repositories = new[] { "product" }
    }, token: testRunner.Text("token"));
    await first.CallAsync($"/work/{linkedIssue.Id()}/run", new { runnerId = testRunner.Id(), profileId = "demo" });
    await first.CallAsync(removeProduct, expected: HttpStatusCode.Conflict, method: HttpMethod.Delete);
    await first.CallAsync($"/work/{linkedIssue.Id()}/cancel", new { });
    var inferredCheckout = await first.MakeRepositoryAsync("tracker-inferred");
    await RunGitAsync(inferredCheckout, "remote", "add", "origin", $"https://github.com/{trackerRepository}.git");
    await first.CallAsync(trackerCompanyPath + "/work-repositories", new { alias = "inferred", path = inferredCheckout });
    Check((await first.CallAsync(trackerCompanyPath)).Records("issueRepositories")
        .Any(repo => repo.Text("alias") == "inferred" && repo.Text("trackerRepository") == trackerRepository),
        "Registering a work checkout detects its GitHub origin.");
    Console.WriteLine("PASS: GitHub repository connection, issue browsing, deduplicated execution, and tracker-owned fields.");
}
await first.CallAsync(companyPath + "/agents", new { name = "Lead", role = "Lead" }, expected: HttpStatusCode.Conflict);
var roleId = await first.SeedLegacyAgentAsync(companyId, "Lead", "Lead");
var engineerId = await first.SeedLegacyAgentAsync(companyId, "Engineer", "Implementer", roleId);
var neighborId = await first.SeedLegacyAgentAsync(companyId, "Neighbor", "Independent");
var baseline = await first.CallAsync(companyPath + "/work", new { title = "Initially replicated", agentId = engineerId });

await first.CallAsync(companyPath + "/context", new { kind = "wiki", title = "New entry", body = "Requires a checkout." },
    expected: HttpStatusCode.Conflict);
var companyContext = await first.SeedLegacyContextAsync(companyId, "wiki", "Company handbook", "Replication is verified before shipping.");
var inheritedContext = await first.SeedLegacyContextAsync(companyId, "policy", "Shipping policy", "Only approved builds ship.", agent: roleId);
var hiddenContext = await first.SeedLegacyContextAsync(companyId, "memory", "Independent project", "Only the independent agent may see this.", agent: neighborId);

var firstRunner = await EventuallyAsync("The master's built-in runner never registered.", async () =>
    (await first.CallAsync(companyPath)).Records("runners").FirstOrDefault(OnlineBuiltIn));
var conversationPath = companyPath + $"/agents/{roleId}/conversation";
await first.CallAsync(conversationPath, new { runnerId = firstRunner.Id(), profileId = "demo" });
await VerifyConversationAsync(first, companyPath, roleId, "Can we discuss the release?", expectedWorkCount: 1);

await second.StartAsync();
var initialFollower = await EventuallyAsync("The second node never received its first snapshot.", async () =>
{
    var state = await second.CallAsync("/sync");
    return state.GetProperty("lastSyncedAt").ValueKind == JsonValueKind.String ? state : default;
});
Check(initialFollower.Text("role") == "follower" && initialFollower.Id("masterId") == initialMaster.Id("nodeId"),
    "The follower follows the right node.");
Check(initialFollower.Id("nodeId") != initialMaster.Id("nodeId"), "Each installation has its own node identity.");
Check((await second.CallAsync(companyPath)).Records("work").Any(item => item.Id() == baseline.Id()),
    "The first snapshot contains prior work.");
var contextOnFollower = await second.CallAsync(companyPath + $"/context?agentId={engineerId}");
Check(contextOnFollower.EnumerateArray().Select(record => record.Id()).ToHashSet()
    .SetEquals([companyContext, inheritedContext]), "Company and inherited context replicate. An unrelated agent's context stays hidden.");

var followerRunner = await EventuallyAsync("The follower's built-in runner never registered.", async () =>
    (await first.CallAsync(companyPath)).Records("runners").FirstOrDefault(runner => OnlineBuiltIn(runner) && runner.Id() != firstRunner.Id()));
var remoteWork = (await first.CallAsync(companyPath + "/work", new { title = "Executed on follower", agentId = engineerId })).Id();
await first.CallAsync($"/work/{remoteWork}/run", new { runnerId = followerRunner.Id(), profileId = "demo" });
await EventuallyAsync("The follower's built-in runner did not finish the assignment.", async () =>
{
    var detail = await first.CallAsync($"/work/{remoteWork}");
    if (detail.GetProperty("work").Text("status") == "blocked")
        throw new InvalidOperationException($"Follower run blocked. {detail.GetRawText()}");
    return detail.GetProperty("work").Text("status") == "review" ? detail : default;
});

await first.StopAsync();
var draft = await second.CallAsync(companyPath + "/work", new { title = "Drafted offline", agentId = engineerId });
var message = await second.CallAsync(companyPath + "/messages", new { toType = "agent", toId = engineerId, body = "Written offline." });
Check(draft.Text("syncStatus") == "pending" && message.Text("syncStatus") == "pending", "Offline changes enter the outbox.");
var offlineSummary = await second.CallAsync(companyPath);
Check(offlineSummary.Records("work").Any(row => row.Id() == draft.Id()) &&
    offlineSummary.Records("messages").Any(row => row.Id() == message.Id()), "Local reads include offline drafts and messages.");
Check((await second.CallAsync($"/work/{draft.Id()}")).GetProperty("work").Text("syncStatus") == "pending",
    "Offline work can be opened by its permanent ID.");
await second.StopAsync();
await second.StartAsync();
Check((await second.CallAsync("/sync")).GetProperty("pending").GetInt32() == 2, "The outbox survives follower restart.");

await first.StartAsync();
await EventuallyAsync("The offline changes did not reach the master.", async () =>
{
    var summary = await first.CallAsync(companyPath);
    return summary.Records("work").Count(row => row.Id() == draft.Id()) == 1
        && summary.Records("messages").Count(row => row.Id() == message.Id()) == 1 ? summary : default;
});
await EventuallyAsync("The follower did not acknowledge replay.", async () =>
{
    var state = await second.CallAsync("/sync");
    return state.GetProperty("pending").GetInt32() == 0 ? state : default;
});

var receiptId = Guid.NewGuid();
var duplicate = new { operations = new[] { new
{
    id = receiptId, method = "POST", path = "/api" + companyPath + "/messages",
    body = new { toType = "agent", toId = engineerId, body = "Repeated delivery must apply once." },
} } };
await first.CallAsync("/cluster/operations", duplicate, expected: HttpStatusCode.Unauthorized);
for (var delivery = 0; delivery < 2; delivery++)
{
    var receipt = (await first.CallAsync("/cluster/operations", duplicate, token: clusterToken)).Records("receipts").Single();
    Check(receipt.Id() == receiptId && receipt.Text("status") == "applied", "Duplicate deliveries return the same receipt.");
}
Check((await first.CallAsync(companyPath)).Records("messages").Count(row => row.Id() == receiptId) == 1,
    "Duplicate operation IDs do not duplicate messages.");

var runner = await first.CallAsync(companyPath + "/runners", new { name = "Handoff runner" });
var credentials = runner.Text("token");
await first.CallAsync("/relay/heartbeat", new
{
    profiles = new[] { new { id = "demo", harness = "demo", account = "Demo" } },
    repositories = Array.Empty<string>(),
}, token: credentials);
var activeWork = (await first.CallAsync(companyPath + "/work", new { title = "Active during handoff", agentId = engineerId })).Id();
var selection = new { runnerId = runner.Id(), profileId = "demo" };
using (var eventClient = new HttpClient())
using (var eventRequest = new HttpRequestMessage(HttpMethod.Get, first.Origin + "/api/relay/events"))
using (var eventDeadline = new CancellationTokenSource(TimeSpan.FromSeconds(8)))
{
    eventRequest.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", credentials);
    using var events = await eventClient.SendAsync(eventRequest, HttpCompletionOption.ResponseHeadersRead, eventDeadline.Token);
    Check(events.StatusCode == HttpStatusCode.OK, "The relay can subscribe to push events.");
    using var reader = new StreamReader(await events.Content.ReadAsStreamAsync(eventDeadline.Token));
    Check(await reader.ReadLineAsync(eventDeadline.Token) == ": ready", "The wake stream is ready.");
    await first.CallAsync($"/work/{activeWork}/run", selection);
    bool woke = false;
    while (!woke && await reader.ReadLineAsync(eventDeadline.Token) is { } line)
        woke = line == "event: wake";
    Check(woke, "A committed assignment pushes a wake event to its company runner.");
}

var active = (await first.CallAsync("/relay/claim", new { }, token: credentials)).GetProperty("run");
Check(active.Id("workId") == activeWork, "The expected run is active.");
Check(active.Text("instructions").Contains("Only approved builds ship.", StringComparison.Ordinal) &&
    !active.Text("instructions").Contains("Replication is verified", StringComparison.Ordinal),
    "Applicable policies are loaded at startup while ordinary legacy context remains optional.");
var executionAgent = active.GetProperty("agent");
Check(active.Id("workerAgentId") == executionAgent.Id() && executionAgent.Id() != engineerId &&
    executionAgent.Id("parentId") == engineerId && executionAgent.GetProperty("executionWorker").GetBoolean(),
    "The work run has a separate AI execution worker whose parent is the assigned role.");
var scopes = await first.CallAsync($"/run-tools/{active.Id()}/context_search", new { }, token: active.Text("leaseToken"));
Check(scopes.Records("entries").Select(row => row.Id()).ToHashSet().SetEquals([companyContext, inheritedContext]),
    "The execution worker inherits context from the assigned role and its ancestors.");
await first.CallAsync($"/run-tools/{active.Id()}/context_get", new { id = hiddenContext },
    expected: HttpStatusCode.NotFound, token: active.Text("leaseToken"));
await second.CallAsync("/sync/promote", new { }, expected: HttpStatusCode.Conflict);
Check((await first.CallAsync("/sync")).Text("role") == "master", "An active lease prevents handoff without demoting its master.");
await first.CallAsync($"/relay/runs/{active.Id()}/finish",
    new { leaseToken = active.Text("leaseToken"), status = "succeeded" }, token: credentials);
var queuedWork = (await first.CallAsync(companyPath + "/work", new { title = "Queued during handoff" })).Id();
await first.CallAsync($"/work/{queuedWork}/run", selection);

var promoted = await second.CallAsync("/sync/promote", new { });
Check(promoted.Text("role") == "master" && promoted.Id("masterId") == initialFollower.Id("nodeId"),
    "Exactly the chosen peer becomes the new master.");
Check(promoted.GetProperty("epoch").GetInt32() > initialMaster.GetProperty("epoch").GetInt32(),
    "Handoff advances the master epoch.");
var demoted = await first.CallAsync("/sync");
Check(demoted.Text("role") == "follower" && demoted.Id("masterId") == promoted.Id("nodeId"),
    "The old master follows its successor.");
await first.CallAsync("/companies", new { name = "Fenced write" }, expected: HttpStatusCode.Conflict);
var reassigned = (await second.CallAsync("/relay/claim", new { }, token: credentials)).GetProperty("run");
Check(reassigned.Id("workId") == queuedWork, "The new master can start transferred queued work.");
await second.CallAsync($"/relay/runs/{reassigned.Id()}/finish",
    new { leaseToken = reassigned.Text("leaseToken"), status = "succeeded" }, token: credentials);

await first.StopAsync();
await second.StopAsync();
await first.StartAsync();
await second.StartAsync();
Check((await first.CallAsync("/sync")).Text("role") == "follower" && (await second.CallAsync("/sync")).Text("role") == "master",
    "The role and fence survive process restarts.");
var newWork = await second.CallAsync(companyPath + "/work", new { title = "Written by the new master" });
var newContext = await second.CallAsync(companyPath + $"/context/{companyContext:D}",
    new { kind = "wiki", title = "Updated company handbook", body = "Published after role transfer." }, method: HttpMethod.Patch);
await EventuallyAsync("The previous master did not sync back from its successor.", async () =>
{
    var summary = await first.CallAsync(companyPath);
    var context = await first.CallAsync(companyPath + "/context?q=published");
    return summary.Records("work").Any(row => row.Id() == newWork.Id())
        && context.EnumerateArray().Any(row => row.Id() == newContext.Id()) ? summary : default;
});

var conversation = await second.CallAsync(conversationPath);
Check(conversation.GetProperty("route").Id("runnerId") == firstRunner.Id(),
    "The parent conversation remains on its original runner after promotion.");
await VerifyConversationAsync(second, companyPath, roleId, "Did the conversation survive the handoff?",
    expectedWorkCount: (await second.CallAsync(companyPath)).Records("work").Count());

Console.WriteLine("PASS: Offline replay, scoped context, parent conversations, follower execution, and fenced master transfer over two local databases.");

await first.StopAsync();
await second.StopAsync();
using var gatewaySocket = new TcpListener(IPAddress.Loopback, 0);
gatewaySocket.Start();
var gatewayPort = ((IPEndPoint)gatewaySocket.LocalEndpoint).Port;
gatewaySocket.Stop();
var gatewayOrigin = $"http://127.0.0.1:{gatewayPort}";
var gatewayOperator = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var firstGatewayToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var secondGatewayToken = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
var gatewayStart = new ProcessStartInfo("dotnet")
{
    WorkingDirectory = Path.GetDirectoryName(appAssembly)!,
    UseShellExecute = false,
    RedirectStandardOutput = true,
    RedirectStandardError = true,
};
gatewayStart.ArgumentList.Add(appAssembly);
gatewayStart.ArgumentList.Add("--gateway");
gatewayStart.Environment["BIND_HOST"] = "127.0.0.1";
gatewayStart.Environment["PORT"] = gatewayPort.ToString();
gatewayStart.Environment["STUDIO_CLUSTER_TOKEN"] = clusterToken;
gatewayStart.Environment["STUDIO_GATEWAY_CLUSTER_ID"] = initialMaster.Text("clusterId");
gatewayStart.Environment["STUDIO_GATEWAY_OPERATOR_TOKEN"] = gatewayOperator;
gatewayStart.Environment["STUDIO_GATEWAY_PEERS"] = JsonSerializer.Serialize(new Dictionary<Guid, string>
{
    [initialMaster.Id("nodeId")] = firstGatewayToken,
    [initialFollower.Id("nodeId")] = secondGatewayToken,
});
gatewayStart.Environment["Logging__LogLevel__Default"] = "Warning";
using var gatewayProcess = Process.Start(gatewayStart) ?? throw new InvalidOperationException("Could not launch gateway.");
var gatewayOutput = gatewayProcess.StandardError.ReadToEndAsync();
var gatewayLog = gatewayProcess.StandardOutput.ReadToEndAsync();
try
{
    await EventuallyAsync("Gateway did not start.", async () =>
    {
        if (gatewayProcess.HasExited) throw new InvalidOperationException(await gatewayOutput);
        try
        {
            using var response = await http.GetAsync(gatewayOrigin + "/gateway/health");
            return response.IsSuccessStatusCode ? JsonSerializer.SerializeToElement(true) : default;
        }
        catch (HttpRequestException) { return default; }
    });
    await first.StartAsync(gatewayOrigin, firstGatewayToken);
    await second.StartAsync(gatewayOrigin, secondGatewayToken);
    await first.CallAsync("/local-folders/pick", new { }, origin: gatewayOrigin, token: gatewayOperator, expected: HttpStatusCode.NotFound);
    await EventuallyAsync("Gateway did not connect to the current master.", async () =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, gatewayOrigin + "/api/sync");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gatewayOperator);
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode) return default;
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.Id("nodeId") == initialFollower.Id("nodeId") ? body : default;
    });
    var gatewayDraft = await first.CallAsync(companyPath + "/work", new { title = "Replayed through the gateway" });
    await EventuallyAsync("The gateway did not carry follower replay.", async () =>
    {
        var state = await first.CallAsync("/sync");
        var master = await second.CallAsync(companyPath);
        return state.Text("masterOrigin").StartsWith(gatewayOrigin + "/peers/", StringComparison.Ordinal) &&
            master.Records("work").Any(item => item.Id() == gatewayDraft.Id()) ? master : default;
    });
    var gatewayImage = await ChatImageUploadScenario.VerifyGatewayAsync(first, second, gatewayOrigin);
    await VerifyConversationAsync(second, companyPath, roleId, "Can the follower answer through the gateway?",
        expectedWorkCount: (await second.CallAsync(companyPath)).Records("work").Count());
    var movedThroughGateway = await first.CallAsync("/sync/promote", new { });
    Check(movedThroughGateway.Text("role") == "master", "Gateway transport can carry the explicit handoff.");
    await EventuallyAsync("The phone endpoint did not follow the new leader through the gateway.", async () =>
    {
        using var request = new HttpRequestMessage(HttpMethod.Get, gatewayOrigin + "/api/sync");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", gatewayOperator);
        using var response = await http.SendAsync(request);
        if (!response.IsSuccessStatusCode) return default;
        var body = await response.Content.ReadFromJsonAsync<JsonElement>();
        return body.Id("nodeId") == initialMaster.Id("nodeId") ? body : default;
    });
    var recoveredImage = await first.CallAsync(gatewayImage.Path, new
    {
        id = gatewayImage.Image, threadId = gatewayImage.Thread, offset = 8_000_000
    }, origin: gatewayOrigin, token: gatewayImage.Token);
    Check(recoveredImage.GetProperty("byteCount").GetInt32() == 10_000_000 &&
        System.Buffers.Text.Base64Url.DecodeFromChars(recoveredImage.Text("data")).Length == 2_000_000,
        "The new master serves the committed image after a gateway handoff.");
    Console.WriteLine("PASS: Committed image bytes survive gateway master transfer.");
    await ActivitiesScenario.RunAsync(first, second, gatewayOrigin);
}
catch
{
    if (!gatewayProcess.HasExited) gatewayProcess.Kill(entireProcessTree: true);
    await gatewayProcess.WaitForExitAsync();
    Console.Error.WriteLine(await gatewayOutput);
    Console.Error.WriteLine(await gatewayLog);
    throw;
}
finally
{
    if (!gatewayProcess.HasExited) gatewayProcess.Kill(entireProcessTree: true);
    await gatewayProcess.WaitForExitAsync();
}

Console.WriteLine("PASS: Outbound gateway sync, follower execution through the gateway, and a stable phone URL across handoff.");

if (!OperatingSystem.IsWindows())
{
    await using var accountPeer = await Peer.CreateAsync(appAssembly, database, http, adminToken, clusterToken);
    await accountPeer.ConfigureTestAccountsAsync();
    await accountPeer.StartAsync(testProviderPath: accountPeer.TestProviderPath);
    var emptyInventory = await accountPeer.CallAsync("/local-accounts");
    Check(!emptyInventory.Records("profiles").Any(), "Local accounts start empty.");
    var expected = new Dictionary<string, string>();
    foreach (var (harness, count) in new[] { ("codex", 2), ("copilot", 2), ("claude", 3) })
    {
        for (var i = 1; i <= count; i++)
        {
            var account = $"{harness} Account {i}";
            var login = await accountPeer.CallAsync("/local-accounts/sign-in", new { harness, account });
            if (harness == "claude")
            {
                await EventuallyAsync("Claude sign-in did not expose its browser link.", async () =>
                {
                    var state = await accountPeer.CallAsync($"/local-accounts/sign-in/{login.Id()}");
                    return state.TryGetProperty("url", out var url) && url.GetString() == "https://claude.ai/oauth/authorize"
                        && state.GetProperty("acceptsCode").GetBoolean() ? state : default;
                });
                await accountPeer.CallAsync($"/local-accounts/sign-in/{login.Id()}", new { code = "test-approval-code" });
            }
            await EventuallyAsync($"{harness} sign-in did not save its profile.", async () =>
            {
                var state = await accountPeer.CallAsync($"/local-accounts/sign-in/{login.Id()}");
                return state.Text("status") == "succeeded" ? state : default;
            });
            expected.Add(login.Text("profileId"), account);
        }
    }
    var firstAccount = expected.Keys.First();
    using var rename = new HttpRequestMessage(HttpMethod.Patch, accountPeer.Origin + $"/api/local-accounts/profiles/{firstAccount}")
    {
        Content = JsonContent.Create(new { account = "Renamed account" }),
    };
    rename.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
    using var renamed = await http.SendAsync(rename);
    Check(renamed.IsSuccessStatusCode, "Account renaming succeeded.");
    expected[firstAccount] = "Renamed account";
    var inventory = await accountPeer.CallAsync("/local-accounts");
    Check(inventory.Records("profiles").Where(profile => profile.Text("status") == "signed-in")
        .ToDictionary(p => p.Text("id"), p => p.Text("account")).OrderBy(p => p.Key).SequenceEqual(expected.OrderBy(p => p.Key)),
        "All seven explicitly named accounts are shown with separate signed-in profiles.");
    await accountPeer.StartProfileAdvertisementCheckAsync(expected.Keys);
    var codexProfiles = inventory.Records("profiles").Where(profile => profile.Text("harness") == "codex").ToArray();
    var restricted = codexProfiles.Single(profile => profile.Text("id") != firstAccount).Text("id");
    Check(codexProfiles.All(profile => profile.Text("sandboxMode") == "workspace-write"),
        "Existing Codex profiles default to the workspace sandbox.");
    await accountPeer.CallAsync($"/local-accounts/profiles/{firstAccount}", new { sandboxMode = "danger-full-access" }, method: HttpMethod.Patch);
    await accountPeer.CallAsync($"/local-accounts/profiles/{firstAccount}", new { sandboxMode = "invalid" },
        method: HttpMethod.Patch, expected: HttpStatusCode.BadRequest);
    var claudeProfile = inventory.Records("profiles").First(profile => profile.Text("harness") == "claude").Text("id");
    await accountPeer.CallAsync($"/local-accounts/profiles/{claudeProfile}", new { sandboxMode = "danger-full-access" },
        method: HttpMethod.Patch, expected: HttpStatusCode.BadRequest);
    var sandboxCompany = (await accountPeer.CallAsync("/companies", new { name = "Execution permissions" })).Id();
    var sandboxPath = $"/companies/{sandboxCompany:D}";
    var configuredRunner = await EventuallyAsync("Local runner did not advertise profile sandbox settings.", async () =>
    {
        var snapshot = await accountPeer.CallAsync(sandboxPath);
        return snapshot.Records("runners").FirstOrDefault(runner => runner.Records("profiles").Any(profile =>
            profile.Text("id") == firstAccount && profile.Text("sandboxMode") == "danger-full-access"));
    });
    foreach (var (accountId, mode) in new[] { (firstAccount, "danger-full-access"), (restricted, "workspace-write") })
    {
        var profileId = $"sandbox-{mode}";
        await accountPeer.CallAsync($"/local-accounts/routing-profiles/{profileId}", new
        {
            name = profileId, security = "account-default",
            entries = new[] { new { accountId, model = "fixture-sandbox", reservePercent = 0 } }
        }, method: HttpMethod.Put);
        await WaitForRoutingProfile(profileId);
        var task = await accountPeer.CallAsync(sandboxPath + "/work", new { title = "Verify launch arguments" });
        var workPath = $"/work/{task.Id():D}";
        await accountPeer.CallAsync(workPath + "/run", new { runnerId = configuredRunner.Id(), profileId = accountId },
            expected: HttpStatusCode.BadRequest);
        await accountPeer.CallAsync(workPath + "/run", new { runnerId = configuredRunner.Id(), profileId });
        var run = await EventuallyAsync("Codex run did not finish.", async () =>
        {
            var latest = (await accountPeer.CallAsync(workPath)).Records("runs").FirstOrDefault();
            return latest.ValueKind == JsonValueKind.Object && latest.Text("status") is "succeeded" or "failed" ? latest : default;
        });
        Check(run.Text("status") == "succeeded" && run.Text("logs").Contains($"fixture-sandbox={mode}"),
            "Codex receives the saved profile's sandbox mode on the command line.");
    }

    const string routingId = "test-routing";
    await accountPeer.CallAsync($"/local-accounts/routing-profiles/{routingId}", new
    {
        name = "Reserve and fallback", security = "restricted", defaultEffort = "medium",
        entries = new[]
        {
            new { accountId = claudeProfile, model = "fixture-claude-held", reservePercent = 90 },
            new { accountId = firstAccount, model = "fixture-held", reservePercent = 95 },
            new { accountId = restricted, model = "fixture-selected", reservePercent = 10 }
        }
    }, method: HttpMethod.Put);
    var route = (await accountPeer.CallAsync("/local-accounts/routing-profiles")).Records("profiles").Single(row => row.Text("id") == routingId);
    Check(route.Records("entries").First().Text("model") == "fixture-claude-held", "Runner profile stores the configured order.");
    await EventuallyAsync("Runner did not advertise its routing profile.", async () =>
    {
        var snapshot = await accountPeer.CallAsync(sandboxPath);
        return snapshot.Records("runners").FirstOrDefault(runner => runner.Records("profiles").Any(profile =>
            profile.Text("id") == routingId && profile.Records("choices").Count() == 3 &&
            profile.GetProperty("supportsConversation").GetBoolean()));
    });
    var routingTask = (await accountPeer.CallAsync(sandboxPath + "/work", new { title = "Verify reserve routing" })).Id();
    var routingPath = $"/work/{routingTask:D}";
    await accountPeer.CallAsync(routingPath + "/run", new { runnerId = configuredRunner.Id(), profileId = routingId });
    var routedRun = await EventuallyAsync("Routed work did not finish.", async () =>
    {
        var latest = (await accountPeer.CallAsync(routingPath)).Records("runs").FirstOrDefault();
        return latest.ValueKind == JsonValueKind.Object && latest.Text("status") is "succeeded" or "failed" ? latest : default;
    });
    var routedLogs = routedRun.Text("logs");
    Check(routedRun.Text("status") == "succeeded" && routedLogs.Contains("fixture-model=fixture-selected") &&
        routedLogs.Contains("fixture-effort=model_reasoning_effort=\"medium\"") && routedLogs.Contains("fixture-sandbox=read-only") &&
        !routedLogs.Contains("fixture-model=fixture-held"), "Routing skips a reserved account and applies the selected model, reasoning effort, and policy.");

    await accountPeer.CallAsync($"/local-accounts/routing-profiles/{routingId}", new
    {
        name = "Reserve and fallback", security = "restricted",
        entries = new[]
        {
            new { accountId = firstAccount, model = "fixture-limited", reservePercent = 10 },
            new { accountId = restricted, model = "fixture-recovered", reservePercent = 10 }
        }
    }, method: HttpMethod.Put);
    await EventuallyAsync("Runner did not reload its edited profile.", async () =>
    {
        var snapshot = await accountPeer.CallAsync(sandboxPath);
        return snapshot.Records("runners").FirstOrDefault(runner => runner.Records("profiles").Any(profile =>
            profile.Text("id") == routingId && profile.Records("choices").First().Text("model") == "fixture-limited"));
    });
    var fallbackId = (await accountPeer.CallAsync(sandboxPath + "/work", new { title = "Verify startup limit fallback" })).Id();
    var fallbackPath = $"/work/{fallbackId:D}";
    await accountPeer.CallAsync(fallbackPath + "/run", new { runnerId = configuredRunner.Id(), profileId = routingId });
    var recovered = await EventuallyAsync("Provider startup fallback did not finish.", async () =>
    {
        var latest = (await accountPeer.CallAsync(fallbackPath)).Records("runs").FirstOrDefault();
        return latest.ValueKind == JsonValueKind.Object && latest.Text("status") is "succeeded" or "failed" ? latest : default;
    });
    Check(recovered.Text("status") == "succeeded" && recovered.Text("logs").Contains("usageLimitExceeded") &&
        recovered.Text("logs").Contains("fixture-model=fixture-recovered"), "An explicit pre-work provider limit falls through to the next account.");

    const string claudeRouting = "test-claude";
    await accountPeer.CallAsync($"/local-accounts/routing-profiles/{claudeRouting}", new
    {
        name = "Claude fixture", security = "account-default",
        entries = new[] { new { accountId = claudeProfile, model = "sonnet", reservePercent = 5 } }
    }, method: HttpMethod.Put);
    await WaitForRoutingProfile(claudeRouting);
    var claudeWork = (await accountPeer.CallAsync(sandboxPath + "/work", new { title = "Verify usage output" })).Id();
    var claudeWorkPath = $"/work/{claudeWork:D}";
    await accountPeer.CallAsync(claudeWorkPath + "/run", new { runnerId = configuredRunner.Id(), profileId = claudeRouting });
    await EventuallyAsync("Claude usage fixture did not finish.", async () =>
    {
        var latest = (await accountPeer.CallAsync(claudeWorkPath)).Records("runs").FirstOrDefault();
        return latest.ValueKind == JsonValueKind.Object && latest.Text("status") == "succeeded" ? latest : default;
    });
    var usage = (await accountPeer.CallAsync("/local-accounts/usage")).Records("accounts").ToArray();
    var codexUsage = usage.Single(account => account.Text("id") == firstAccount);
    var claudeUsage = usage.Single(account => account.Text("id") == claudeProfile);
    Check(usage.Length == expected.Count && codexUsage.Text("source") == "live" &&
        codexUsage.Records("windows").Single().GetProperty("usedPercent").GetInt32() == 11 &&
        codexUsage.GetProperty("lifetimeTokens").GetInt64() == 1250,
        "The usage inventory includes each configured profile and reads live Codex account figures.");
    Check(claudeUsage.Text("source") == "live" &&
        claudeUsage.Records("windows").Single(window => window.Text("label") == "7-day limit").GetProperty("usedPercent").GetDouble() == 24.8 &&
        claudeUsage.Records("windows").Any(window => window.Text("model") == "Fable" && window.GetProperty("resetsAt").GetInt64() > 0) &&
        claudeUsage.GetProperty("reportedTokens").GetInt64() == 165 &&
        claudeUsage.GetProperty("runsLast30Days").GetInt64() == 1,
        "Claude usage reports actual events and token figures for the correct runner profile.");
    Check(usage.Count(account => account.Text("harness") == "claude" && account.Text("source") == "live" &&
        account.GetProperty("runsLast30Days").GetInt64() == 0) == 2, "Claude limits load independently of AI Studio run history.");
    Check(usage.Single(account => account.Text("id") == restricted).GetProperty("runsLast30Days").GetInt64() == 3,
        "Both routed work runs are attributed to the account that executed them.");
    Check(usage.Where(account => account.Text("harness") == "copilot").All(account =>
        account.Records("windows").Count() == 0 && account.GetProperty("reportedTokens").ValueKind == JsonValueKind.Null),
        "Provider figures that are unavailable stay distinct from reported zero usage.");

    const string claudeFallback = "test-claude-fallback";
    await accountPeer.CallAsync($"/local-accounts/routing-profiles/{claudeFallback}", new
    {
        name = "Claude pre-work rejection", security = "restricted",
        entries = new[]
        {
            new { accountId = claudeProfile, model = "fixture-weekly-limit", reservePercent = 0 },
            new { accountId = restricted, model = "fixture-claude-fallback", reservePercent = 0 }
        }
    }, method: HttpMethod.Put);
    await WaitForRoutingProfile(claudeFallback);
    var fallbackWork = (await accountPeer.CallAsync(sandboxPath + "/work", new { title = "Verify Claude startup fallback" })).Id();
    var claudeFallbackPath = $"/work/{fallbackWork:D}";
    await accountPeer.CallAsync(claudeFallbackPath + "/run", new { runnerId = configuredRunner.Id(), profileId = claudeFallback });
    var fallbackRun = await EventuallyAsync("Claude startup fallback did not finish.", async () =>
    {
        var latest = (await accountPeer.CallAsync(claudeFallbackPath)).Records("runs").Single();
        return latest.Text("status") is "succeeded" or "failed" ? latest : default;
    });
    Check(fallbackRun.Text("status") == "succeeded" && fallbackRun.Text("logs").Contains("is_api_error_message") &&
        fallbackRun.Text("logs").Contains("fixture-model=fixture-claude-fallback"),
        "A Claude quota rejection in an assistant-shaped error does not suppress fallback before any model work.");

    using var spoof = new HttpRequestMessage(HttpMethod.Get, accountPeer.Origin + "/api/local-accounts");
    spoof.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
    spoof.Headers.Add("X-Forwarded-For", "192.0.2.41");
    using var spoofResult = await http.SendAsync(spoof);
    Check(spoofResult.StatusCode == HttpStatusCode.Forbidden, "A forwarded request cannot inspect local accounts.");
    using var spoofUsage = new HttpRequestMessage(HttpMethod.Get, accountPeer.Origin + "/api/local-accounts/usage");
    spoofUsage.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
    spoofUsage.Headers.Add("X-Forwarded-For", "192.0.2.41");
    using var deniedUsage = await http.SendAsync(spoofUsage);
    Check(deniedUsage.StatusCode == HttpStatusCode.Forbidden, "A forwarded request cannot read account usage.");
    Console.WriteLine("PASS: runner profiles required for execution, live account limits, reserve routing, and proxy rejection.");

    Task<JsonElement> WaitForRoutingProfile(string id) =>
        EventuallyAsync($"Runner did not advertise {id}.", async () =>
        {
            var snapshot = await accountPeer.CallAsync(sandboxPath);
            return snapshot.Records("runners").FirstOrDefault(runner => runner.Records("profiles").Any(profile => profile.Text("id") == id));
        });
}

await using (var gitPeer = await Peer.CreateAsync(appAssembly, database, http, adminToken, clusterToken))
{
    var companyRepo = await gitPeer.MakeRepositoryAsync("company-repo");
    var branchBase = await RunGitAsync(companyRepo, "rev-parse", "HEAD");
    await gitPeer.StartAsync();
    var setupId = (await gitPeer.CallAsync("/companies", new { name = "New company repository setup" })).Id();
    var setupPath = $"/companies/{setupId:D}/context-repository";
    var newFolder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(companyRepo)!, "empty-company-folder")).FullName;
    await File.WriteAllTextAsync(Path.Combine(newFolder, "existing.txt"), "Existing unrelated content.");
    await gitPeer.CallAsync(setupPath, new { path = newFolder }, expected: HttpStatusCode.BadRequest);
    Check(!Directory.Exists(Path.Combine(newFolder, ".git")), "Linking does not turn a populated folder into a repository.");
    File.Delete(Path.Combine(newFolder, "existing.txt"));
    var initialized = await gitPeer.CallAsync(setupPath, new { path = newFolder });
    var initializedRevision = initialized.Text("revision");
    Check((await RunGitAsync(newFolder, "ls-tree", "-r", "--name-only", "HEAD")).Length == 0 &&
        (await RunGitAsync(newFolder, "ls-tree", "-r", "--name-only", initializedRevision)).Contains("definition.json", StringComparison.Ordinal),
        "An empty folder gets an initial commit and the company definition without staging other files.");

    var unbornId = (await gitPeer.CallAsync("/companies", new { name = "Unborn company checkout" })).Id();
    var unbornFolder = Directory.CreateDirectory(Path.Combine(Path.GetDirectoryName(companyRepo)!, "unborn-company-folder")).FullName;
    await RunGitAsync(unbornFolder, "init", "--quiet");
    await File.WriteAllTextAsync(Path.Combine(unbornFolder, "draft.txt"), "Already staged by the user.");
    await RunGitAsync(unbornFolder, "add", "draft.txt");
    await gitPeer.CallAsync($"/companies/{unbornId:D}/context-repository", new { path = unbornFolder });
    Check(await RunGitAsync(unbornFolder, "diff", "--cached", "--name-only") == "draft.txt" &&
        (await RunGitAsync(unbornFolder, "ls-tree", "-r", "--name-only", "HEAD")).Length == 0,
        "Initializing a Git checkout preserves its staged files.");

    await gitPeer.CallAsync("/local-folders/pick", expected: HttpStatusCode.MethodNotAllowed);
    using (var forwarded = new HttpRequestMessage(HttpMethod.Post, gitPeer.Origin + "/api/local-folders/pick"))
    {
        forwarded.Headers.Authorization = new AuthenticationHeaderValue("Bearer", adminToken);
        forwarded.Headers.Add("X-Forwarded-For", "192.0.2.41");
        forwarded.Content = JsonContent.Create(new { path = companyRepo });
        using var denied = await http.SendAsync(forwarded);
        Check(denied.StatusCode == HttpStatusCode.Forbidden, "Forwarded requests cannot open the local system picker.");
    }
    var id = (await gitPeer.CallAsync("/companies", new { name = "Hierarchical Git context" })).Id();
    var org = $"/companies/{id}/organization";
    var companyApi = $"/companies/{id}";
    await gitPeer.CallAsync(org + "/departments", new { name = "Engineering" }, expected: HttpStatusCode.Conflict);
    var workCheckout = await gitPeer.MakeRepositoryAsync("work-repo");
    await gitPeer.CallAsync(companyApi + "/work-repositories", new { alias = "product-code", path = workCheckout },
        expected: HttpStatusCode.Conflict);
    var linked = await gitPeer.CallAsync(companyApi + "/context-repository", new { path = companyRepo });
    Check(linked.Text("alias") == $"company-{id:N}" &&
          await RunGitAsync(companyRepo, "rev-parse", $"{linked.Text("revision")}^") == branchBase,
        "Linking a checkout generates the company alias and initializes its definition from the checked-out commit.");
    var engineering = (await gitPeer.CallAsync(org + "/departments", new { name = "Engineering" })).Id();
    var platform = (await gitPeer.CallAsync(org + "/departments", new { name = "Platform", parentId = engineering })).Id();
    var finance = (await gitPeer.CallAsync(org + "/departments", new { name = "Finance" })).Id();
    var runtime = (await gitPeer.CallAsync(org + "/teams", new { name = "Runtime", departmentId = platform })).Id();
    var engineeringRole = (await gitPeer.CallAsync(org + "/roles", new
    {
        name = "Engineer", departmentId = engineering, description = "Own reliable services."
    })).Id();
    var companyRole = (await gitPeer.CallAsync(org + "/roles", new { name = "Staff reviewer" })).Id();
    var financeRole = (await gitPeer.CallAsync(org + "/roles", new { name = "Analyst", departmentId = finance })).Id();
    await gitPeer.CallAsync(companyApi + "/agents", new { name = "Wrong role", teamId = runtime, roleId = financeRole },
        expected: HttpStatusCode.BadRequest);
    var engineer = (await gitPeer.CallAsync(companyApi + "/agents", new { name = "Runtime engineer", teamId = runtime, roleId = engineeringRole })).Id();
    var reviewer = (await gitPeer.CallAsync(companyApi + "/agents", new { name = "Reviewer", teamId = runtime, roleId = companyRole })).Id();
    Check((await gitPeer.CallAsync(org)).Records("departments").Any(d => d.Id() == platform && d.Id("parentId") == engineering),
        "Departments support nesting, and a descendant team can use an ancestor role.");
    var seededPrompt = (await gitPeer.CallAsync(companyApi + "/context?q=Using+AI+Studio")).EnumerateArray()
        .Single(entry => entry.Text("kind") == "prompt");
    Check(seededPrompt.Text("title") == "Using AI Studio", "The linked company repository is seeded with an editable prompt.");
    await gitPeer.CallAsync(companyApi + "/context", new
    {
        title = "Engineer instructions", kind = "prompt", body = "Check the runtime performance budget.", scopeRoleId = engineeringRole
    });
    var preExternal = (await gitPeer.CallAsync(companyApi + "/context-repository")).Text("revision");
    await RunGitAsync(companyRepo, "merge", "--ff-only", preExternal);
    var productFolder = Directory.CreateDirectory(Path.Combine(companyRepo, "context", "teams", runtime.ToString("D"), "products", "service"));
    await File.WriteAllTextAsync(Path.Combine(productFolder.FullName, "overview.md"), "# Service overview\nOwned by the Runtime team.");
    await RunGitAsync(companyRepo, "add", "context");
    await RunGitAsync(companyRepo, "-c", "user.name=AI Studio Test", "-c", "user.email=test@example.invalid",
        "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "-qm", "Add nested product context");
    branchBase = await RunGitAsync(companyRepo, "rev-parse", "HEAD");
    await gitPeer.CallAsync(companyApi + "/context-repository", new { path = companyRepo, revision = "HEAD" });
    var root = await gitPeer.CallAsync(companyApi + "/context", new { title = "Handbook", kind = "wiki", body = "Company practices." });
    var parentScope = await gitPeer.CallAsync(companyApi + "/context", new
    {
        title = "Engineering policy", kind = "policy", body = "Ship with evidence.", scopeDepartmentId = engineering
    });
    var teamScope = await gitPeer.CallAsync(companyApi + "/context", new
    {
        title = "Runtime wiki", kind = "wiki", body = "Debugging is documented.", scopeTeamId = runtime
    });
    var roleScope = await gitPeer.CallAsync(companyApi + "/context", new
    {
        title = "Engineering notes", kind = "memory", body = "Profiling comes first.", scopeRoleId = engineeringRole
    });
    var hiddenScope = await gitPeer.CallAsync(companyApi + "/context", new
    {
        title = "Finance notes", kind = "memory", body = "Internal forecast.", scopeDepartmentId = finance
    });
    var product = (await gitPeer.CallAsync(companyApi + "/context?q=Service+overview")).EnumerateArray().Single();
    Check(product.Id("scopeTeamId") == runtime, "A product document in the team’s nested folder inherits that team scope.");
    var scoped = await gitPeer.CallAsync(companyApi + $"/context?agentId={engineer}");
    Check(scoped.EnumerateArray().Where(item => item.Text("kind") != "prompt").Select(item => item.Id()).ToHashSet().SetEquals(
        [root.Id(), parentScope.Id(), teamScope.Id(), roleScope.Id(), product.Id()]), "Company, ancestor department, team, and matching role context apply.");
    var reviewerScope = await gitPeer.CallAsync(companyApi + $"/context?agentId={reviewer}");
    Check(reviewerScope.EnumerateArray().Where(item => item.Text("kind") != "prompt").Select(item => item.Id()).ToHashSet().SetEquals(
        [root.Id(), parentScope.Id(), teamScope.Id(), product.Id()]), "A company-wide role works within a team without inheriting another role's context.");
    await gitPeer.CallAsync(companyApi + $"/context/{hiddenScope.Id()}?agentId={engineer}", expected: HttpStatusCode.NotFound);
    await gitPeer.CallAsync(companyApi + "/work-repositories", new { alias = "product-code", path = workCheckout });
    foreach (var directory in new[] { "service", "unrelated" })
    {
        Directory.CreateDirectory(Path.Combine(workCheckout, directory));
        await File.WriteAllTextAsync(Path.Combine(workCheckout, directory, "file.txt"), directory);
    }
    await RunGitAsync(workCheckout, "add", "service", "unrelated");
    await RunGitAsync(workCheckout, "-c", "user.name=AI Studio Test", "-c", "user.email=test@example.invalid",
        "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "-qm", "Add sparse checkout fixtures");
    await gitPeer.CallAsync(companyApi + "/work-repositories", new { alias = "product-code", sparsePaths = new[] { "service" } },
        method: HttpMethod.Patch);
    var pin = (await gitPeer.CallAsync(companyApi + "/context-repository")).Text("revision");
    Check(pin != branchBase && (await RunGitAsync(companyRepo, "rev-parse", "HEAD")) == branchBase,
        "Context edits write Git revisions without changing the user's checked-out branch.");
    await gitPeer.CallAsync(companyApi + "/context-repository", new { path = companyRepo, revision = "HEAD" },
        expected: HttpStatusCode.Conflict);
    var stored = await RunGitAsync(companyRepo, "show", $"{pin}:context/departments/{engineering:D}/{parentScope.Id():D}.md");
    Check(stored.Contains("Ship with evidence.", StringComparison.Ordinal), "The department policy body is committed as Markdown.");
    using var companyDefinition = JsonDocument.Parse(await RunGitAsync(companyRepo, "show", $"{pin}:.ai-studio/companies/{id:D}/definition.json"));
    Check(companyDefinition.RootElement.Records("agents").Any(item => item.Id() == engineer &&
        item.GetProperty("role_id").GetGuid() == engineeringRole), "The Git company definition records agent assignments.");
    Check(companyDefinition.RootElement.Records("repositories").Single().Records("sparse_paths").Single().GetString() == "service",
        "The repository checkout scope is versioned in the company definition.");
    var indexRunner = await gitPeer.CallAsync(companyApi + "/runners", new { name = "Context index runner" });
    var runnerToken = indexRunner.Text("token");
    await gitPeer.CallAsync("/relay/heartbeat", new
    {
        profiles = new[] { new { id = "demo", harness = "demo", account = "Demo" } },
        repositories = new[] { linked.Text("alias"), "product-code" }
    }, token: runnerToken);
    var work = await gitPeer.CallAsync(companyApi + "/work", new { title = "Read product context", agentId = engineer, repository = "product-code" });
    await gitPeer.CallAsync($"/work/{work.Id()}/run", new { runnerId = indexRunner.Id(), profileId = "demo" });
    var run = (await gitPeer.CallAsync("/relay/claim", new { }, token: runnerToken)).GetProperty("run");
    var instructions = run.Text("instructions");
    Check(instructions.IndexOf("Using AI Studio", StringComparison.Ordinal) >= 0 &&
        instructions.IndexOf("Using AI Studio", StringComparison.Ordinal) < instructions.IndexOf("Engineer instructions", StringComparison.Ordinal),
        "Worker instructions include the pinned company prompt followed by the assigned role prompt.");
    var leaseToken = run.Text("leaseToken");
    await gitPeer.CallAsync(companyApi + "/work-repositories", new { alias = "newer-code", path = workCheckout });
    var index = await gitPeer.CallAsync($"/run-tools/{run.Id()}/context_index", new { }, token: leaseToken);
    Check(instructions.Contains("Required company policies", StringComparison.Ordinal) &&
        instructions.Contains("Ship with evidence.", StringComparison.Ordinal) &&
        !instructions.Contains("Company practices.", StringComparison.Ordinal),
        "Run instructions carry the complete applicable policy while ordinary context stays available separately.");
    var narrowIndex = await gitPeer.CallAsync($"/run-tools/{run.Id()}/context_index",
        new { query = "nonexistent-result" }, token: leaseToken);
    Check(!narrowIndex.Records("entries").Any() &&
        narrowIndex.Records("requiredPolicies").Single().Id() == parentScope.Id(),
        "Required policy references survive a search filter in context_index.");
    Check(index.Text("repository") == linked.Text("alias") && index.Text("workRepository") == "product-code" &&
        index.GetProperty("workRepositories").EnumerateArray().Select(alias => alias.GetString()).SequenceEqual(["product-code"]),
        "The index expands the run's pinned repository registry without revealing local paths or newer registrations.");
    var assignment = index.GetProperty("assignment");
    Check(assignment.Id("teamId") == runtime && assignment.Id("roleId") == engineeringRole &&
        assignment.Records("departmentChain").Select(d => d.Id()).SequenceEqual([engineering, platform]),
        "The context index returns the server-resolved team, role, and department chain.");
    Check(index.Text("revision") == pin && index.Records("entries").Any(e => e.Id() == product.Id() &&
        e.Text("gitPath").EndsWith("/products/service/overview.md", StringComparison.Ordinal)) &&
        index.Records("entries").All(e => e.Id() != hiddenScope.Id() && !e.TryGetProperty("body", out _)),
        "The context index lists authorized Git paths at the pinned revision without exposing other scopes or full bodies.");
    var memory = await gitPeer.CallAsync($"/run-tools/{run.Id()}/record_memory",
        new { title = "Profile before changing code", content = "A trace showed that startup dominated the runtime.", source = "demo performance trace" },
        token: leaseToken);
    Check(memory.Id("scopeTeamId") == runtime && memory.Text("revision") != pin,
        "An agent records an evidenced memory only in its assigned team and receives the Git revision.");
    await gitPeer.CallAsync($"/run-tools/{run.Id()}/record_memory",
        new { memoryId = roleScope.Id(), title = "Wrong scope", content = "A worker cannot overwrite role context." },
        expected: HttpStatusCode.NotFound, token: leaseToken);
    var policyProposal = await gitPeer.CallAsync($"/run-tools/{run.Id()}/propose_policy_change",
        new { policyId = parentScope.Id(), replacement = "Ship with evidence and keep the test report.", reason = "The team needs provenance after handoff." },
        token: leaseToken);
    var beforeReview = await gitPeer.CallAsync(companyApi + $"/context/{parentScope.Id()}");
    Check(beforeReview.Text("body") == "Ship with evidence.", "A proposal leaves the current policy unchanged.");
    var applied = await gitPeer.CallAsync(companyApi + $"/context-proposals/{policyProposal.Id()}", new { decision = "apply" });
    Check(applied.Text("status") == "applied" &&
        (await gitPeer.CallAsync(companyApi + $"/context/{parentScope.Id()}")).Text("body") == "Ship with evidence and keep the test report.",
        "The operator can apply a reviewed policy proposal in the original Git scope.");
    await gitPeer.CallAsync($"/relay/runs/{run.Id()}/finish", new { leaseToken, status = "succeeded" }, token: runnerToken);
    var builtInRunner = await EventuallyAsync("The built-in runner did not advertise the work checkout.", async () =>
        (await gitPeer.CallAsync(companyApi)).Records("runners").FirstOrDefault(candidate =>
            OnlineBuiltIn(candidate) && candidate.Records("repositories").Any(item => item.GetString() == "product-code")));
    var sparseWork = (await gitPeer.CallAsync(companyApi + "/work", new { title = "Sparse checkout", repository = "product-code" })).Id();
    await gitPeer.CallAsync($"/work/{sparseWork}/run", new { runnerId = builtInRunner.Id(), profileId = "demo" });
    var sparseRun = await EventuallyAsync("The sparse checkout run did not finish.", async () =>
    {
        var latest = (await gitPeer.CallAsync($"/work/{sparseWork}")).Records("runs").First();
        if (latest.Text("status") == "failed") throw new InvalidOperationException(latest.Text("error"));
        return latest.Text("status") == "succeeded" ? latest : default;
    });
    var checkpoint = sparseRun.GetProperty("checkpoint");
    var workspace = checkpoint.Text("workspace");
    Check(File.Exists(Path.Combine(workspace, "service", "file.txt")) &&
        !Directory.Exists(Path.Combine(workspace, "unrelated")) &&
        File.Exists(Path.Combine(workCheckout, "unrelated", "file.txt")) &&
        checkpoint.Text("patch") == "" && checkpoint.Records("sparsePaths").Any(item => item.GetString() == "service"),
        "A sparse run keeps the source checkout intact and checkpoints its scope without recording omitted files as deletions.");
    var audit = (await gitPeer.CallAsync(org + "/teams", new { name = "Audit", departmentId = finance })).Id();
    var multi = (await gitPeer.CallAsync(companyApi + "/agents", new
    {
        name = "Cross-team reviewer", teamIds = new[] { runtime, audit }, roleIds = new[] { companyRole, financeRole }
    })).Id();
    var standalone = await gitPeer.CallAsync(companyApi + "/agents", new
    {
        name = "Unassigned agent", teamIds = Array.Empty<Guid>(), roleIds = Array.Empty<Guid>()
    });
    Check(!standalone.Records("teamIds").Any() && !standalone.Records("roleIds").Any(),
        "Agents can be created with neither team nor role assignments.");
    var multiContext = await gitPeer.CallAsync(companyApi + $"/context?agentId={multi:D}");
    Check(multiContext.EnumerateArray().Any(entry => entry.Id() == hiddenScope.Id()) &&
        multiContext.EnumerateArray().Any(entry => entry.Id() == teamScope.Id()) &&
        multiContext.EnumerateArray().All(entry => entry.Id() != roleScope.Id()),
        "Context access combines assigned teams and roles without granting unrelated roles.");
    await gitPeer.CallAsync(org + $"/teams/{audit:D}", expected: HttpStatusCode.Conflict, method: HttpMethod.Delete);
    await gitPeer.CallAsync(org + $"/roles/{financeRole:D}", expected: HttpStatusCode.Conflict, method: HttpMethod.Delete);
    await gitPeer.CallAsync(org + $"/agents/{multi:D}", new { teamIds = new[] { runtime }, roleIds = Array.Empty<Guid>() },
        method: HttpMethod.Patch);
    await gitPeer.CallAsync(org + $"/teams/{audit:D}", method: HttpMethod.Delete);
    await gitPeer.CallAsync(org + $"/roles/{financeRole:D}", method: HttpMethod.Delete);
    await gitPeer.CallAsync(org + $"/agents/{standalone.Id():D}", method: HttpMethod.Delete);
    var organizationAfterDelete = await gitPeer.CallAsync(org);
    Check(!organizationAfterDelete.Records("teams").Any(team => team.Id() == audit) &&
        !organizationAfterDelete.Records("roles").Any(role => role.Id() == financeRole),
        "Unused organization items can be deleted after their memberships are removed.");
    var current = (await gitPeer.CallAsync(companyApi + "/context-repository")).Text("revision");
    await RunGitAsync(companyRepo, "merge", "--ff-only", current);
    await RunGitAsync(companyRepo, "-c", "user.name=AI Studio Test", "-c", "user.email=test@example.invalid",
        "-c", "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "--allow-empty", "-qm", "External context revision");
    var external = await RunGitAsync(companyRepo, "rev-parse", "HEAD");
    var updated = await gitPeer.CallAsync(companyApi + "/context-repository", new { path = companyRepo, revision = "HEAD" });
    Check(updated.Text("alias") == linked.Text("alias") && updated.Text("revision") == external,
        "The company can adopt an external descendant commit and keep its repository alias.");
    var otherCheckout = Path.Combine(Path.GetDirectoryName(companyRepo)!, "peer-company-repo");
    await RunGitAsync(companyRepo, "clone", "--no-hardlinks", companyRepo, otherCheckout);
    await using var gitFollower = await Peer.CreateAsync(appAssembly, database, http, adminToken, clusterToken, gitPeer.Origin);
    await gitFollower.StartAsync();
    var followerRepository = await EventuallyAsync("The company repository did not reach the follower.", async () =>
    {
        var companies = await gitFollower.CallAsync("/companies");
        return companies.EnumerateArray().Any(row => row.Id() == id)
            ? await gitFollower.CallAsync(companyApi + "/context-repository") : default;
    });
    Check(followerRepository.Text("alias") == linked.Text("alias") &&
        followerRepository.GetProperty("path").ValueKind == JsonValueKind.Null,
        "The shared repository identity reaches the follower before the local path is linked.");
    var followerLink = await gitFollower.CallAsync(companyApi + "/context-repository", new { path = otherCheckout });
    Check(followerLink.Text("revision") == external &&
        followerLink.Text("path") == await RunGitAsync(otherCheckout, "rev-parse", "--show-toplevel") &&
        followerLink.Text("path") != linked.Text("path") &&
        (await gitPeer.CallAsync(companyApi + "/context-repository")).Text("path") == linked.Text("path"),
        "Two machines link different paths to the same company revision.");
    var markdown = await gitPeer.CallAsync("/markdown", new
    {
        markdown = "# Review\n\n**Required**\n\n| Item | Status |\n| --- | --- |\n| Evidence | Ready |\n\n<script>alert(1)</script>"
    });
    Check(markdown.Text("html").Contains("<table>", StringComparison.Ordinal) &&
        markdown.Text("html").Contains("<strong>Required</strong>", StringComparison.Ordinal) &&
        !markdown.Text("html").Contains("<script>", StringComparison.Ordinal), "Markdown renders formatting with raw HTML disabled.");
    Console.WriteLine("PASS: nested departments, scoped Git context index, team memory, and reviewed policy changes.");
}

static async Task<string> RunGitAsync(string path, params string[] args)
{
    var start = new ProcessStartInfo("git") { WorkingDirectory = path, UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true };
    foreach (var arg in args) start.ArgumentList.Add(arg);
    using var child = Process.Start(start) ?? throw new InvalidOperationException("Git did not start.");
    var output = child.StandardOutput.ReadToEndAsync();
    var errors = child.StandardError.ReadToEndAsync();
    await child.WaitForExitAsync();
    if (child.ExitCode != 0) throw new InvalidOperationException(await errors);
    return (await output).Trim();
}

static async Task VerifyConversationAsync(Peer peer, string companyPath, Guid parentId, string question, int expectedWorkCount)
{
    await peer.CallAsync(companyPath + "/messages", new { toType = "agent", toId = parentId, body = question });
    var summary = await EventuallyAsync("No automatic demo reply arrived from the parent agent.", async () =>
    {
        var company = await peer.CallAsync(companyPath);
        return company.Records("messages").Any(message => message.Text("fromType") == "agent" &&
            message.Id("fromId") == parentId && message.Text("toId") == "operator" &&
            message.Text("body").Contains("Demo parent response.", StringComparison.Ordinal) &&
            message.Text("body").Contains(question, StringComparison.Ordinal)) ? company : default;
    });
    Check(summary.Records("work").Count() == expectedWorkCount, "A parent conversation does not create a work item.");
}

static bool OnlineBuiltIn(JsonElement runner) => runner.GetProperty("builtIn").GetBoolean() &&
    runner.GetProperty("lastSeen").ValueKind == JsonValueKind.String;

static void Check(bool condition, string expectation)
{
    if (!condition) throw new InvalidOperationException(expectation);
}

static async Task<JsonElement> EventuallyAsync(string expectation, Func<Task<JsonElement>> check)
{
    for (var attempt = 0; attempt < 160; attempt++)
    {
        var result = await check();
        if (result.ValueKind != JsonValueKind.Undefined) return result;
        await Task.Delay(100);
    }
    throw new InvalidOperationException(expectation);
}

static NpgsqlConnectionStringBuilder TestDatabase(string projectRoot)
{
    var value = Environment.GetEnvironmentVariable("DATABASE_URL");
    if (string.IsNullOrWhiteSpace(value))
    {
        var path = Path.Combine(projectRoot, ".env");
        if (File.Exists(path))
            value = File.ReadLines(path).FirstOrDefault(line => line.StartsWith("DATABASE_URL=", StringComparison.Ordinal))?
                ["DATABASE_URL=".Length..].Trim().Trim('"', '\'');
    }
    if (string.IsNullOrWhiteSpace(value))
        throw new InvalidOperationException("Set DATABASE_URL or boot local PostgreSQL with scripts/start-local.sh --database-only.");
    if (!value.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase)
        && !value.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)) return new(value);
    var uri = new Uri(value);
    var user = uri.UserInfo.Split(':', 2);
    return new NpgsqlConnectionStringBuilder
    {
        Host = uri.Host, Port = uri.Port < 0 ? 5432 : uri.Port, Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
        Username = Uri.UnescapeDataString(user[0]), Password = user.Length == 2 ? Uri.UnescapeDataString(user[1]) : "",
    };
}

internal static class Json
{
    internal static Guid Id(this JsonElement value, string name = "id") => value.GetProperty(name).GetGuid();
    internal static string Text(this JsonElement value, string name) => value.GetProperty(name).GetString()!;
    internal static JsonElement.ArrayEnumerator Records(this JsonElement value, string name) => value.GetProperty(name).EnumerateArray();
}

internal sealed class Peer : IAsyncDisposable
{
    private readonly string _assembly;
    private readonly string _connectionString;
    private readonly HttpClient _http;
    private readonly string _adminToken;
    private readonly string _clusterToken;
    private readonly string? _upstream;
    private readonly string _schema;
    private readonly string _fixtures;
    private readonly string _cleanupConnection;
    private readonly StringBuilder _log = new();
    private Process? _process;

    private Peer(string assembly, NpgsqlConnectionStringBuilder database, HttpClient http, string adminToken,
        string clusterToken, string? upstream, string schema, string fixtures)
    {
        _assembly = assembly;
        _http = http;
        _adminToken = adminToken;
        _clusterToken = clusterToken;
        _upstream = upstream;
        _schema = schema;
        _fixtures = fixtures;
        _cleanupConnection = database.ConnectionString;
        _connectionString = new NpgsqlConnectionStringBuilder(database.ConnectionString) { SearchPath = schema }.ConnectionString;
        var socket = new TcpListener(IPAddress.Loopback, 0);
        socket.Start();
        Port = ((IPEndPoint)socket.LocalEndpoint).Port;
        socket.Stop();
    }

    public int Port { get; }
    public string Origin => $"http://127.0.0.1:{Port}";

    public static async Task<Peer> CreateAsync(string assembly, NpgsqlConnectionStringBuilder database, HttpClient http,
        string adminToken, string clusterToken, string? upstream = null)
    {
        var fixtures = Directory.CreateTempSubdirectory("studio-peer-test-").FullName;
        var schema = "studio_sync_test_" + Guid.NewGuid().ToString("N");
        var peer = new Peer(assembly, database, http, adminToken, clusterToken, upstream, schema, fixtures);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(fixtures, "relay.json"), """
                {
                  "workspaceRoot": "workspaces",
                  "enableDemoProfile": true,
                  "profiles": [{"id": "demo", "harness": "demo", "account": "Demo"}]
                }
                """);
            await peer.ExecuteCleanupAsync($"CREATE SCHEMA {schema}");
            return peer;
        }
        catch
        {
            await peer.DisposeAsync();
            throw;
        }
    }

    public async Task<string> MakeRepositoryAsync(string name, string? origin = null, bool commit = true)
    {
        var repo = Directory.CreateDirectory(Path.Combine(_fixtures, name)).FullName;
        await GitAsync(["init", "-q"]);
        await File.WriteAllTextAsync(Path.Combine(repo, "README.md"), "# Test company repository\n");
        if (commit)
        {
            await GitAsync(["add", "README.md"]);
            await GitAsync(["-c", "user.name=AI Studio Test", "-c", "user.email=test@example.invalid", "-c",
                "commit.gpgsign=false", "-c", "core.hooksPath=/dev/null", "commit", "-qm", "Initial company context"]);
        }
        if (origin is not null) await GitAsync(["remote", "add", "origin", origin]);
        return repo;

        async Task GitAsync(string[] args)
        {
            var start = new ProcessStartInfo("git") { WorkingDirectory = repo, UseShellExecute = false, RedirectStandardError = true };
            foreach (var arg in args) start.ArgumentList.Add(arg);
            using var child = Process.Start(start) ?? throw new InvalidOperationException("Git did not start.");
            var errors = child.StandardError.ReadToEndAsync();
            await child.WaitForExitAsync();
            if (child.ExitCode != 0) throw new InvalidOperationException(await errors);
        }
    }

    public string TestProviderPath => Path.Combine(_fixtures, "test-providers");

    public async Task ConfigureChatTrackerAsync()
    {
        Directory.CreateDirectory(TestProviderPath);
        var gh = Path.Combine(TestProviderPath, "gh");
        await File.WriteAllTextAsync(gh, """
            #!/bin/sh
            case "$*" in
            "api graphql "*)
                query=$(cat)
                case "$query" in
                *'pullRequest(number:'*)
                    case "$query" in
                        *'"number":8,'*)
                            printf '%s\n' '{"data":{"repository":{"pullRequest":{"number":8,"url":"https://github.com/example/product/pull/8","title":"Delegated design","state":"OPEN","headRefOid":"0123456789abcdef0123456789abcdef01234567","reviewDecision":null,"isDraft":false,"updatedAt":"2026-12-12T23:00:00Z"}}}}'
                            exit 0
                            ;;
                    esac
                    if test -f "$0.pr-updated"; then
                        head=0123456789abcdef0123456789abcdef01234567
                        if test -f "$0.pr-new-head"; then head=abcdef0123456789abcdef0123456789abcdef01; fi
                        printf '%s\n' '{"data":{"repository":{"pullRequest":{"number":7,"url":"https://github.com/example/product/pull/7","title":"Chat design","state":"OPEN","headRefOid":"'"$head"'","reviewDecision":"CHANGES_REQUESTED","isDraft":false,"updatedAt":"2026-12-12T23:02:00Z","comments":{"nodes":[],"pageInfo":{"hasPreviousPage":false}},"reviews":{"nodes":[],"pageInfo":{"hasPreviousPage":false}},"reviewThreads":{"nodes":[{"id":"thread","path":"design.md","line":2,"isResolved":false,"isOutdated":false,"comments":{"nodes":[{"id":"inline","url":"https://github.com/example/product/pull/7#discussion_r1","author":{"login":"reviewer"},"body":"Describe how keyboard navigation works.","updatedAt":"2026-12-12T23:02:00Z","state":"SUBMITTED"}],"pageInfo":{"hasPreviousPage":false}}}],"pageInfo":{"hasPreviousPage":false}}}}}}'
                    else
                        printf '%s\n' '{"data":{"repository":{"pullRequest":{"number":7,"url":"https://github.com/example/product/pull/7","title":"Chat design","state":"OPEN","headRefOid":"0123456789abcdef0123456789abcdef01234567","reviewDecision":null,"isDraft":false,"updatedAt":"2026-12-12T23:00:00Z","comments":{"nodes":[],"pageInfo":{"hasPreviousPage":false}},"reviews":{"nodes":[],"pageInfo":{"hasPreviousPage":false}},"reviewThreads":{"nodes":[],"pageInfo":{"hasPreviousPage":false}}}}}}'
                    fi
                    exit 0
                    ;;
                esac
                case "$query" in *'"states":["OPEN"]'*'"filters":null'*) ;; *) exit 1;; esac
                sleep 2
                printf '%s\n' '{"data":{"repository":{"issues":{"totalCount":246,"edges":[],"pageInfo":{"hasNextPage":false}}}}}'
                ;;
            "issue view https://github.com/example/product/issues/61 "*)
                printf '%s\n' '{"id":"example-61","url":"https://github.com/example/product/issues/61","title":"Delegated issue","body":"Design scope.","state":"OPEN","labels":[],"assignees":[]}'
                ;;
            "issue view https://github.com/example/product/issues/42 "*)
                printf '%s\n' '{"id":"example-42","url":"https://github.com/example/product/issues/42","title":"Test issue","body":"Issue background.","state":"OPEN","labels":[],"assignees":[]}'
                ;;
            "issue view https://github.com/example/product/issues/43 "*)
                revision=abcdef0123456789abcdef0123456789abcdef01
                if test -f "$0.verification-issue-edited"; then revision=0123456789abcdef0123456789abcdef01234567; fi
                printf '%s\n' '{"id":"example-43","url":"https://github.com/example/product/issues/43","title":"Redesign the chat","body":"Verify PR #7 at '"$revision"'.","state":"OPEN","labels":[{"name":"design"}],"assignees":[]}'
                ;;
            "api repos/example/product/pulls?state=all&per_page=25&page=1&head=example%3Adesign-human "*)
                printf '%s\n' '[{"number":7,"html_url":"https://github.com/example/product/pull/7","title":"Chat design","state":"open","head":{"ref":"design-human"},"draft":false}]'
                ;;
            "api repos/example/product/pulls?"*"design-worker"*)
                if test -e "$0.worker-pr"; then
                    printf '%s\n' '[{"number":7,"html_url":"https://github.com/example/product/pull/7","title":"Chat design"}]'
                else
                    printf '%s\n' '[]'
                fi
                ;;
            "api repos/example/product/pulls?"*)
                printf '%s\n' '[]'
                ;;
            "api repos/example/product/pulls/7 "*)
                printf '%s\n' '{"number":7,"html_url":"https://github.com/example/product/pull/7","title":"Chat design","state":"open","head":{"sha":"0123456789abcdef0123456789abcdef01234567"},"user":{"login":"designer"}}'
                ;;
            "api --method PUT repos/example/product/pulls/7/merge "*)
                test "$(cat)" = '{"sha":"0123456789abcdef0123456789abcdef01234567"}' || exit 1
                printf '%s\n' '{"sha":"0123456789abcdef0123456789abcdef01234568","merged":true,"message":"Merged"}'
                ;;
            "api repos/example/product/pulls/7/files?"*)
                printf '%s\n' '[{"filename":"design.md","status":"added","additions":1,"deletions":0,"patch":"@@ +1 @@\n+Design spec"}]'
                ;;
            "api repos/example/product/commits/HEAD "*)
                printf '%s\n' '{"sha":"0123456789abcdef0123456789abcdef01234567"}'
                ;;
            "api repos/example/product/contents/design.md?"*)
                printf '%s\n' '{"encoding":"base64","size":11,"content":"RGVzaWduIHNwZWM="}'
                ;;
            "api user "*)
                printf '%s\n' '{"login":"designer"}'
                ;;
            "api --method POST repos/example/product/pulls/7/reviews "*)
                body=$(cat)
                if test "$body" = '{"commit_id":"0123456789abcdef0123456789abcdef01234567","event":"COMMENT","body":"**Approved by the assigned AI Studio reviewer**\n\nVerified the design."}'; then
                    printf '%s\n' '{"html_url":"https://github.com/example/product/pull/7#pullrequestreview-13","state":"COMMENTED","commit_id":"0123456789abcdef0123456789abcdef01234567"}'
                    exit 0
                fi
                if test "$body" = '{"commit_id":"0123456789abcdef0123456789abcdef01234567","event":"COMMENT","body":"**Changes requested by the AI Studio reviewer**\n\nPublish the existing result."}'; then
                    printf '%s\n' '{"html_url":"https://github.com/example/product/pull/7#pullrequestreview-12","state":"COMMENTED","commit_id":"0123456789abcdef0123456789abcdef01234567"}'
                    exit 0
                fi
                test "$body" = '{"commit_id":"0123456789abcdef0123456789abcdef01234567","event":"COMMENT","body":"**Changes requested by the AI Studio reviewer**\n\nCheck keyboard order."}' || exit 1
                test ! -e "$0.review-submitted" || exit 1
                touch "$0.review-submitted"
                printf '%s\n' '{"html_url":"https://github.com/example/product/pull/7#pullrequestreview-11","state":"COMMENTED","commit_id":"0123456789abcdef0123456789abcdef01234567"}'
                ;;
            "api repos/example/product/pulls/7/requested_reviewers "*)
                printf '%s\n' '{"users":[],"teams":[]}'
                ;;
            "api --method POST repos/example/product/pulls/7/requested_reviewers "*)
                test "$(cat)" = '{"reviewers":["reviewer"]}' || exit 1
                touch "$0.human-review"
                printf '%s\n' '{}'
                ;;
            "api --method POST repos/example/product/pulls "*)
                payload=$(cat)
                case "$payload" in
                *'"head":"design-worker"'*) test ! -e "$0.worker-pr" || exit 1; touch "$0.worker-pr" ;;
                *'"head":"design-human"'*) ;;
                *'"head":"design-delegated"'*)
                    printf '%s\n' '{"number":8,"html_url":"https://github.com/example/product/pull/8","title":"Delegated design"}'
                    exit 0 ;;
                *) exit 1 ;;
                esac
                printf '%s\n' '{"number":7,"html_url":"https://github.com/example/product/pull/7","title":"Chat design"}'
                ;;
            "api --method POST repos/example/product/issues "*)
                payload=$(cat)
                test "$payload" = '{"title":"Redesign the chat","body":"Include a compact layout.","labels":["design"]}' || exit 1
                test ! -e "$0.issue-created" || exit 1
                touch "$0.issue-created"
                printf '%s\n' '{"number":43,"html_url":"https://github.com/example/product/issues/43","title":"Redesign the chat","state":"open","labels":[{"name":"design"}],"assignees":[]}'
                ;;
            "api --method PATCH repos/example/product/issues/42 "*)
                payload=$(cat)
                test "$payload" = '{"state":"closed"}' || exit 1
                printf '%s\n' '{"html_url":"https://github.com/example/product/issues/42","title":"Test issue","state":"closed","labels":[],"assignees":[]}'
                ;;
            *) exit 1 ;;
            esac
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(gh, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        var claude = Path.Combine(TestProviderPath, "claude-chat");
        await File.WriteAllTextAsync(claude, """
            #!/bin/sh
            cat >/dev/null
            case "$*" in *'--output-format stream-json --verbose --include-partial-messages'*) ;; *) exit 1 ;; esac
            printf '%s\n' '{"type":"stream_event","event":{"type":"message_start"}}'
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"thinking_delta","thinking":"private reasoning"}}}'
            printf '%s\n' '{"type":"stream_event","parent_tool_use_id":"nested","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"subagent text"}}}'
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"input_json_delta","partial_json":"raw tool input"}}}'
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"Public answer"}}}'
            sleep 1
            printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":" in progress"}}}'
            sleep 1
            printf '%s\n' '{"type":"result","is_error":false,"result":"Public answer complete."}'
            """);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(claude, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var denied = Path.Combine(TestProviderPath, "claude-denied");
        await File.WriteAllTextAsync(denied, """
            #!/bin/sh
            prompt=$(cat)
            case "$prompt" in
              *'"isRequest":true,"body":"Reject authentication after public output.'*)
                printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_delta","delta":{"type":"text_delta","text":"Partial from primary"}}}'
                sleep 1 ;;
              *'"isRequest":true,"body":"Reject authentication after tool use.'*)
                printf '%s\n' '{"type":"stream_event","event":{"type":"content_block_start","content_block":{"type":"tool_use","name":"mcp__ai_studio__chat_list"}}}' ;;
            esac
            printf '%s\n' '{"type":"assistant","error":"authentication_failed","is_api_error_message":true,"message":{"content":[{"type":"text","text":"Private authentication diagnostic"}]}}'
            printf '%s\n' '{"type":"result","is_error":true,"result":"Failed to authenticate. API Error: 401 Invalid bearer token"}'
            exit 1
            """);
        var finalOnly = Path.Combine(TestProviderPath, "codex-final-only");
        await File.WriteAllTextAsync(finalOnly, """
            #!/bin/sh
            cat >/dev/null
            test "$1" = exec || exit 1
            while [ "$#" -gt 0 ]; do
                if [ "$1" = --output-last-message ]; then
                    printf '%s\n' 'Final-only Codex answer.' > "$2"
                    exit 0
                fi
                shift
            done
            exit 1
            """);
        var codexKey = Path.Combine(TestProviderPath, "codex-key-chat");
        await File.WriteAllTextAsync(codexKey, """
            #!/bin/sh
            test "$1" = app-server && test -z "${CODEX_API_KEY+x}" && test ! -e "$CODEX_HOME/auth.json" || exit 1
            case "$*" in
              *'approval_policy="never"'*'cli_auth_credentials_store="ephemeral"'*) ;;
              *) exit 1 ;;
            esac
            while IFS= read -r message; do
              case "$message" in
                *'"method":"initialize"'*) printf '%s\n' '{"id":1,"result":{}}' ;;
                *'"method":"account/login/start"'*'"type":"apiKey","apiKey":"fixture-codex-key"'*)
                  printf '%s\n' '{"id":4,"result":{"type":"apiKey"}}'
                  logged_in=1 ;;
                *'"method":"thread/start"'*'"sandbox":"read-only","approvalPolicy":"never"'*)
                  test "$logged_in" = 1 || exit 1
                  printf '%s\n' '{"id":2,"result":{"thread":{"id":"thread"},"approvalPolicy":"never","sandbox":{"type":"readOnly","networkAccess":false}}}' ;;
                *'"method":"turn/start"'*)
                  printf '%s\n' '{"id":3,"result":{"turn":{"id":"turn"}}}' \
                    '{"method":"item/started","params":{"threadId":"thread","turnId":"turn","item":{"id":"private","type":"agentMessage","phase":"commentary"}}}' \
                    '{"method":"item/agentMessage/delta","params":{"threadId":"thread","turnId":"turn","itemId":"private","delta":"Private commentary"}}' \
                    '{"method":"item/started","params":{"threadId":"thread","turnId":"turn","item":{"id":"public","type":"agentMessage","phase":"final_answer"}}}' \
                    '{"method":"item/agentMessage/delta","params":{"threadId":"thread","turnId":"turn","itemId":"public","delta":"Public Codex answer"}}'
                  sleep 1
                  printf '%s\n' '{"method":"item/agentMessage/delta","params":{"threadId":"thread","turnId":"turn","itemId":"public","delta":" grows."}}'
                  sleep 1
                  printf '%s\n' '{"method":"item/completed","params":{"threadId":"thread","turnId":"turn","item":{"id":"public","type":"agentMessage","phase":"final_answer","text":"Public Codex answer grows."}}}' \
                    '{"method":"turn/completed","params":{"threadId":"thread","turn":{"id":"turn","status":"completed"}}}' ;;
              esac
            done
            """);
        if (!OperatingSystem.IsWindows())
            foreach (var fixture in new[] { denied, finalOnly, codexKey })
                File.SetUnixFileMode(fixture, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        await File.WriteAllTextAsync(Path.Combine(_fixtures, "relay.json"), JsonSerializer.Serialize(new
        {
            enableDemoProfile = true,
            profiles = new object[]
            {
                new { id = "demo", harness = "demo", account = "Demo" },
                new { id = "claude-chat", harness = "claude", account = "Claude fixture", command = claude },
                new { id = "claude-denied", harness = "claude", account = "Claude denied", command = denied },
                new { id = "codex-final-only", harness = "codex", account = "Codex final-only", command = finalOnly, chatCompletionOnly = true,
                    env = new Dictionary<string, string> { ["CODEX_HOME"] = Path.Combine(_fixtures, "empty-codex-home") } },
                new { id = "codex-no-chat", harness = "codex", account = "Codex without isolated credentials", command = finalOnly,
                    env = new Dictionary<string, string> { ["CODEX_HOME"] = Path.Combine(_fixtures, "empty-codex-home") } },
                new { id = "codex-key-chat", harness = "codex", account = "Codex key fixture", command = codexKey,
                    env = new Dictionary<string, string>
                    {
                        ["CODEX_HOME"] = Path.Combine(_fixtures, "empty-codex-home"),
                        ["CODEX_API_KEY"] = "fixture-codex-key"
                    } },
                new { id = "copilot", harness = "copilot", account = "Unsupported Chat transport" }
            },
            routingProfiles = new[]
            {
                new { id = "fixture-claude-routing", name = "Claude routing fixture", security = "restricted",
                    entries = new[] { new { accountId = "claude-chat", model = "fixture-claude", reservePercent = 0 } } },
                new { id = "fixture-codex-final", name = "Completed answer fixture", security = "restricted",
                    entries = new[] { new { accountId = "codex-final-only", model = "fixture-codex", reservePercent = 0 } } },
                new { id = "fixture-codex-key", name = "Codex API key Chat fixture", security = "restricted",
                    entries = new[]
                    {
                        new { accountId = "codex-no-chat", model = "fixture-codex", reservePercent = 0 },
                        new { accountId = "codex-final-only", model = "fixture-codex", reservePercent = 0 },
                        new { accountId = "codex-key-chat", model = "fixture-codex", reservePercent = 0 }
                    } },
                new { id = "fixture-claude-fallback", name = "Claude fallback fixture", security = "restricted",
                    entries = new[]
                    {
                        new { accountId = "claude-denied", model = "fixture-claude", reservePercent = 0 },
                        new { accountId = "claude-chat", model = "fixture-claude", reservePercent = 0 }
                    } }
            }
        }));
    }

    public async Task CheckPullRequestWatchNowAsync(Guid id)
    {
        await using var connection = new NpgsqlConnection(_cleanupConnection);
        await connection.OpenAsync();
        // _schema is a generated test identifier.
        await using var command = new NpgsqlCommand($"UPDATE {_schema}.pull_request_watches SET next_at=now() WHERE id=$1", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = id });
        await command.ExecuteNonQueryAsync();
    }

    public async Task ConfigureTestAccountsAsync()
    {
        Directory.CreateDirectory(TestProviderPath);
        File.Delete(Path.Combine(_fixtures, "relay.json"));
        await WriteCliAsync("codex", """
            #!/bin/sh
            case "$*" in
            "login") test -d "$CODEX_HOME" && test ! -e "$CODEX_HOME/signed-in" && touch "$CODEX_HOME/signed-in" ;;
            "login status") test -f "$CODEX_HOME/signed-in" ;;
            "app-server --listen stdio://")
                test -f "$CODEX_HOME/signed-in" || exit 1
                while IFS= read -r message; do
                    case "$message" in
                        *'"id":1,'*) printf '%s\n' '{"id":1,"result":{}}' ;;
                        *'"id":2,'*) printf '%s\n' '{"id":2,"result":{"rateLimits":{"primary":{"usedPercent":11,"windowDurationMins":10080}}}}' ;;
                        *'"id":3,'*) printf '%s\n' '{"id":3,"result":{"summary":{"lifetimeTokens":1250}}}' ;;
                    esac
                done
                ;;
            *" exec "*)
                cat >/dev/null
                case "$*" in
                    *"--model fixture-limited"*)
                        printf '%s\n' '{"type":"turn.failed","error":{"codexErrorInfo":"usageLimitExceeded"}}'
                        exit 1 ;;
                esac
                while test "$#" -gt 1; do
                    case "$1" in
                        --sandbox) printf '%s\n' "fixture-sandbox=$2" ;;
                        --model) printf '%s\n' "fixture-model=$2" ;;
                        -c) case "$2" in model_reasoning_effort=*) printf '%s\n' "fixture-effort=$2" ;; esac ;;
                    esac
                    shift
                done
                exit 0
                ;;
            *) exit 1 ;;
            esac
            """);
        await WriteCliAsync("copilot", """
            #!/bin/sh
            test "$*" = "login --device-code" && test -d "$COPILOT_HOME" &&
              test ! -e "$COPILOT_HOME/signed-in" && touch "$COPILOT_HOME/signed-in"
            """);
        await WriteCliAsync("claude", """
            #!/bin/sh
            case "$*" in
            "auth login --claudeai")
              test "$CLAUDE_CONFIG_DIR" = "$CLAUDE_SECURESTORAGE_CONFIG_DIR" || exit 1
              test -d "$CLAUDE_CONFIG_DIR" && test ! -e "$CLAUDE_CONFIG_DIR/signed-in" || exit 1
              printf '%s\n' 'https://claude.ai/oauth/authorize'
              read -r code
              test "$code" = 'test-approval-code' || exit 1
              touch "$CLAUDE_CONFIG_DIR/signed-in"
              ;;
            "auth status")
              if test -f "$CLAUDE_CONFIG_DIR/signed-in"; then
                printf '%s\n' '{"loggedIn":true}'
              else
                printf '%s\n' '{"loggedIn":false}'
              fi
              ;;
            *"--input-format stream-json"*)
              test -f "$CLAUDE_CONFIG_DIR/signed-in" && test "$CLAUDE_CONFIG_DIR" = "$CLAUDE_SECURESTORAGE_CONFIG_DIR" || exit 1
              while IFS= read -r message; do
                  case "$message" in
                      *'"request_id":"initialize"'*) printf '%s\n' '{"type":"control_response","response":{"request_id":"initialize","subtype":"success","response":{}}}' ;;
                      *'"request_id":"get_usage"'*'"skip_behaviors":true'*) printf '%s\n' '{"type":"control_response","response":{"request_id":"get_usage","subtype":"success","response":{"rate_limits_available":true,"rate_limits":{"seven_day":{"utilization":25,"utilization_precise":24.8,"resets_at":"2099-01-01T00:00:00Z"},"model_scoped":[{"display_name":"Fable","utilization":45,"resets_at":"2099-01-01T00:00:00Z"}]}}}}' ;;
                      *) exit 1 ;;
                  esac
              done
              ;;
            *"--print --output-format stream-json"*)
              cat >/dev/null
              reset=$(($(date +%s)+7200))
              case "$*" in
                *"--model fixture-weekly-limit"*)
                  printf '%s\n' "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"rejected\",\"rateLimitType\":\"seven_day\",\"resetsAt\":$reset}}"
                  printf '%s\n' '{"type":"assistant","is_api_error_message":true,"error":"rate_limit"}' '{"type":"result","is_error":true}'
                  exit 1 ;;
              esac
              printf '%s\n' "{\"type\":\"rate_limit_event\",\"rate_limit_info\":{\"status\":\"allowed\",\"rateLimitType\":\"five_hour\",\"utilization\":0.25,\"resetsAt\":$reset}}"
              printf '%s\n' '{"type":"result","result":"Done","usage":{"input_tokens":100,"output_tokens":40,"cache_creation_input_tokens":20,"cache_read_input_tokens":5}}'
              ;;
            *) exit 1 ;;
            esac
            """);

        async Task WriteCliAsync(string name, string script)
        {
            var path = Path.Combine(TestProviderPath, name);
            await File.WriteAllTextAsync(path, script + Environment.NewLine);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        }
    }

    public async Task StartProfileAdvertisementCheckAsync(IEnumerable<string> expected)
    {
        var company = (await CallAsync("/companies", new { name = "Account advertisement" })).Id();
        var ids = expected.ToHashSet();
        for (var attempt = 0; attempt < 160; attempt++)
        {
            var result = await CallAsync($"/companies/{company}");
            if (result.Records("runners").Any(runner => ids.IsSubsetOf(runner.Records("profiles").Select(p => p.Text("id")))))
                return;
            await Task.Delay(100);
        }
        throw Failure("The runner did not advertise the configured profiles.");
    }

    public async Task StartAsync(string? gateway = null, string? gatewayToken = null, string? testProviderPath = null)
    {
        if (_process is not null) throw new InvalidOperationException("Peer already running.");
        var start = new ProcessStartInfo("dotnet")
        {
            WorkingDirectory = _fixtures, UseShellExecute = false,
            RedirectStandardOutput = true, RedirectStandardError = true,
        };
        start.ArgumentList.Add(_assembly);
        start.ArgumentList.Add("--headless");
        start.Environment["BIND_HOST"] = "127.0.0.1";
        start.Environment["PORT"] = Port.ToString(System.Globalization.CultureInfo.InvariantCulture);
        start.Environment["DATABASE_URL"] = _connectionString;
        start.Environment["STUDIO_ADMIN_TOKEN"] = _adminToken;
        start.Environment["STUDIO_CLUSTER_TOKEN"] = _clusterToken;
        start.Environment["STUDIO_PEER_ORIGIN"] = Origin;
        start.Environment["STUDIO_SYNC_UPSTREAM"] = _upstream ?? "";
        start.Environment["STUDIO_LOCAL_RUNNER"] = "1";
        start.Environment["STUDIO_LOCAL_PROFILES"] = Path.Combine(_fixtures, "relay.json");
        start.Environment["STUDIO_PUBLIC_ORIGIN"] = "";
        start.Environment["STUDIO_SERVER_URL"] = "";
        start.Environment["STUDIO_GATEWAY_URL"] = gateway ?? "";
        if (testProviderPath is not null)
            start.Environment["PATH"] = testProviderPath + Path.PathSeparator + start.Environment["PATH"];
        start.Environment["STUDIO_GATEWAY_TRANSPORT"] = gateway is null ? "" : "1";
        start.Environment["STUDIO_GATEWAY_PEER_TOKEN"] = gatewayToken ?? "";
        start.Environment["Logging__LogLevel__Default"] = "Warning";
        _process = Process.Start(start) ?? throw new InvalidOperationException("Could not launch AI Studio.");
        _process.OutputDataReceived += ReadOutput;
        _process.ErrorDataReceived += ReadOutput;
        _process.BeginOutputReadLine();
        _process.BeginErrorReadLine();

        for (var attempt = 0; attempt < 160; attempt++)
        {
            if (_process.HasExited) throw Failure("AI Studio exited before becoming healthy.");
            try
            {
                using var response = await _http.GetAsync(Origin + "/api/health");
                if (response.IsSuccessStatusCode) return;
            }
            catch (HttpRequestException) { }
            await Task.Delay(100);
        }
        throw Failure("AI Studio never became healthy.");
    }

    public async Task StopAsync()
    {
        if (_process is null) return;
        var process = _process;
        _process = null;
        if (!process.HasExited) process.Kill(entireProcessTree: true);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        await process.WaitForExitAsync(deadline.Token);
        process.Dispose();
    }

    public async Task<JsonElement> CallAsync(string path, object? body = null, HttpStatusCode expected = HttpStatusCode.OK,
        string? token = null, HttpMethod? method = null, string? origin = null)
    {
        using var request = new HttpRequestMessage(method ?? (body is null ? HttpMethod.Get : HttpMethod.Post), (origin ?? Origin) + "/api" + path);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token ?? _adminToken);
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await _http.SendAsync(request);
        var content = await response.Content.ReadAsStringAsync();
        if (response.StatusCode != expected)
            throw Failure($"{path} expected {(int)expected} but was {(int)response.StatusCode}. {content}");
        using var data = JsonDocument.Parse(content);
        return data.RootElement.Clone();
    }

    public async Task ExpireConversationLeaseAsync(Guid turn)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "UPDATE conversation_turns SET lease_until=now()-interval '1 second' WHERE id=$1", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = turn });
        await command.ExecuteNonQueryAsync();
    }

    public async Task<Guid> SeedLegacyContextAsync(Guid company, string kind, string title, string body, Guid? agent = null, Guid? team = null)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            INSERT INTO context_entries(company_id,kind,title,body,scope_agent_id,scope_team_id)
            VALUES ($1,$2,$3,$4,$5,$6) RETURNING id
            """, connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = company });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = kind });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = title });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = body });
        command.Parameters.Add(new NpgsqlParameter<Guid?> { TypedValue = agent, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        command.Parameters.Add(new NpgsqlParameter<Guid?> { TypedValue = team, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        return (Guid)(await command.ExecuteScalarAsync())!;
    }

    internal async Task SeedHandledConversationActionsAsync(Guid origin, int count)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand("""
            WITH handled AS (
                INSERT INTO conversation_jobs(origin_turn_id, action, arguments, fingerprint, status)
                SELECT $1,'issue_update',jsonb_build_object('fixture',number),md5('handled-' || number), 'succeeded'
                FROM generate_series(1,$2) number RETURNING id
            )
            INSERT INTO conversation_turns(agent_id,runner_id,profile_id,chat_thread_id,tool_job_id,status)
            SELECT origin.agent_id,origin.runner_id,origin.profile_id,origin.chat_thread_id,handled.id,'succeeded'
            FROM handled CROSS JOIN conversation_turns origin WHERE origin.id=$1
            """, connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = origin });
        command.Parameters.Add(new NpgsqlParameter<int> { TypedValue = count });
        await command.ExecuteNonQueryAsync();
    }

    public async Task<Guid> SeedLegacyAgentAsync(Guid company, string name, string role, Guid? parent = null)
    {
        await using var connection = new NpgsqlConnection(_connectionString);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(
            "INSERT INTO agents(company_id,name,role,parent_id) VALUES ($1,$2,$3,$4) RETURNING id", connection);
        command.Parameters.Add(new NpgsqlParameter<Guid> { TypedValue = company });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = name });
        command.Parameters.Add(new NpgsqlParameter<string> { TypedValue = role });
        command.Parameters.Add(new NpgsqlParameter<Guid?> { TypedValue = parent, NpgsqlDbType = NpgsqlTypes.NpgsqlDbType.Uuid });
        return (Guid)(await command.ExecuteScalarAsync())!;
    }

    public async ValueTask DisposeAsync()
    {
        await StopAsync();
        try { await ExecuteCleanupAsync($"DROP SCHEMA IF EXISTS {_schema} CASCADE"); }
        finally { Directory.Delete(_fixtures, recursive: true); }
    }

    private async Task ExecuteCleanupAsync(string sql)
    {
        await using var connection = new NpgsqlConnection(_cleanupConnection);
        await connection.OpenAsync();
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync();
    }

    private void ReadOutput(object sender, DataReceivedEventArgs args)
    {
        if (args.Data is not null)
            lock (_log) _log.AppendLine(args.Data);
    }

    private InvalidOperationException Failure(string message)
    {
        lock (_log) return new InvalidOperationException($"{message}{Environment.NewLine}{_log}");
    }
}
