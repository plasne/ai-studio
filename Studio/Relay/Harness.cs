using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;

namespace AiStudio.Relay;

internal sealed record HarnessOutcome(string Status, string? Result = null, string? Error = null, bool ChatAccountRejected = false);
internal sealed record RunToolsConnection(string Url, string Token);

internal static class Harness
{
    internal const string ToolsUrlVariable = "AI_STUDIO_RUN_TOOLS_URL";
    internal const string ToolsTokenVariable = "AI_STUDIO_RUN_TOKEN";

    public static (string Prompt, Guid[] IncludedMessages) MakePrompt(RelayRun run, string handoffFile,
        IReadOnlyList<string>? stagedSkills = null, bool sparseCheckout = false)
    {
        var work = run.Work;
        var sections = new List<string>
        {
            "Complete the assignment in this workspace. Push authorized changes, then use pr_create with the requested reviewer to publish a pull request or request re-review of an existing one. Respect repository approval requirements.",
            "For an independent pull request verification assignment, check out the specified commit and call pr_report_verification with your outcome and reproducible evidence before finishing.",
            $"Maintain a short Markdown handoff in {handoffFile}. Update it when progress changes and before finishing. Include current state, checks and results, blockers, and the next action. Link to evidence instead of copying logs. If you cannot complete the assigned deliverable, save the checkpoint and call report_blocker with the concrete cause. Keep credentials out of the handoff."
        };
        if (sparseCheckout)
            sections.Add("This worktree uses sparse checkout. A missing directory may still be tracked. If shell access is available, use `git sparse-checkout list` to inspect the scope and `git sparse-checkout add -- <directory>` to include a required directory before editing it. Otherwise ask the operator to expand the repository's checkout settings.");
        if (stagedSkills is { Count: > 0 })
            sections.Add($"The relay provided temporary company skill folders: {string.Join(", ", stagedSkills)}. Read them as needed and keep them out of commits, work changes, and handoff patches.");
        if (run.Agent is { } agent)
        {
            sections.Add("Call context_index first to confirm your assignment and find required policy references. Follow the policies supplied at session start and escalate conflicts before acting. Use context_search and context_get for relevant background. Verify implementation details in the work repository. Use record_memory for a reusable team lesson and propose_policy_change to request a policy edit.");
            sections.Add("Use directory to find agent IDs, messages to contact agents or the operator, and inbox and ack to read and acknowledge messages. Use request_approval when a workflow requires a decision.");
            sections.Add("Use company_directory and chat_start to start a conversation with people, or chat_list, chat_read, and chat_send to continue an existing group chat.");
            sections.Add($"Agent: {agent.Name} ({agent.Role ?? "agent"})\nResponsibilities: {Excerpt(agent.Responsibilities, 1500)}");
        }
        if (!string.IsNullOrWhiteSpace(work.TrackerUrl))
            sections.Add($"Linked issue: {work.TrackerUrl}");
        sections.Add($"Assignment: {work.Title}\n{Excerpt(work.Description, 4500)}");
        if (!string.IsNullOrWhiteSpace(run.ParentBrief))
            sections.Add($"Brief selected by the parent agent:\n{Excerpt(run.ParentBrief, 10550)}");
        if (!string.IsNullOrWhiteSpace(work.ReviewNote))
            sections.Add($"Human review feedback:\n{Excerpt(work.ReviewNote, 1500)}");
        if (!string.IsNullOrWhiteSpace(run.Checkpoint?.Handoff))
            sections.Add($"Prior handoff:\n{Excerpt(run.Checkpoint.Handoff, 4500)}");

        var builder = new StringBuilder(string.Join("\n\n", sections));
        var included = new List<Guid>();
        foreach (var message in run.Messages ?? [])
        {
            var text = $"\n\nInbox message {message.Id} from {message.FromType}:\n{message.Body}";
            if (builder.Length + text.Length > 14_000) continue;
            builder.Append(text);
            included.Add(message.Id);
        }
        if (included.Count < run.Messages?.Length) builder.Append("\n\nMore unread messages are available through the inbox tool.");
        return (builder.ToString(), included.ToArray());
    }

