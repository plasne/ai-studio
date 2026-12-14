using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace AiStudio.Relay;

internal sealed record RelayRun(Guid Id, Guid LeaseToken, string ProfileId, RelayWork Work,
    RelayAgent? Agent, RelayCheckpoint? Checkpoint, RelayMessage[]? Messages, RelayRepository? CompanyRepository = null,
    string? Instructions = null, string[]? SparsePaths = null, string? ParentBrief = null, Guid? RunnerId = null);
internal sealed record RelayRepository(string Alias, string? Revision, string[]? SkillDirectories = null);
internal sealed record RelayWork(string Title, string? Description, string? Repository, string? ReviewNote, string? TrackerUrl = null);
internal sealed record RelayAgent(string Name, string? Role, string? Responsibilities, JsonElement? ModelPreferences = null);
internal sealed record RelayMessage(Guid Id, string FromType, string Body);
internal sealed record RelayCheckpoint(string Handoff, string? Workspace, string? Repository, string? BaseCommit,
    string? Patch, string? PatchUnavailable, DateTimeOffset? CreatedAt,
    string? CompanyRepository = null, string? CompanyBaseCommit = null, string[]? SparsePaths = null);

public static class RelayWorker
{
    private static JsonElement? Preference(RelayAgent? agent, Guid? runnerId, string profileId) =>
        runnerId is Guid runner ? agent?.ModelPreferences?.Property(ModelPreferenceTool.Key(runner, profileId)) : null;

    private static readonly TimeSpan RetryInterval = TimeSpan.FromMilliseconds(2500);
    private static readonly TimeSpan ClaimFallbackInterval = TimeSpan.FromSeconds(15);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
        { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = TimeSpan.FromSeconds(7) };
    private static readonly HttpClient EventHttp = new(new HttpClientHandler { AllowAutoRedirect = false })
        { Timeout = Timeout.InfiniteTimeSpan };

    public static async Task RunConnectedAsync(string serverOrigin, string profilePath, CancellationToken cancellationToken)
        => await RunAsync(serverOrigin, await RelayConfigFile.ReadTokenAsync(profilePath, cancellationToken),
            profilePath, cancellationToken, publishProviderUsage: true);

