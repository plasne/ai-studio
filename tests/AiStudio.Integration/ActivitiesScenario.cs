using System.Net;
using System.Text.Json;

internal static class ActivitiesScenario
{
    public static async Task RunAsync(Peer leader, Peer follower, string? approvalOrigin = null)
    {
        var companyId = (await leader.CallAsync("/companies", new { name = "Activity integration" })).Id();
        var company = $"/companies/{companyId}";
        var checkout = await leader.MakeRepositoryAsync($"activity-{companyId:N}");
        await leader.CallAsync(company + "/context-repository", new { path = checkout });
        var organization = company + "/organization";
        var department = (await leader.CallAsync(organization + "/departments", new { name = "Operations" })).Id();
        var team = (await leader.CallAsync(organization + "/teams", new { name = "Services", departmentId = department })).Id();
        var approverRole = (await leader.CallAsync(organization + "/roles", new { name = "Control reviewer", departmentId = department })).Id();
        var workerRole = (await leader.CallAsync(organization + "/roles", new { name = "Delivery engineer", departmentId = department })).Id();
        var worker = (await leader.CallAsync(company + "/agents", new { name = "Delivery engineer", teamId = team, roleId = workerRole })).Id();
        var approver = (await leader.CallAsync(company + "/activity-people", new { name = "Authorized reviewer", teamId = team, roleId = approverRole })).Text("token");
        var wrongRole = (await leader.CallAsync(company + "/activity-people", new { name = "Unassigned reviewer", teamId = team, roleId = workerRole })).Text("token");
        Require(approver != wrongRole, "Each human role assignment receives a distinct credential.");
        await leader.CallAsync("/approvals", expected: HttpStatusCode.Unauthorized);
        await leader.CallAsync("/approvals", expected: HttpStatusCode.Unauthorized, token: "invalid-reviewer-token");

        await GenericRequestAsync(leader, follower, company, team, approverRole, approver, wrongRole, worker, approvalOrigin);
        await OverlongRunAndPolicyAsync(leader, company, team, approverRole, approver, worker);
        Console.WriteLine("PASS: generic activities, revision-bound approvals, overdue alerts, and approved policy application.");
    }

