using System.Diagnostics;
using System.Text.Json;
using static AiStudio.Input;

namespace AiStudio.Relay;

internal static class CodexConversation
{
    private const int MaxRecord = 300_000;
    private const string Failure = "Codex app-server could not complete the conversation. Check the configured CLI and account.";
    private static readonly Lazy<bool> WindowsCredentialLinks = new(CheckCredentialLinks);

    internal static bool SupportsStreaming(ProviderProfile profile) =>
        Credential(profile, "CODEX_API_KEY") is not null ||
        Credential(profile, "CODEX_ACCESS_TOKEN") is not null ||
        AuthFile(profile) is not null;

    private static string? Credential(ProviderProfile profile, string name) =>
        profile.Environment.TryGetValue(name, out var value) && !string.IsNullOrWhiteSpace(value) ? value : null;

    private static string? AuthFile(ProviderProfile profile)
    {
        var windows = OperatingSystem.IsWindows();
        if (!profile.Environment.TryGetValue("CODEX_HOME", out var home) || string.IsNullOrWhiteSpace(home))
        {
            if (!profile.Environment.TryGetValue(windows ? "USERPROFILE" : "HOME", out var userHome) ||
                !Path.IsPathFullyQualified(userHome))
                return null;
            home = Path.Combine(userHome, ".codex");
        }
        if (!Path.IsPathFullyQualified(home)) return null;
        var path = Path.Combine(home, "auth.json");
        return File.Exists(path) && (!windows || WindowsCredentialLinks.Value) ? path : null;
    }