    public static async Task RunAsync(string serverOrigin, string token, string? profilePath, CancellationToken cancellationToken, bool publishProviderUsage = false)
    {
        var server = ValidateOrigin(serverOrigin);
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Relay token is missing.");
        var connection = new RelayConnection(server, token);
        var configFile = new RelayConfigFile(profilePath);
        RelayConfig? current = null;
        var claimLanes = false;
        IReadOnlyDictionary<ProviderProfile, LocalAccounts.ProviderUsage?> providerUsage =
            new Dictionary<ProviderProfile, LocalAccounts.ProviderUsage?>();

        async Task ReadUsageAsync(CancellationToken ct)
        {
            var accounts = Volatile.Read(ref current)?.Profiles.Values.Where(account => account.Harness is "codex" or "claude").ToArray() ?? [];
            var readings = new Dictionary<ProviderProfile, LocalAccounts.ProviderUsage?>();
            foreach (var account in accounts)
                readings[account] = account.Harness == "claude" ? await LocalAccounts.ReadClaudeUsageAsync(account, ct)
                    : await LocalAccounts.ReadCodexUsageAsync(account, ct);
            Volatile.Write(ref providerUsage, readings);
        }

        async Task HeartbeatAsync()
        {
            var config = await configFile.LoadAsync(cancellationToken);
            var reply = await connection.PostAsync("/heartbeat", new
            {
                profiles = config.Profiles.Values.Select(p => (object)new {
                    p.Id, p.Harness, p.Account, p.SandboxMode, p.NativeChatImages, chatReplyMode = ConversationHarness.ReplyMode(p),
                    usage = Volatile.Read(ref providerUsage).GetValueOrDefault(p)
                        ?? (p.Harness == "claude" ? ModelRouting.ObservedClaudeUsage(p) : null)
                })
                    .Concat(config.RoutingProfiles.Values.Select(p =>
                    {
                        var mode = ModelRouting.ConversationReplyMode(config, p);
                        return (object)new
                        {
                            p.Id, harness = "routing", account = p.Name, p.Security, p.DefaultEffort,
                            chatReplyMode = mode,
                            nativeChatImages = mode != "unsupported" && p.Entries.Select(e => config.Profiles[e.AccountId])
                                .Any(account => account.NativeChatImages && ConversationHarness.ReplyMode(account) == mode),
                            supportsConversation = mode != "unsupported",
                            choices = p.Entries.Select(e => new
                            {
                                e.Model, e.AccountId, account = config.Profiles[e.AccountId].Account,
                                harness = config.Profiles[e.AccountId].Harness, e.Effort, e.ReservePercent
                            })
                        };
                    })),
                repositories = config.Repositories.Keys,
            }, cancellationToken);
            if (current is null && reply.Property("previousUsage").ValueKind == JsonValueKind.Object)
                foreach (var snapshot in reply.Property("previousUsage").EnumerateObject())
                    if (config.Profiles.TryGetValue(snapshot.Name, out var account) && account.Harness == "claude"
                        && snapshot.Value.Deserialize<LocalAccounts.ProviderUsage>(Json) is { } usage)
                        ModelRouting.RestoreClaudeUsage(account, usage);
            claimLanes = reply.TryGetProperty("claimLanes", out var lanes) && lanes.ValueKind == JsonValueKind.True;
            Volatile.Write(ref current, config);
        }

        while (!cancellationToken.IsCancellationRequested && current is null)
        {
            try { await HeartbeatAsync(); }
            catch (Exception error) when (!IsUnauthorized(error) && !cancellationToken.IsCancellationRequested)
            {
                Console.Error.WriteLine(error.Message);
                await Task.Delay(RetryInterval, cancellationToken);
            }
        }

        using var stop = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var workSlots = int.TryParse(Environment.GetEnvironmentVariable("STUDIO_RELAY_WORK_SLOTS"), out var configuredSlots)
            ? Math.Clamp(configuredSlots, 1, 4) : 1;
        var chatSlots = int.TryParse(Environment.GetEnvironmentVariable("STUDIO_RELAY_CHAT_SLOTS"), out var configuredChatSlots)
            ? Math.Clamp(configuredChatSlots, 1, 4) : 1;
        var heartbeatLoop = RepeatAsync(TimeSpan.FromSeconds(10),
            () => WarnOnErrorAsync(HeartbeatAsync, stop.Token), stop.Token);
        var usageLoop = publishProviderUsage ? RepeatAsync(TimeSpan.FromSeconds(60),
            () => WarnOnErrorAsync(() => ReadUsageAsync(stop.Token), stop.Token), stop.Token) : Task.CompletedTask;
        var workWakes = Enumerable.Range(0, workSlots).Select(_ => CreateWakeChannel()).ToArray();
        var chatWakes = Enumerable.Range(0, chatSlots).Select(_ => CreateWakeChannel()).ToArray();
        var wakeLoop = connection.ListenForWakeAsync(() =>
        {
            foreach (var wakes in workWakes) wakes.Writer.TryWrite(true);
            foreach (var wakes in chatWakes) wakes.Writer.TryWrite(true);
        }, stop.Token);
        Console.WriteLine($"AI Studio relay connected to {server}.");

        async Task ConsumeAsync(string? lane, ChannelReader<bool> wakes)
        {
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        var response = await connection.PostAsync("/claim", new { lane }, stop.Token);
                        var claim = response.Deserialize<Claim>(Json);
                        var config = Volatile.Read(ref current);
                        if (lane != "chat" && claim?.Run is { } run && config is not null)
                        {
                            Console.WriteLine($"Claimed run {run.Id:D} for {run.ProfileId}.");
                            await ExecuteAsync(connection, config, run, stop.Token);
                            continue;
                        }
                        if (lane != "work" && claim?.Conversation is { } conversation && config is not null)
                        {
                            await ExecuteConversationAsync(connection, config, conversation, stop.Token);
                            continue;
                        }
                    }
                    catch (Exception error) when (!IsUnauthorized(error) && !stop.IsCancellationRequested)
                    {
                        Console.Error.WriteLine(error.Message);
                    }
                    await WaitForWakeAsync(wakes, stop.Token);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        if (!claimLanes)
        {
            try { await ConsumeAsync(null, workWakes[0].Reader); }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(heartbeatLoop, wakeLoop, usageLoop);
            }
            return;
        }
        var claimLoops = workWakes.Select(wakes => ConsumeAsync("work", wakes.Reader))
            .Concat(chatWakes.Select(wakes => ConsumeAsync("chat", wakes.Reader))).ToArray();
        try
        {
            await await Task.WhenAny(claimLoops);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(claimLoops.Concat([heartbeatLoop, wakeLoop, usageLoop]));
        }
    }

    private static Channel<bool> CreateWakeChannel() => Channel.CreateBounded<bool>(new BoundedChannelOptions(1)
    {
        SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.DropWrite
    });

    private static async Task WaitForWakeAsync(ChannelReader<bool> wakes, CancellationToken stop)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stop);
        timeout.CancelAfter(ClaimFallbackInterval);
        try
        {
            await wakes.ReadAsync(timeout.Token);
        }
        catch (OperationCanceledException) when (!stop.IsCancellationRequested) { }
    }

    public static Task RunMcpAsync() => StudioMcp.RunAsync();

    private static async Task ExecuteConversationAsync(RelayConnection connection, RelayConfig config,
        RelayConversation conversation, CancellationToken shutdownToken)
    {
        if (conversation.Id == Guid.Empty || conversation.LeaseToken == Guid.Empty)
            throw new InvalidOperationException("Invalid conversation credentials.");
        var route = $"/conversations/{conversation.Id:D}";
        using var lease = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, lease.Token);
        using var renewing = new CancellationTokenSource();
        using var publishing = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        string? latestAnswer = null;
        string? publishedAnswer = null;
        string? attemptedAnswer = null;
        var revision = 0;

        async Task PublishAsync(CancellationToken stop)
        {
            var text = Volatile.Read(ref latestAnswer);
            if (text is null || text == publishedAnswer && text == attemptedAnswer || stop.IsCancellationRequested) return;
            if (text != attemptedAnswer)
            {
                attemptedAnswer = text;
                revision++;
            }
            using var request = CancellationTokenSource.CreateLinkedTokenSource(stop);
            request.CancelAfter(TimeSpan.FromSeconds(3));
            try
            {
                await connection.PostAsync(route + "/reply", new { conversation.LeaseToken, revision, text }, request.Token);
                publishedAnswer = text;
            }
            catch (OperationCanceledException) when (request.IsCancellationRequested) { }
            catch (Exception error) when (!stop.IsCancellationRequested)
            {
                ReportLeaseError(error, lease);
            }
        }

        async Task RenewAsync()
        {
            try
            {
                var response = await connection.PostAsync(route + "/renew", new { conversation.LeaseToken }, renewing.Token);
                if (!lease.IsCancellationRequested) lease.CancelAfter(TimeSpan.FromSeconds(35));
                if (response.TryGetProperty("cancelRequested", out var cancel) && cancel.ValueKind == JsonValueKind.True)
                    await cancellation.CancelAsync();
            }
            catch (Exception error) when (!renewing.IsCancellationRequested) { ReportLeaseError(error, lease); }
        }

        var renewalLoop = RepeatAsync(TimeSpan.FromSeconds(9), RenewAsync, renewing.Token);
        var publishingLoop = conversation.StreamReply
            ? RepeatAsync(TimeSpan.FromMilliseconds(300), () => PublishAsync(publishing.Token), publishing.Token)
            : Task.CompletedTask;
        try
        {
            HarnessOutcome outcome;
            try
            {
                await RenewAsync();
                cancellation.Token.ThrowIfCancellationRequested();
                var tools = new RunToolsConnection($"{connection.Origin}/api/run-tools/conversation/{conversation.Id:D}",
                    conversation.LeaseToken.ToString("D"));
                Task<JsonElement> DownloadImage(Guid id, int offset, CancellationToken ct) =>
                    connection.PostAsync(route + "/image", new { conversation.LeaseToken, id, offset }, ct);
                outcome = await ModelRouting.ExecuteAsync(config, conversation.ProfileId, Preference(conversation.Agent, conversation.RunnerId, conversation.ProfileId), true,
                    (profile, observe) => ConversationHarness.ExecuteAsync(profile, conversation, tools, DownloadImage,
                        conversation.StreamReply ? text => Volatile.Write(ref latestAnswer, text) : null, cancellation.Token, observe),
                    cancellation.Token, requiresImages: conversation.Images is { Length: > 0 });
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                outcome = new HarnessOutcome("canceled");
            }
            catch (Exception error)
            {
                var length = Math.Min(error.Message.Length, 1900);
                if (length > 0 && char.IsHighSurrogate(error.Message[length - 1])) length--;
                outcome = new HarnessOutcome("failed", Error: error.Message[..length]);
            }

            await publishing.CancelAsync();
            await publishingLoop;
            if (outcome.Status != "succeeded") await PublishAsync(lease.Token);
            var finish = new { conversation.LeaseToken, outcome.Status, outcome.Result, outcome.Error };
            for (var attempt = 0; attempt < 3 && !lease.IsCancellationRequested; attempt++)
            {
                try
                {
                    await connection.PostAsync(route + "/finish", finish, lease.Token);
                    Console.WriteLine($"Conversation {conversation.Id:D} {outcome.Status}.");
                    break;
                }
                catch (Exception error)
                {
                    ReportLeaseError(error, lease);
                    if (attempt < 2 && !lease.IsCancellationRequested) await Task.Delay(RetryInterval, CancellationToken.None);
                }
            }
        }
        finally
        {
            await publishing.CancelAsync();
            await publishingLoop;
            await renewing.CancelAsync();
            await renewalLoop;
        }
    }

    private static async Task ExecuteAsync(RelayConnection connection, RelayConfig config, RelayRun run,
        CancellationToken shutdownToken)
    {
        if (run.Id == Guid.Empty || run.LeaseToken == Guid.Empty) throw new InvalidOperationException("Invalid run credentials.");
        var route = $"/runs/{run.Id:D}";
        using var lease = new CancellationTokenSource(TimeSpan.FromSeconds(35));
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(shutdownToken, lease.Token);
        using var renewing = new CancellationTokenSource();
        using var reporting = CancellationTokenSource.CreateLinkedTokenSource(cancellation.Token);
        var logs = new RunOutput();
        GitWorkspace? workspace = null;
        RelayCheckpoint? latestCheckpoint = null;

        void ReportError(Exception error) => ReportLeaseError(error, lease);

        async Task RenewAsync()
        {
            try
            {
                var response = await connection.PostAsync(route + "/renew", new { run.LeaseToken }, renewing.Token);
                if (!lease.IsCancellationRequested) lease.CancelAfter(TimeSpan.FromSeconds(35));
                if (response.TryGetProperty("cancelRequested", out var cancel) && cancel.ValueKind == JsonValueKind.True)
                    await cancellation.CancelAsync();
            }
            catch (Exception error) when (!renewing.IsCancellationRequested) { ReportError(error); }
        }

        async Task PublishCheckpointAsync()
        {
            if (Volatile.Read(ref workspace) is not { } currentWorkspace) return;
            try
            {
                var handoff = logs.Summary is { Length: > 0 } summary ? summary : $"In progress: {run.Work.Title}";
                latestCheckpoint = await currentWorkspace.CheckpointAsync(handoff, reporting.Token);
                await connection.PostAsync(route + "/checkpoint", new { run.LeaseToken, checkpoint = latestCheckpoint }, reporting.Token);
            }
            catch (Exception error) when (!reporting.IsCancellationRequested) { ReportError(error); }
        }

        async Task PublishOutputAsync(CancellationToken token)
        {
            try
            {
                await logs.FlushAsync(async text =>
                {
                    await connection.PostAsync(route + "/log", new { run.LeaseToken, text }, token);
                });
            }
            catch (Exception error) when (!token.IsCancellationRequested) { ReportError(error); }
        }

        var renewalLoop = RepeatAsync(TimeSpan.FromSeconds(9), RenewAsync, renewing.Token);
        var checkpointLoop = RepeatAsync(TimeSpan.FromMinutes(10), PublishCheckpointAsync, reporting.Token);
        var outputLoop = RepeatAsync(TimeSpan.FromMilliseconds(1200), () => PublishOutputAsync(reporting.Token), reporting.Token);
        try
        {
            HarnessOutcome outcome;
            Guid[] includedMessages = [];
            string? accountProfileId = null;
            try
            {
                await RenewAsync();
                cancellation.Token.ThrowIfCancellationRequested();
                var prepared = await GitWorkspace.PrepareAsync(config, run, cancellation.Token);
                logs.Add($"Workspace: {prepared.DirectoryPath}\n");
                if (prepared.Repository is not null) logs.Add($"Work repository {prepared.Repository} pinned to {prepared.BaseCommit}.\n");
                if (prepared.Company is { } company) logs.Add($"Company repository {company.Alias} pinned to {company.Commit}.\n");
                var tools = run.Agent is not null
                    ? new RunToolsConnection($"{connection.Origin}/api/run-tools/{run.Id:D}", run.LeaseToken.ToString("D"))
                    : null;
                outcome = await ModelRouting.ExecuteAsync(config, run.ProfileId, Preference(run.Agent, run.RunnerId, run.ProfileId), false,
                    async (profile, observe) =>
                    {
                        if (profile.Model is not null) accountProfileId = profile.Id;
                        if (profile.Model is not null)
                            logs.Add($"Runner account {profile.Id} · {profile.Model} · {profile.ReasoningEffort ?? "provider default"}\n");
                        if (profile.SandboxMode is string sandbox)
                            logs.Add($"Codex execution sandbox: {sandbox}\n");
                        using var skills = await RepositorySkills.PrepareAsync(prepared, profile.Harness, text => logs.Add(text), cancellation.Token);
                        Volatile.Write(ref workspace, prepared with { StagedSkillPaths = skills.StagedPaths });
                        var (prompt, messages) = Harness.MakePrompt(run, prepared.HandoffFile, skills.StagedPaths, prepared.IsSparse);
                        includedMessages = messages;
                        return await Harness.ExecuteAsync(profile, prompt, prepared.DirectoryPath, (output, fromStdout) =>
                        {
                            logs.Add(output, fromStdout);
                            if (fromStdout) observe?.Invoke(output);
                        }, tools, cancellation.Token, skills.PluginDirectory, run.Instructions);
                    }, cancellation.Token);
            }
            catch (OperationCanceledException) when (cancellation.IsCancellationRequested)
            {
                outcome = new HarnessOutcome("canceled");
            }
            catch (Exception error)
            {
                outcome = new HarnessOutcome("failed", Error: error.Message);
            }

            await reporting.CancelAsync();
            await Task.WhenAll(checkpointLoop, outputLoop);
            if (lease.IsCancellationRequested) return;
            var handoff = FirstText(outcome.Result, logs.Summary, outcome.Error, $"Run {outcome.Status}.");
            try
            {
                if (workspace is not null) latestCheckpoint = await workspace.CheckpointAsync(handoff, lease.Token);
                await PublishOutputAsync(lease.Token);
            }
            catch (OperationCanceledException) when (lease.IsCancellationRequested) { return; }
            catch (Exception error) { ReportError(error); }

            var finish = new
            {
                run.LeaseToken, outcome.Status, result = outcome.Result ?? handoff, outcome.Error,
                checkpoint = latestCheckpoint,
                accountProfileId,
                acknowledgedIds = outcome.Status == "succeeded" ? includedMessages : null,
            };
            for (var attempt = 0; attempt < 3 && !lease.IsCancellationRequested; attempt++)
            {
                try
                {
                    var recorded = await connection.PostAsync(route + "/finish", finish, lease.Token);
                    Console.WriteLine($"Run {run.Id:D} {recorded.Property("status").Optional() ?? outcome.Status}.");
                    break;
                }
                catch (Exception error)
                {
                    ReportError(error);
                    if (attempt < 2 && !lease.IsCancellationRequested) await Task.Delay(RetryInterval, CancellationToken.None);
                }
            }
        }
        finally
        {
            await renewing.CancelAsync();
            await reporting.CancelAsync();
            await Task.WhenAll(renewalLoop, checkpointLoop, outputLoop);
        }
    }

    private static string FirstText(params string?[] values) => values.First(value => !string.IsNullOrWhiteSpace(value))!;

    private static bool IsUnauthorized(Exception error)
        => error is RelayHttpException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden };

    private static void ReportLeaseError(Exception error, CancellationTokenSource lease)
    {
        if (error is RelayHttpException { Status: HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
            or HttpStatusCode.NotFound or HttpStatusCode.Conflict or HttpStatusCode.Gone })
            lease.Cancel();
        Console.Error.WriteLine(error.Message);
    }

    internal static string ValidateOrigin(string origin)
    {
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || (uri.Scheme != "https" && !(uri.Scheme == "http" && uri.IsLoopback))
            || uri.AbsolutePath != "/" || uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Fragment.Length > 0)
            throw new InvalidOperationException("Provide an HTTPS server origin or a loopback HTTP origin.");
        return uri.GetLeftPart(UriPartial.Authority);
    }

    private static async Task WarnOnErrorAsync(Func<Task> callback, CancellationToken cancellationToken)
    {
        try { await callback(); }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested) { Console.Error.WriteLine(error.Message); }
    }

    private static async Task RepeatAsync(TimeSpan interval, Func<Task> callback, CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(interval);
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken)) await callback();
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
    }

    private sealed record Claim(RelayRun? Run, RelayConversation? Conversation);

    private sealed class RelayConnection(string origin, string token)
    {
        public string Origin { get; } = origin;

        public async Task<JsonElement> PostAsync(string route, object payload, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{Origin}/api/relay{route}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Content = JsonContent.Create(payload, options: Json);
            using var response = await Http.SendAsync(request, cancellationToken);
            if (!response.IsSuccessStatusCode) throw new RelayHttpException(route, response.StatusCode);
            if (response.StatusCode == HttpStatusCode.NoContent) return default;
            return await response.Content.ReadFromJsonAsync<JsonElement>(Json, cancellationToken);
        }

        public async Task ListenForWakeAsync(Action wake, CancellationToken stop)
        {
            var retry = TimeSpan.FromSeconds(3);
            try
            {
                while (!stop.IsCancellationRequested)
                {
                    try
                    {
                        using var request = new HttpRequestMessage(HttpMethod.Get, $"{Origin}/api/relay/events");
                        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
                        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));
                        using var connect = CancellationTokenSource.CreateLinkedTokenSource(stop);
                        connect.CancelAfter(TimeSpan.FromSeconds(7));
                        using var response = await EventHttp.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, connect.Token);
                        connect.CancelAfter(Timeout.InfiniteTimeSpan);
                        if (!response.IsSuccessStatusCode || response.Content.Headers.ContentType?.MediaType != "text/event-stream")
                        {
                            // Compatible with older servers and proxies that do not support the stream.
                            retry = ClaimFallbackInterval;
                        }
                        else
                        {
                            retry = TimeSpan.FromSeconds(3);
                            await using var stream = await response.Content.ReadAsStreamAsync(stop);
                            wake(); // Recover work added while the stream was disconnected.
                            await ReadEventsAsync(stream, wake, stop);
                        }
                    }
                    catch (Exception error) when (!stop.IsCancellationRequested
                        && error is (HttpRequestException or IOException or OperationCanceledException))
                    {
                        // Fallback polling continues while the event stream reconnects.
                    }
                    await Task.Delay(retry, stop);
                }
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { }
        }

        private static async Task ReadEventsAsync(Stream stream, Action wake, CancellationToken stop)
        {
            using var reader = new StreamReader(stream);
            string? eventName = null;
            while (!stop.IsCancellationRequested)
            {
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(stop);
                idle.CancelAfter(TimeSpan.FromSeconds(90));
                var line = await reader.ReadLineAsync(idle.Token);
                if (line is null) return;
                if (line.Length == 0)
                {
                    if (eventName == "wake") wake();
                    eventName = null;
                }
                else if (line.StartsWith("event:", StringComparison.Ordinal))
                {
                    eventName = line[6..].TrimStart(' ');
                }
            }
        }
    }

    private sealed class RelayHttpException(string route, HttpStatusCode status)
        : Exception($"{route} returned HTTP {(int)status}.")
    {
        public HttpStatusCode Status { get; } = status;
    }
}