    private static async Task GenericRequestAsync(Peer leader, Peer follower, string company, Guid team,
        Guid approverRole, string approver, string wrongRole, Guid worker, string? approvalOrigin)
    {
        var workCount = (await leader.CallAsync(company)).Records("work").Count();
        await leader.CallAsync(company + "/activity-workflows", new
        {
            name = "Purchase over limit", kind = "purchase-request", teamId = team,
            steps = new object[]
            {
                new { type = "check", key = "quote", label = "Quote attached" },
                new { type = "approval", roleId = approverRole, label = "Control signoff" },
            },
        });
        var completedWatcher = (await leader.CallAsync(company + "/activity-watchers", new
        {
            name = "Purchase completed", kind = "purchase-request", teamId = team, trigger = "event", eventType = "completed",
        })).Id();
        var taskWatcher = (await leader.CallAsync(company + "/activity-watchers", new
        {
            name = "Purchase follow-up", kind = "purchase-request", teamId = team, trigger = "event", eventType = "completed",
            action = "create-task", agentId = worker,
        })).Id();
        var activityId = (await leader.CallAsync(company + "/activities", new
        {
            kind = "purchase-request", title = "Replace staging equipment", teamId = team,
            reference = "fixture purchase request", evidence = "Quote pending", checks = new { quote = false },
        })).Id();
        var activityPath = company + $"/activities/{activityId:D}";
        Require(!await ScopeContainsAsync(leader, activityId, approver), "The check must pass before requesting approval.");
        await leader.CallAsync(activityPath + "/transition", new { action = "start" }, expected: HttpStatusCode.Conflict);
        await leader.CallAsync(activityPath + "/transition", new
        {
            action = "revise", reference = "fixture purchase quote", evidence = "Initial quote v1",
            checks = new { quote = true },
        });
        await leader.CallAsync(activityPath + "/transition", new { action = "start" }, expected: HttpStatusCode.Conflict);
        var original = await ApprovalAsync(leader, activityId, approver, approvalOrigin);
        Require(!await ScopeContainsAsync(leader, activityId, wrongRole), "The wrong role has no view of this approval.");
        await DecisionAsync(leader, activityId, original, wrongRole, HttpStatusCode.Forbidden);
        await DecisionAsync(leader, activityId, original, "invalid-reviewer-token", HttpStatusCode.Unauthorized);

        await leader.CallAsync(activityPath + "/transition", new
        {
            action = "revise", reference = "updated purchase quote", evidence = "Updated supplier terms v2",
            checks = new { quote = true },
        });
        var revised = await ApprovalAsync(leader, activityId, approver, approvalOrigin);
        Require(revised.Revision > original.Revision, "Revising an activity creates a new evidence revision.");
        await DecisionAsync(leader, activityId, original, approver, HttpStatusCode.Conflict);
        await DecisionAsync(leader, activityId, revised, approver, origin: approvalOrigin);
        Require(!await ScopeContainsAsync(leader, activityId, approver), "The current approval consumes the pending decision.");
        var after = await leader.CallAsync(activityPath);
        Require(after.GetProperty("activity").Text("status") == "ready" && after.Records("decisions").Count() == 1,
            "Only the valid decision is recorded and the approved activity becomes ready.");
        await leader.CallAsync(activityPath + "/transition", new { action = "start" });
        Require((await leader.CallAsync(company)).Records("work").Count() == workCount,
            "A generic purchase workflow does not need an engineering work item.");
        await leader.CallAsync(activityPath + "/transition", new { action = "succeed" });
        var completedAlert = await UntilAsync("The completion event watcher did not alert.", async () =>
            (await leader.CallAsync(company + "/activity-alerts")).EnumerateArray()
                .FirstOrDefault(row => row.Id("watcherId") == completedWatcher && row.Id("activityId") == activityId));
        Require(completedAlert.Text("eventType") == "completed" &&
            (await leader.CallAsync(company)).Records("messages").Count(row => row.Id() == completedAlert.Id()) == 1,
            "A completion event creates one durable alert and operator message.");
        var taskAlert = await UntilAsync("The create-task watcher did not attach its follow-up work.", async () =>
            (await leader.CallAsync(company + "/activity-alerts")).EnumerateArray().FirstOrDefault(row =>
                row.Id("watcherId") == taskWatcher && row.Id("activityId") == activityId &&
                row.GetProperty("followUpWorkId").ValueKind == JsonValueKind.String));
        var taskId = taskAlert.Id("followUpWorkId");
        var task = (await leader.CallAsync($"/work/{taskId:D}")).GetProperty("work");
        Require(task.Text("kind") == "task" && task.Id("agentId") == worker &&
            task.Text("description").Contains(activityId.ToString("D"), StringComparison.Ordinal),
            "The watcher links an assigned follow-up task and its originating activity.");

        var replicated = await UntilAsync("The follower did not receive the signed activity.", async () =>
        {
            var rows = (await follower.CallAsync("/companies")).EnumerateArray();
            if (!rows.Any(row => company.EndsWith(row.Id().ToString("D"), StringComparison.Ordinal))) return default;
            var activities = await follower.CallAsync(company + "/activities");
            return activities.EnumerateArray().Any(row => row.Id() == activityId && row.Text("status") == "succeeded")
                ? activities : default;
        });
        Require(replicated.EnumerateArray().Any(row => row.Id() == activityId), "The generic activity reaches the follower.");
        var completedAlerts = await leader.CallAsync(company + "/activity-alerts");
        Require(completedAlerts.EnumerateArray().Count(row => row.Id("watcherId") == completedWatcher &&
            row.Id("activityId") == activityId) == 1, "Repeated watcher evaluations do not duplicate a completion alert.");
        await Task.Delay(TimeSpan.FromSeconds(3));
        var tasks = (await leader.CallAsync(company)).Records("work").ToArray();
        Require(tasks.Length == workCount + 1 && tasks.Count(row => row.Id() == taskId) == 1,
            "Repeated watcher evaluations do not duplicate the linked follow-up task.");
    }

