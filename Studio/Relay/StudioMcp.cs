using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

namespace AiStudio.Relay;

internal static class StudioMcp
{
    internal const string ChatToolMarkerVariable = "AI_STUDIO_CHAT_TOOL_MARKER";
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(8) };
    private static readonly object Text = new { type = "string" };
    private static readonly object Id = new { type = "string", format = "uuid" };
    private static readonly object AgentIds = new { type = "array", items = Id };
    private static readonly object Reviewer = new
    {
        type = "object", properties = new
        {
            type = new { @enum = new[] { "human", "agent" } },
            id = new { type = "string", description = "Human's GitHub login or standing AI Studio agent UUID." }
        },
        required = new[] { "type", "id" }, additionalProperties = false
    };
    private const string PublishDescription = "Open a GitHub pull request from a pushed branch and request review in one call. After pushing revisions, use the same head branch, base branch, title, and reviewer to request re-review of the new commit on the existing pull request. An agent UUID routes review in AI Studio. A human GitHub login requests review on GitHub and starts a watch. The background result confirms the handoff. Keep review decisions on the pull request.";

    private static readonly ToolDefinition[] Tools =
    [
        new(PullRequestPublication.Action, PublishDescription + " The run supplies the repository. Confirmation returns to the requesting conversation.",
            new { head = Text, @base = Text, title = Text, body = Text, reviewer = Reviewer }, ["head", "base", "title", "reviewer"]),
        new(PullRequestVerification.Action, "Record an independent pass or fail for the exact pull request commit after running the checks. The linked verification issue must name the PR and full commit. Include reproducible evidence and finish the run. The merge tool requires a completed pass for independently staffed implementation work.",
            new { number = new { type = "integer", minimum = 1 }, headCommit = Text, outcome = new { @enum = new[] { "pass", "fail" } }, evidence = Text },
            ["number", "headCommit", "outcome", "evidence"]),
        new("context_index", "Show your organizational assignment, repository aliases, required policy references, and visible context at the pinned company revision. Applicable policies are supplied when the run starts.", new { }, []),
        new("context_search", "Find company knowledge visible to your assignment by keyword. Use context_get with a result ID to read its full text.",
            new { query = Text }, []),
        new("context_get", "Read the full context record and its source by ID.", new { id = Id }, ["id"]),
        new("record_memory", "Save a reusable lesson for your assigned team. Supply teamId if you have multiple teams. Include evidence when available. To update a team memory, supply its memoryId and latest revision.",
            new { title = Text, content = Text, source = Text, memoryId = Id, revision = Text, teamId = Id }, ["title", "content"]),
        new("propose_policy_change", "Request a change to a visible policy. Use its ID from context_index or context_search. Provide the full replacement text and the reason for review.",
            new { policyId = Id, replacement = Text, reason = Text }, ["policyId", "replacement", "reason"]),
        new("request_approval", "Request approval of a business activity using an assigned team's workflow. Supply teamId if you have multiple teams. Provide the activity type, exact subject reference, and evidence.",
            new { kind = Text, title = Text, reference = Text, evidence = Text, teamId = Id }, ["kind", "title"]),
        new("report_blocker", "Record a concrete blocker if you cannot finish this run. Save your work and include what is missing and how to resume. The run will be marked blocked unless you clear the blocker after recovery.",
            new { reason = Text, clear = new { type = "boolean" } }, []),
        new("model_options", "List the current runner profile's allowed models in account priority order, per-account reserves, defaults, and your saved preference.", new { }, []),
        new("model_select", "Set your preferred allowed model or reasoning effort for the next invocation on this runner profile. Call model_options for choices. Use this when explicitly asked or when the task benefits from a different model or effort. The runner still enforces account reserves. Set reset=true to return to profile defaults.", new { model = Text, effort = Text, reset = new { type = "boolean" } }, []),
        new("directory", "List company agents and their IDs for messaging or assigning work.", new { }, []),
        new("inbox", "Read unread messages addressed to the current agent.", new { }, []),
        new("company_directory", "List active people and standing agents in this company. Agent entries include roles, teams, department paths, and reporting relationships. Use the IDs for collaboration and staffing. Temporary execution roles are listed by worker_roles.", new { }, []),
        new("chat_list", "List your agent's group chats and their thread IDs.", new { }, []),
        new("chat_read", "Read messages in a chat you belong to. Pass the returned older cursor as before to read previous messages.",
            new { threadId = Id, before = Id }, ["threadId"]),
        new("chat_start", "Start a chat with people or other agents and post the first message. Use askAgents to request replies from selected agent participants.",
            new { title = Text, body = Text, people = new { type = "array", items = Text }, agents = AgentIds, askAgents = AgentIds },
            ["title", "body"]),
        new("chat_send", "Post a reply in a chat you belong to. Use askAgents to request replies from specific agents in the chat.",
            new { threadId = Id, body = Text, askAgents = AgentIds }, ["threadId", "body"]),
        new("ack", "Mark received inbox messages as read.", new { ids = new { type = "array", items = Id, maxItems = 100 } }, ["ids"]),
        new("messages", "Send a message to an agent or the human operator.", new
        {
            toType = new { @enum = new[] { "agent", "human" } },
            toId = new { type = "string", description = "Agent UUID or the literal operator." }, body = Text
        }, ["toType", "toId", "body"]),
        new("delegate", "Create a child task under the current task. Supply an agent ID to assign it, or omit it to leave it unassigned. The task enters the work list without starting a run.",
            new { title = Text, description = Text, agentId = Id }, ["title"]),
        new("subagents", "Create an agent record that reports to your agent. Give it a name, role, and responsibilities so it can be assigned work separately.",
            new { name = Text, role = Text, responsibilities = Text }, ["name", "role"]),
        new("schedule", "Repeat the current task at an interval in minutes using its current runner and account profile.",
            new { intervalMinutes = new { type = "integer", minimum = 1, maximum = 43200 } }, ["intervalMinutes"])
    ];

    private static readonly object Strings = new { type = "array", items = Text };
    private static readonly object IssueNumber = new { type = "integer", minimum = 1 };
    private static readonly ToolDefinition[] ConversationTools =
    [
        new("issues", "Browse the GitHub work queue in the background. If your work scope is undefined, omit repository, assignee, and labels to search all open issues across the company's connected repositories. An omitted assignee includes issues with or without GitHub assignees. Use mode=count for how many, or mode=list for compact pages. Apply repository, labels, or GitHub assignee only when specified. For the next page, pass the returned cursor unchanged with the same filters. The result will arrive in this chat as a new turn. Return to the conversation while it runs.",
            new { mode = new { @enum = new[] { "count", "list" } }, repository = Text,
                status = new { @enum = new[] { "open", "closed", "all" } }, assignee = Text, labels = Strings,
                cursor = new { type = "object" } }, ["mode"]),
        new("issue_read", "Fetch a GitHub issue by Organization alias or GitHub owner/repository and issue number. Use pr_read for a pull request. The result returns to this chat.",
            new { repository = Text, number = IssueNumber }, ["repository", "number"]),
        new(RepositorySourceRequest.Action, "Inspect source in a connected GitHub repository before planning work. Omit path to list the repository root, or supply a relative file or directory path. For a large file, use find to locate lines, then use startLine and lineCount to read the nearby source. Reads the default branch when commit is omitted. Pass the returned commit to pin later reads to the same revision. The result returns to this chat.",
            new { repository = Text, path = Text, commit = Text, startLine = IssueNumber, lineCount = IssueNumber, find = Text }, ["repository"]),
        new("issue_create", "Create a GitHub issue in a connected repository when the operator requests it. Supply the repository, title, and a Markdown body. Reusing a stable workKey in this chat returns the existing open issue even if its title was rephrased. Choose a key for the deliverable, such as design-3/runner-heartbeat or pr-12/verify-abc123. The result confirms the number and link. Use issue_update to revise it and delegate separately to start execution.",
            new { repository = Text, title = Text, body = Text, workKey = Text, labels = Strings, assignees = Strings }, ["repository", "title"]),
        new("issue_update", "Apply an authorized edit to one GitHub issue in the background. Identify its repository by Organization alias or GitHub owner/repository. Use state=closed to close it or state=open to reopen it. If AI Studio has a tracked run for the issue, closing requires approved work. Labels and assignees are full replacement lists. Omitted fields stay as they were. Read the issue first if needed and wait for confirmation in this chat before claiming success.",
            new { repository = Text, number = IssueNumber, title = Text, body = Text, labels = Strings, assignees = Strings,
                state = new { @enum = new[] { "open", "closed" } } }, ["repository", "number"]),
        new(PullRequestPublication.Action, PublishDescription,
            new { repository = Text, head = Text, @base = Text, title = Text, body = Text, reviewer = Reviewer },
            ["repository", "head", "base", "title", "reviewer"]),
        new("work_status", "Check AI Studio's live execution status for a linked GitHub issue. Returns the owner, latest run state, outcome, and the existing handoff thread if you belong to it. Use this for progress questions and before resuming authorized work. If the operator asks you to continue work on an existing issue, use continue_work with the specific remaining changes. A completed run may report a blocked deliverable. For actual PR publication, use pr_list.",
            new { repository = Text, number = IssueNumber }, ["repository", "number"]),
        new("pr_list", "Find GitHub pull requests when you do not know the PR number. Check this directly to verify publication. The repository can be an Organization alias or GitHub owner/repository. Defaults to open PRs. Use status=all to include closed and merged PRs. Filter by head branch if known and use nextPage when supplied.",
            new { repository = Text, status = new { @enum = new[] { "open", "closed", "all" } }, head = Text, page = IssueNumber }, ["repository"]),
        new("pr_read", "Read a pull request by Organization alias or GitHub owner/repository. Returns its current head, GitHub review decision, any AI Studio decision for that head, comments, and inline review threads. Pass the returned older cursor unchanged to load older notes. Use pr_files to inspect the changes.",
            new { repository = Text, number = IssueNumber, cursor = new { type = "object" } }, ["repository", "number"]),
        new(PullRequestChanges.Files, "Read changed files and bounded diff excerpts for a pull request in the background. The result returns here with the exact head commit. Pass nextPage as page with the same headCommit to continue. Use pr_file_read for full changed text files. Read the diff before reviewing.",
            new { repository = Text, number = IssueNumber, page = IssueNumber, headCommit = Text }, ["repository", "number"]),
        new(PullRequestChanges.FileRead, "Read the contents of a changed text file at the reviewed PR commit. Start with fileIndex and headCommit from pr_files. To continue, pass the returned nextCursor as cursor together with repository and number. The cursor identifies the same file and commit. Binary artifacts can be opened from the pull request.",
            new { repository = Text, number = IssueNumber, fileIndex = IssueNumber, headCommit = Text, cursor = Text },
            ["repository", "number"]),
        new(PullRequestChanges.Review, "Review the exact headCommit from pr_files. The assigned reviewer must differ from the author. A Product Owner can review a PR authored by a separately staffed Engineer. AI Studio records that decision even when a shared GitHub account requires publishing it as a review comment. Changes requested through this tool wake the linked work owner when they are a different standing agent.",
            new { repository = Text, number = IssueNumber, headCommit = Text, decision = new { @enum = new[] { "approve", "request_changes", "comment" } }, body = Text },
            ["repository", "number", "headCommit", "decision", "body"]),
        new(PullRequestChanges.Merge, "Merge an operator-authorized pull request at an independently approved AI Studio head. PRs authored by separately staffed workers also require a completed independent verification pass for that exact commit. GitHub enforces branch rules and rejects a changed head. The result confirms the merge commit.",
            new { repository = Text, number = IssueNumber, headCommit = Text }, ["repository", "number", "headCommit"]),
        new("pr_watch", "Watch one pull request by Organization alias or GitHub owner/repository for review feedback, thread resolutions, new commits, or state changes. Returns its current state and a watch ID. AI Studio checks in the background and wakes you in this conversation when something changes. The watch ends when the pull request closes or merges.",
            new { repository = Text, number = IssueNumber, intervalSeconds = new { type = "integer", minimum = 30, maximum = 3600 } }, ["repository", "number"]),
        new("pr_unwatch", "Stop receiving future changes for a pull request using its watch ID in the same conversation.",
            new { watchId = Id }, ["watchId"]),
        new(WorkContinuation.Action, "Resume an existing tracked GitHub issue when the operator asks you to continue, or from your authorized work handoff. Give the actual remaining changes and verification expected. AI Studio uses the existing owner's runner and workspace checkpoint. Returns the active or newly queued run. Use this for approved follow-up revisions on the same issue.",
            new { repository = Text, number = IssueNumber, objective = Text }, ["repository", "number", "objective"]),
        new(WorkDelegation.Action, "Delegate a GitHub issue to a standing employee or a temporary worker role. Use company_directory for employees or worker_roles for eligible roles and teams. Pass a focused objective and any verification context. For independent testing, delegate a linked verification issue to a Tester with the pull request and exact commit. The result confirms the handoff or run, and completion of temporary work returns to this chat.",
            new { agentId = Id, roleId = Id, teamId = Id, repository = Text, number = IssueNumber,
                objective = Text, context = Text }, ["repository", "number", "objective"]),
        new("worker_roles", "List roles eligible to staff temporary execution workers within your teams, with descriptions, department paths, and role and team IDs for delegate_work or start_subagent.", new { }, []),
        new("start_subagent", "Start a tracked background execution run. Use worker_roles to choose a role appropriate for the work and supply its roleId and teamId. If roleId is omitted, the worker inherits your assignment. Pass a focused objective and relevant context, such as decisions and acceptance criteria. The worker receives its role prompt and team policies. If this works a GitHub issue, include the Organization alias or GitHub owner/repository and the issue number. If this issue already has an active run owned by you, returns that run. If your prior run awaits review, continues its saved work with the same role and team. The run ID returns to the chat.",
            new { title = Text, objective = Text, context = Text, repository = Text, number = IssueNumber, roleId = Id, teamId = Id }, ["title", "objective"]),
        .. Tools.Where(tool => tool.Name is "model_options" or "model_select" or "company_directory" or "chat_list" or "chat_read" or "chat_start" or "chat_send")
    ];

    public static async Task RunAsync()
    {
        var url = Environment.GetEnvironmentVariable(Harness.ToolsUrlVariable);
        var token = Environment.GetEnvironmentVariable(Harness.ToolsTokenVariable);
        var tools = url?.Contains("/api/run-tools/conversation/", StringComparison.Ordinal) == true ? ConversationTools : Tools;
        while (await Console.In.ReadLineAsync() is { } line)
        {
            try
            {
                using var document = JsonDocument.Parse(line);
                var root = document.RootElement;
                if (!root.TryGetProperty("id", out var id)) continue;
                root.TryGetProperty("params", out var parameters);
                var method = GetString(root, "method");
                switch (method)
                {
                    case "initialize":
                        await ReplyAsync(id, new
                        {
                            protocolVersion = GetString(parameters, "protocolVersion") ?? "2025-11-25",
                            capabilities = new { tools = new { } },
                            serverInfo = new { name = "ai-studio", version = "1.0.0" }
                        });
                        break;
                    case "ping":
                        await ReplyAsync(id, new { });
                        break;
                    case "tools/list":
                        await ReplyAsync(id, new
                        {
                            tools = tools.Select(tool => new
                            {
                                name = tool.Name, description = tool.Description,
                                inputSchema = new { type = "object", properties = tool.Properties, required = tool.Required, additionalProperties = false },
                                annotations = new { readOnlyHint = tool.Name is "directory" or "inbox" or "context_index" or "context_search" or "context_get" or
                                    "company_directory" or "chat_list" or "chat_read" or "issues" or "issue_read" or "pr_read" or "pr_list" or RepositorySourceRequest.Action or PullRequestChanges.Files or PullRequestChanges.FileRead or "work_status" or "worker_roles" or "model_options" }
                            })
                        });
                        break;
                    case "tools/call":
                        await ReplyAsync(id, await CallAsync(url, token, tools, parameters));
                        break;
                    default:
                        await ErrorAsync(id, -32601, "Unknown method.");
                        break;
                }
            }
            catch (JsonException)
            {
                await ErrorAsync(null, -32700, "Invalid JSON.");
            }
            catch (InvalidOperationException)
            {
                await ErrorAsync(null, -32600, "Invalid request.");
            }
        }
    }

    private static async Task<object> CallAsync(string? url, string? token, ToolDefinition[] tools, JsonElement parameters)
    {
        var name = GetString(parameters, "name");
        if (name == "chat_directory") name = "company_directory";
        if (name is null || !tools.Any(tool => tool.Name == name)) return Result("Unknown AI Studio tool.", true);
        if (string.IsNullOrWhiteSpace(url) || string.IsNullOrWhiteSpace(token))
            return Result("AI Studio tool credentials are unavailable.", true);
        try
        {
            if (Environment.GetEnvironmentVariable(ChatToolMarkerVariable) is { } marker)
            {
                // Record dispatch before the request can have an effect, even if no result reaches the CLI.
                try { await File.AppendAllTextAsync(marker, "called\n"); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    return Result("AI Studio could not record the tool dispatch.", true);
                }
            }
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{url}/{name}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            var arguments = parameters.TryGetProperty("arguments", out var payload) ? payload.GetRawText() : "{}";
            request.Content = new StringContent(arguments, Encoding.UTF8, "application/json");
            using var response = await Http.SendAsync(request);
            var text = await response.Content.ReadAsStringAsync();
            return Result(string.IsNullOrEmpty(text) ? $"HTTP {(int)response.StatusCode}" : text, !response.IsSuccessStatusCode);
        }
        catch (Exception error) when (error is HttpRequestException or OperationCanceledException or InvalidOperationException)
        {
            return Result($"Could not reach AI Studio: {error.Message}", true);
        }
    }

    private static string? GetString(JsonElement element, string property)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value)
            && value.ValueKind == JsonValueKind.String ? value.GetString() : null;

    private static object Result(string text, bool isError) => new { content = new[] { new { type = "text", text } }, isError };

    private static Task ReplyAsync(JsonElement id, object result)
        => Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }));

    private static Task ErrorAsync(JsonElement? id, int code, string message)
        => Console.Out.WriteLineAsync(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code, message } }));

    private sealed record ToolDefinition(string Name, string Description, object Properties, string[] Required);
}