    public static async Task<HarnessOutcome> ExecuteAsync(ProviderProfile profile, string prompt, string directory,
        Action<string, bool> output, RunToolsConnection? tools, CancellationToken cancellationToken, string? skillPluginDirectory = null,
        string? instructions = null)
    {
        if (cancellationToken.IsCancellationRequested) return new HarnessOutcome("canceled");
        if (profile.Harness == "demo")
        {
            var assignment = prompt.Split('\n').FirstOrDefault(line => line.StartsWith("Assignment: ", StringComparison.Ordinal));
            output($"Demo run started\n{assignment}\n", true);
            try { await Task.Delay(1250, cancellationToken); }
            catch (OperationCanceledException) { return new HarnessOutcome("canceled"); }
            const string result = "Demo completed successfully. This run verified dispatch, output, and completion with a deterministic local harness.";
            output(result + "\n", true);
            return new HarnessOutcome("succeeded", result);
        }

        var (command, flags, readStdin) = profile.Harness switch
        {
            "codex" => ("codex", new[] { "--ask-for-approval", "never", "exec", "--json", "--sandbox",
                profile.SandboxMode ?? ProviderProfile.WorkspaceSandbox, "--skip-git-repo-check", "-" }, true),
            "claude" => ("claude", new[] { "--print", "--output-format", "stream-json", "--verbose",
                "--permission-mode", profile.Security switch { "restricted" => "dontAsk", "full-access" => "bypassPermissions", _ => "acceptEdits" } }, true),
            "copilot" => ("copilot", new[] { "--trust-folder", "--no-ask-user", "--allow-tool=write", "--deny-tool=shell", "--prompt" }, false),
            _ => throw new InvalidOperationException("Unknown agent harness.")
        };
        var info = new ProcessStartInfo(profile.Command ?? command)
        {
            WorkingDirectory = directory, UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false), StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8
        };
        info.Environment.Clear();
        foreach (var (key, value) in profile.Environment) info.Environment[key] = value;
        if (profile.Harness == "claude" && skillPluginDirectory is not null)
        {
            info.ArgumentList.Add("--plugin-dir");
            info.ArgumentList.Add(skillPluginDirectory);
        }
        if (tools is not null)
        {
            foreach (var argument in McpOptions(profile.Harness)) info.ArgumentList.Add(argument);
            if (profile.Harness == "codex")
            {
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add("mcp_servers.ai_studio.tools.pr_create.approval_mode=\"approve\"");
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add("mcp_servers.ai_studio.tools.model_select.approval_mode=\"approve\"");
                foreach (var tool in new[] { "report_blocker", "chat_send", "request_approval", PullRequestVerification.Action })
                {
                    info.ArgumentList.Add("-c");
                    info.ArgumentList.Add($"mcp_servers.ai_studio.tools.{tool}.approval_mode=\"approve\"");
                }
            }
            info.Environment[ToolsUrlVariable] = tools.Url;
            info.Environment[ToolsTokenVariable] = tools.Token;
        }
        DirectoryInfo? instructionDirectory = null;
        if (!string.IsNullOrWhiteSpace(instructions))
        {
            if (profile.Harness == "claude")
            {
                info.ArgumentList.Add("--append-system-prompt");
                info.ArgumentList.Add(instructions);
            }
            else if (profile.Harness == "codex")
            {
                info.ArgumentList.Add("-c");
                info.ArgumentList.Add($"developer_instructions={TomlString(instructions)}");
            }
            else
            {
                instructionDirectory = Directory.CreateTempSubdirectory("ai-studio-instructions-");
            }
        }
        foreach (var flag in ModelRouting.Arguments(profile)) info.ArgumentList.Add(flag);
        if (profile.Harness == "claude" && profile.Security is "restricted" or "workspace" or "full-access")
        {
            if (profile.Security is "restricted" or "workspace")
            {
                info.ArgumentList.Add("--tools");
                info.ArgumentList.Add(profile.Security == "restricted" ? "" : "Read,Grep,Glob,Edit,Write,MultiEdit,Bash");
                info.ArgumentList.Add("--setting-sources");
                info.ArgumentList.Add(profile.Security == "workspace" ? "" : "user");
            }
            if (profile.Security == "restricted") info.ArgumentList.Add("--restricted");
            info.ArgumentList.Add("--settings");
            info.ArgumentList.Add(profile.Security switch
            {
                "workspace" => """{"disableAllHooks":true,"disableClaudeAiConnectors":true,"permissions":{"blockWritesOutsideWorkingDirectories":true},"sandbox":{"enabled":true,"failIfUnavailable":true,"autoAllowBashIfSandboxed":true,"allowUnsandboxedCommands":false}}""",
                "full-access" => """{"sandbox":{"enabled":false}}""",
                _ => """{"disableAllHooks":true,"disableClaudeAiConnectors":true}"""
            });
        }
        // Claude's variadic --mcp-config must be followed by another flag. Those arguments precede the harness flags.
        foreach (var flag in flags) info.ArgumentList.Add(flag);
        if (!readStdin) info.ArgumentList.Add(prompt);