    private static async Task OverlongRunAndPolicyAsync(Peer leader, string company, Guid team,
        Guid approverRole, string approver, Guid worker)
    {
        var policy = (await leader.CallAsync(company + "/context", new
        {
            kind = "policy", title = "Shipping policy", body = "Release using the current checklist.", scopeTeamId = team,
        })).Id();
        await leader.CallAsync(company + "/activity-workflows", new
        {
            name = "Review company policy", kind = "policy-change", teamId = team,
            steps = new[] { new { type = "approval", roleId = approverRole, label = "Review proposed policy" } },
        });
        await leader.CallAsync(company + "/activity-workflows", new
        {
            name = "Confirm supplier exception", kind = "supplier-exception", teamId = team,
            steps = new[] { new { type = "approval", roleId = approverRole, label = "Review exception" } },
        });
        var watcher = (await leader.CallAsync(company + "/activity-watchers", new
        {
            name = "Overlong run", kind = "run", teamId = team, trigger = "overdue", seconds = 1,
        })).Id();

        var runner = await leader.CallAsync(company + "/runners", new { name = "Manual activity runner" });
        var runnerToken = runner.Text("token");
        var roleProfile = "manual";
        await leader.CallAsync("/relay/heartbeat", new
        {
            profiles = new[] { new { id = roleProfile, harness = "demo", account = "Demo" } },
            repositories = Array.Empty<string>(),
        }, token: runnerToken);
        var workId = (await leader.CallAsync(company + "/work", new { title = "Exercise an overlong run", agentId = worker })).Id();
        await leader.CallAsync($"/work/{workId:D}/run", new { runnerId = runner.Id(), profileId = roleProfile });
        var run = (await leader.CallAsync("/relay/claim", new { }, token: runnerToken)).GetProperty("run");
        Require(run.Id("workId") == workId, "The intended run is kept active for the watcher.");
        var leaseToken = run.Text("leaseToken");
        var alertPath = company + "/activity-alerts";
        var alert = await UntilAsync("The overlong-run watcher did not emit an alert.", async () =>
        {
            var alerts = await leader.CallAsync(alertPath);
            return alerts.EnumerateArray().FirstOrDefault(row => row.Id("watcherId") == watcher);
        });
        var alertedActivity = (await leader.CallAsync(company + $"/activities/{alert.Id("activityId"):D}")).GetProperty("activity");
        Require(alertedActivity.Text("kind") == "run" && alertedActivity.Text("status") == "running" &&
            alert.Text("trigger") == "overdue" && alert.GetProperty("evidence").GetProperty("thresholdSeconds").GetInt32() == 1,
            "The overdue watcher cites its duration threshold and leaves the tracked run active.");
        await Task.Delay(TimeSpan.FromSeconds(3));
        var repeated = await leader.CallAsync(alertPath);
        Require(repeated.EnumerateArray().Count(row => row.Id("watcherId") == watcher &&
            row.Id("activityId") == alert.Id("activityId")) == 1, "A watcher emits only one overdue alert for an activity revision.");

        var requested = await leader.CallAsync($"/run-tools/{run.Id():D}/request_approval", new
        {
            kind = "supplier-exception", title = "Authorize an alternate supplier", evidence = "The approved supplier is unavailable.",
        }, token: leaseToken);
        var requestActivity = requested.TryGetProperty("activity", out var envelope) ? envelope : requested;
        Require(requestActivity.Text("kind") == "supplier-exception" && requestActivity.Text("status") == "awaiting_approval",
            "An assigned worker can request a generic approval using its team's configured workflow.");
        await DecisionAsync(leader, requestActivity.Id(), await ApprovalAsync(leader, requestActivity.Id(), approver), approver);

        const string replacement = "Attach the verified release report before requesting shipment.";
        var proposal = await leader.CallAsync($"/run-tools/{run.Id():D}/propose_policy_change", new
        {
            policyId = policy, replacement, reason = "The run captured a missing review artifact.",
        }, token: leaseToken);
        var policyActivity = proposal.Id("activityId");
        var proposalPath = company + $"/context-proposals/{proposal.Id():D}";
        await leader.CallAsync(proposalPath, new { decision = "apply" }, expected: HttpStatusCode.Conflict);
        Require((await leader.CallAsync(company + $"/context/{policy:D}")).Text("body") == "Release using the current checklist.",
            "The policy stays unchanged while its activity awaits approval.");

        var approval = await ApprovalAsync(leader, policyActivity, approver);
        await DecisionAsync(leader, policyActivity, approval, approver);
        Require((await leader.CallAsync(company + $"/context/{policy:D}")).Text("body") == "Release using the current checklist.",
            "Recording an approval alone does not apply the bound policy change.");
        var applied = await leader.CallAsync(proposalPath, new { decision = "apply" });
        Require(applied.Text("status") == "applied" &&
            (await leader.CallAsync(company + $"/context/{policy:D}")).Text("body") == replacement,
            "After approval the proposal updates its bound policy.");

        var staleProposal = await leader.CallAsync($"/run-tools/{run.Id():D}/propose_policy_change", new
        {
            policyId = policy, replacement = "Attach an additional signoff.", reason = "A second change to review.",
        }, token: leaseToken);
        var staleActivity = staleProposal.Id("activityId");
        await DecisionAsync(leader, staleActivity, await ApprovalAsync(leader, staleActivity, approver), approver);
        var contextPath = company + $"/context/{policy:D}";
        await leader.CallAsync(contextPath, new
        {
            title = "Shipping policy", kind = "policy", body = "The policy changed after the proposed revision.", scopeTeamId = team,
        }, method: HttpMethod.Patch);
        await leader.CallAsync(company + $"/context-proposals/{staleProposal.Id():D}",
            new { decision = "apply" }, expected: HttpStatusCode.Conflict);
        Require((await leader.CallAsync(contextPath)).Text("body") == "The policy changed after the proposed revision.",
            "Even an approved proposal cannot apply to changed policy evidence.");

        await leader.CallAsync($"/relay/runs/{run.Id():D}/finish", new { leaseToken, status = "succeeded" }, token: runnerToken);
    }