    private static bool CheckCredentialLinks()
    {
        try
        {
            var probe = Directory.CreateTempSubdirectory("ai-studio-codex-link-");
            try
            {
                File.CreateSymbolicLink(Path.Combine(probe.FullName, "link"), Path.Combine(probe.FullName, "target"));
                return true;
            }
            finally { probe.Delete(recursive: true); }
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    internal static async Task<HarnessOutcome> ExecuteAsync(ProcessStartInfo info, ProviderProfile profile,
        string instructions, string prompt, IReadOnlyList<string> imagePaths, Action<string> answer, CancellationToken ct)
    {
        // app-server lacks the exec flags that ignore user config and rules.
        var apiKey = Credential(profile, "CODEX_API_KEY");
        var usesExternalCredentials = apiKey is not null || Credential(profile, "CODEX_ACCESS_TOKEN") is not null;
        try
        {
            var home = Directory.CreateDirectory(Path.Combine(info.WorkingDirectory, "codex-home"));
            if (!usesExternalCredentials)
            {
                if (AuthFile(profile) is not { } authFile) return Failed();
                File.CreateSymbolicLink(Path.Combine(home.FullName, "auth.json"), authFile);
                foreach (var name in new[] { "auth.lock", "auth.json.lock" })
                    File.CreateSymbolicLink(Path.Combine(home.FullName, name), Path.Combine(Path.GetDirectoryName(authFile)!, name));
            }
            info.Environment["CODEX_HOME"] = home.FullName;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Failed();
        }
        if (apiKey is not null)
        {
            info.Environment.Remove("CODEX_API_KEY");
            info.Environment.Remove("CODEX_ACCESS_TOKEN");
        }
        var store = usesExternalCredentials ? "ephemeral" : "file";
        foreach (var argument in new[] { "-c", $"cli_auth_credentials_store=\"{store}\"",
            "--disable", "code_mode", "--disable", "remote_plugin", "--disable", "recommended_plugins" })
            info.ArgumentList.Add(argument);

        ct.ThrowIfCancellationRequested();
        using var process = Process.Start(info) ?? throw new InvalidOperationException(Failure);
        using var cancellation = ct.Register(() => GitWorkspace.StopProcess(process));
        var errorDrain = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
        try
        {
            var output = new CodexAnswer(answer);
            await SendAsync(new { id = 1, method = "initialize", @params = new { clientInfo = new { name = "ai_studio", version = "1" } } });
            var initialized = await ResponseAsync(1);
            if (initialized.ValueKind == JsonValueKind.Undefined) return Failed();
            await SendAsync(new { method = "initialized", @params = new { } });
            if (apiKey is not null)
            {
                // Unlike exec, app-server does not read CODEX_API_KEY as the account login.
                await SendAsync(new { id = 4, method = "account/login/start", @params = new { type = "apiKey", apiKey } });
                if (Text(await ResponseAsync(4), "type") != "apiKey") return Failed();
            }
            await SendAsync(new
            {
                id = 2, method = "thread/start", @params = new
                {
                    cwd = info.WorkingDirectory, ephemeral = true, sandbox = "read-only",
                    approvalPolicy = "never", developerInstructions = instructions
                }
            });
            var thread = await ResponseAsync(2);
            var threadId = Text(thread.Property("thread"), "id");
            var sandbox = thread.Property("sandbox");
            if (threadId is null || Text(thread, "approvalPolicy") != "never" ||
                Text(sandbox, "type") != "readOnly" || sandbox.Property("networkAccess").ValueKind != JsonValueKind.False)
                return Failed();

            await SendAsync(new
            {
                id = 3, method = "turn/start", @params = new
                {
                    threadId, input = new[] { (object)new { type = "text", text = prompt } }
                        .Concat(imagePaths.Select(path => (object)new { type = "localImage", path }))
                }
            });
            var turn = await ResponseAsync(3);
            var turnId = Text(turn.Property("turn"), "id");
            if (turnId is null) return Failed();

            while (await ReadAsync() is { } message)
            {
                var data = message.Property("params");
                if (Text(data, "threadId") != threadId) continue;
                var method = Text(message, "method");
                if (method == "turn/completed" && Text(data.Property("turn"), "id") == turnId)
                    return Text(data.Property("turn"), "status") == "completed"
                        ? new HarnessOutcome("succeeded", output.Result)
                        : Failed();
                if (Text(data, "turnId") == turnId) output.Apply(method, data);
            }
            return Failed();

            async Task SendAsync(object message)
            {
                await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message).AsMemory(), ct);
                await process.StandardInput.FlushAsync(ct);
            }

            async Task<JsonElement> ResponseAsync(int id)
            {
                while (await ReadAsync() is { } message)
                {
                    if (message.Property("id") is { ValueKind: JsonValueKind.Number } value && value.GetInt32() == id)
                        return message.Property("result");
                }
                return default;
            }

            async Task<JsonElement?> ReadAsync()
            {
                while (await process.StandardOutput.ReadLineAsync(ct) is { } line)
                {
                    if (line.Length > MaxRecord) continue;
                    using var document = JsonDocument.Parse(line);
                    var message = document.RootElement;
                    if (message.Property("id").ValueKind != JsonValueKind.Undefined && Text(message, "method") is not null)
                        throw new InvalidDataException("Interactive requests are disabled for conversations.");
                    return message.Clone();
                }
                return null;
            }
        }
        catch (Exception error) when (ct.IsCancellationRequested && error is OperationCanceledException or IOException)
        {
            return new HarnessOutcome("canceled");
        }
        catch (Exception error) when (error is IOException or JsonException or InvalidOperationException)
        {
            return Failed();
        }
        finally
        {
            GitWorkspace.StopProcess(process);
            await process.WaitForExitAsync(CancellationToken.None);
            await errorDrain;
        }
    }

    private static HarnessOutcome Failed() => new("failed", Error: Failure);

    private static string? Text(JsonElement element, string key) =>
        element.Property(key) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;

    private sealed class CodexAnswer(Action<string> answer)
    {
        private readonly PublicConversationText partial = new(answer);
        private readonly HashSet<string> started = new(StringComparer.Ordinal);
        private string? current;
        public string? Result { get; private set; }

        public void Apply(string? method, JsonElement data)
        {
            var item = data.Property("item");
            var phase = Text(item, "phase");
            var itemId = Text(item, "id");
            if (method == "item/agentMessage/delta")
            {
                if (current is not null && Text(data, "itemId") == current) partial.Append(Text(data, "delta"));
                return;
            }
            if (Text(item, "type") != "agentMessage" || itemId is null) return;
            if (method == "item/started" && started.Add(itemId) && phase is "partial_answer" or "final_answer")
            {
                current = itemId;
                partial.Clear();
            }
            if (method == "item/completed")
            {
                if (current == itemId) current = null;
                if (phase is "final_answer" or "partial_answer" or null)
                    Result = Text(item, "text");
            }
        }
    }
}