        try
        {
            if (instructionDirectory is not null)
            {
                await File.WriteAllTextAsync(Path.Combine(instructionDirectory.FullName, "AGENTS.md"), instructions!, cancellationToken);
                const string variable = "COPILOT_CUSTOM_INSTRUCTIONS_DIRS";
                info.Environment[variable] = string.Join(',', new[] { instructionDirectory.FullName, info.Environment.TryGetValue(variable, out var existing) ? existing : null }
                    .Where(path => !string.IsNullOrWhiteSpace(path)));
            }
            return await ExecuteProcessAsync(info, readStdin ? prompt : null, output, cancellationToken);
        }
        finally
        {
            instructionDirectory?.Delete(recursive: true);
        }
    }

    internal static string TomlString(string value)
    {
        var builder = new StringBuilder().Append('"');
        foreach (var character in value)
            builder.Append(character switch
            {
                '"' => "\\\"", '\\' => "\\\\", '\n' => "\\n", '\r' => "\\r", '\t' => "\\t",
                _ => char.IsControl(character) ? $"\\u{(int)character:X4}" : character.ToString()
            });
        return builder.Append('"').ToString();
    }

    internal static async Task<HarnessOutcome> ExecuteProcessAsync(ProcessStartInfo info, string? input,
        Action<string, bool> output, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested) return new HarnessOutcome("canceled");
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"Could not start {info.FileName}.");
        using var registration = cancellationToken.Register(() => GitWorkspace.StopProcess(process));
        var stdout = StreamAsync(process.StandardOutput, true, output, cancellationToken);
        var stderr = StreamAsync(process.StandardError, false, output, cancellationToken);
        try
        {
            if (input is not null) await process.StandardInput.WriteAsync(input.AsMemory(), cancellationToken);
            process.StandardInput.Close();
            await process.WaitForExitAsync(cancellationToken);
            await Task.WhenAll(stdout, stderr);
            return cancellationToken.IsCancellationRequested ? new HarnessOutcome("canceled") :
                process.ExitCode == 0 ? new HarnessOutcome("succeeded") :
                new HarnessOutcome("failed", Error: $"Harness exited with code {process.ExitCode}. See run output.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new HarnessOutcome("canceled");
        }
        finally
        {
            GitWorkspace.StopProcess(process);
            try { await Task.WhenAll(stdout, stderr); } catch (OperationCanceledException) { }
        }
    }

    private static async Task StreamAsync(StreamReader reader, bool fromStdout, Action<string, bool> output,
        CancellationToken cancellationToken)
    {
        var buffer = new char[4096];
        int read;
        while ((read = await reader.ReadAsync(buffer, cancellationToken)) > 0)
            output(new string(buffer, 0, read), fromStdout);
    }

    internal static string[] McpOptions(string harness, string? chatToolMarker = null)
    {
        var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Cannot determine the AI Studio executable.");
        var arguments = Path.GetFileNameWithoutExtension(executable) == "dotnet"
            ? new[] { Assembly.GetExecutingAssembly().Location, "mcp" }
            : new[] { "mcp" };

        if (harness == "codex")
        {
            return [
                "-c", $"mcp_servers.ai_studio.command={JsonSerializer.Serialize(executable)}",
                "-c", $"mcp_servers.ai_studio.args={JsonSerializer.Serialize(arguments)}",
                "-c", $"mcp_servers.ai_studio.env_vars={JsonSerializer.Serialize(new[] { ToolsUrlVariable, ToolsTokenVariable })}"
            ];
        }
        if (harness == "claude")
        {
            var env = new Dictionary<string, string> { [ToolsUrlVariable] = "${" + ToolsUrlVariable + "}", [ToolsTokenVariable] = "${" + ToolsTokenVariable + "}" };
            if (chatToolMarker is not null) env[StudioMcp.ChatToolMarkerVariable] = chatToolMarker;
            var config = new { mcpServers = new { ai_studio = new { command = executable, args = arguments, env } } };
            return ["--strict-mcp-config", "--mcp-config", JsonSerializer.Serialize(config), "--allowedTools=mcp__ai_studio"];
        }

        var copilot = new { mcpServers = new { ai_studio = new { command = executable, args = arguments, type = "local", tools = new[] { "*" } } } };
        return ["--disable-builtin-mcps", "--additional-mcp-config", JsonSerializer.Serialize(copilot), "--allow-tool=ai_studio"];
    }

    private static string Excerpt(string? value, int length) => string.IsNullOrEmpty(value) ? ""
        : value.Length <= length ? value : value[..length] + "\n[truncated]";
}