    private static async Task<bool> ScopeContainsAsync(Peer leader, Guid activity, string token) =>
        (await leader.CallAsync("/approvals", token: token)).EnumerateArray()
            .Any(row => row.GetProperty("activity").Id() == activity);

    private static async Task<PendingApproval> ApprovalAsync(Peer leader, Guid activity, string token, string? origin = null)
    {
        var match = await UntilAsync($"The assigned reviewer never received activity {activity:D}.", async () =>
            (await leader.CallAsync("/approvals", token: token, origin: origin)).EnumerateArray()
                .FirstOrDefault(row => row.GetProperty("activity").Id() == activity));
        var activityRecord = match.GetProperty("activity");
        var step = match.GetProperty("step");
        var stepId = step.TryGetProperty("id", out var id) ? id.GetString() : step.Text("stepId");
        return new(stepId ?? throw new InvalidOperationException("The approval step has no identity."),
            activityRecord.GetProperty("revision").GetInt32());
    }

    private static Task<JsonElement> DecisionAsync(Peer leader, Guid activity, PendingApproval approval, string token,
        HttpStatusCode expected = HttpStatusCode.OK, string? origin = null) =>
        leader.CallAsync($"/approvals/{activity:D}", new
        {
            stepId = approval.StepId,
            revision = approval.Revision,
            decision = "approve",
            note = "Verified by integration test.",
        }, expected: expected, token: token, origin: origin);

    private static async Task<JsonElement> UntilAsync(string failure, Func<Task<JsonElement>> capture)
    {
        for (var attempt = 0; attempt < 160; attempt++)
        {
            var value = await capture();
            if (value.ValueKind != JsonValueKind.Undefined) return value;
            await Task.Delay(100);
        }
        throw new InvalidOperationException(failure);
    }

    private static void Require(bool valid, string message)
    {
        if (!valid) throw new InvalidOperationException(message);
    }

    private sealed record PendingApproval(string StepId, int Revision);
}
