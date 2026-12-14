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
    private static readonly ToolDefinition[] Tools =
    [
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
        new("directory", "List company agents and their IDs for messaging or assigning work.", new { }, []),
        new("inbox", "Read unread messages addressed to the current agent.", new { }, []),
        new("chat_directory", "Find people and agents to invite to a company chat. Use the returned IDs to start a chat.", new { }, []),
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
        new("issue_read", "Fetch one GitHub issue in the background by repository alias and issue number. The result returns to this chat.",
            new { repository = Text, number = IssueNumber }, ["repository", "number"]),
        new("issue_create", "Create a new GitHub issue in a connected repository when the operator requests it. Supply the repository alias and title, and include a Markdown body with the requested details. Labels and GitHub assignees are optional. This queues creation in the background and returns the issue number and link to this chat when confirmed. Check GitHub before retrying an unconfirmed creation. Creating an issue does not start an execution run.",
            new { repository = Text, title = Text, body = Text, labels = Strings, assignees = Strings }, ["repository", "title"]),
        new("issue_update", "Apply an authorized edit to one GitHub issue in the background. Use state=closed to close it or state=open to reopen it. If AI Studio has a tracked run for the issue, closing requires approved work. Labels and assignees are full replacement lists. Omitted fields stay as they were. Read the issue first if needed and wait for confirmation in this chat before claiming success.",
            new { repository = Text, number = IssueNumber, title = Text, body = Text, labels = Strings, assignees = Strings,
                state = new { @enum = new[] { "open", "closed" } } }, ["repository", "number"]),
        new("worker_roles", "Find the worker roles available to your teams, with the role and team IDs to pass to start_subagent.", new { }, []),
        new("start_subagent", "Start a tracked background execution run. Use worker_roles to choose a role appropriate for the work and supply its roleId and teamId. If roleId is omitted, the worker inherits your assignment. Pass a focused objective and relevant context, such as decisions and acceptance criteria. The worker receives its role prompt and team policies. If this works a GitHub issue, include the repository alias and issue number. The run ID returns to the chat.",
            new { title = Text, objective = Text, context = Text, repository = Text, number = IssueNumber, roleId = Id, teamId = Id }, ["title", "objective"]),
        .. Tools.Where(tool => tool.Name is "chat_directory" or "chat_list" or "chat_read" or "chat_start" or "chat_send")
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
                                    "chat_directory" or "chat_list" or "chat_read" or "issues" or "issue_read" or "worker_roles" }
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
