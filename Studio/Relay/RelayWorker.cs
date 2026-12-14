using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;

namespace AiStudio.Relay;

internal sealed record RelayRun(Guid Id, Guid LeaseToken, string ProfileId, RelayWork Work,
    RelayAgent? Agent, RelayCheckpoint? Checkpoint, RelayMessage[]? Messages, RelayRepository? CompanyRepository = null,
    string? Instructions = null, string[]? SparsePaths = null, string? ParentBrief = null);
internal sealed record RelayRepository(string Alias, string? Revision, string[]? SkillDirectories = null);
internal sealed record RelayWork(string Title, string? Description, string? Repository, string? ReviewNote, string? TrackerUrl = null);
internal sealed record RelayAgent(string Name, string? Role, string? Responsibilities);
internal sealed record RelayMessage(Guid Id, string FromType, string Body);
internal sealed record RelayCheckpoint(string Handoff, string? Workspace, string? Repository, string? BaseCommit,
    string? Patch, string? PatchUnavailable, DateTimeOffset? CreatedAt,
    string? CompanyRepository = null, string? CompanyBaseCommit = null, string[]? SparsePaths = null);

public static class RelayWorker
{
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
            profilePath, cancellationToken);

    public static async Task RunAsync(string serverOrigin, string token, string? profilePath, CancellationToken cancellationToken)
    {
        var server = ValidateOrigin(serverOrigin);
        if (string.IsNullOrWhiteSpace(token)) throw new InvalidOperationException("Relay token is missing.");
        var connection = new RelayConnection(server, token);
        var configFile = new RelayConfigFile(profilePath);
        RelayConfig? current = null;
        var claimLanes = false;

        async Task HeartbeatAsync()
        {
            var config = await configFile.LoadAsync(cancellationToken);
            var reply = await connection.PostAsync("/heartbeat", new
            {
                profiles = config.Profiles.Values.Select(p => new { p.Id, p.Harness, p.Account, p.NativeChatImages, chatReplyMode = ConversationHarness.ReplyMode(p) }),
                repositories = config.Repositories.Keys,
            }, cancellationToken);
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
        var heartbeatLoop = RepeatAsync(TimeSpan.FromSeconds(10),
            () => WarnOnErrorAsync(HeartbeatAsync, stop.Token), stop.Token);
        var workWakes = CreateWakeChannel();
        var chatWakes = CreateWakeChannel();
        var wakeLoop = connection.ListenForWakeAsync(() =>
        {
            workWakes.Writer.TryWrite(true);
            chatWakes.Writer.TryWrite(true);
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
            try { await ConsumeAsync(null, workWakes.Reader); }
            finally
            {
                await stop.CancelAsync();
                await Task.WhenAll(heartbeatLoop, wakeLoop);
            }
            return;
        }
        var workLoop = ConsumeAsync("work", workWakes.Reader);
        var chatLoop = ConsumeAsync("chat", chatWakes.Reader);
        try
        {
            await await Task.WhenAny(workLoop, chatLoop);
        }
        finally
        {
            await stop.CancelAsync();
            await Task.WhenAll(workLoop, chatLoop, heartbeatLoop, wakeLoop);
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
                if (!config.Profiles.TryGetValue(conversation.ProfileId, out var profile))
                    throw new InvalidOperationException("This conversation profile is no longer configured on the relay.");
                var tools = new RunToolsConnection($"{connection.Origin}/api/run-tools/conversation/{conversation.Id:D}",
                    conversation.LeaseToken.ToString("D"));
                Task<JsonElement> DownloadImage(Guid id, int offset, CancellationToken ct) =>
                    connection.PostAsync(route + "/image", new { conversation.LeaseToken, id, offset }, ct);
                Action<string>? answer = conversation.StreamReply ? text => Volatile.Write(ref latestAnswer, text) : null;
                outcome = await ConversationHarness.ExecuteAsync(profile, conversation, tools, DownloadImage, answer, cancellation.Token);
                if (outcome.ChatAccountRejected && profile.ChatFallbackProfileId is { } fallback)
                {
                    cancellation.Token.ThrowIfCancellationRequested();
                    Console.WriteLine($"Conversation {conversation.Id:D} switched from {profile.Id} to {fallback} after an early Claude account rejection.");
                    outcome = await ConversationHarness.ExecuteAsync(config.Profiles[fallback], conversation, tools,
                        DownloadImage, answer, cancellation.Token);
                }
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
            try
            {
                await RenewAsync();
                if (!config.Profiles.TryGetValue(run.ProfileId, out var profile))
                    throw new InvalidOperationException("This profile is no longer configured on the relay.");
                cancellation.Token.ThrowIfCancellationRequested();
                var prepared = await GitWorkspace.PrepareAsync(config, run, cancellation.Token);
                logs.Add($"Workspace: {prepared.DirectoryPath}\n");
                if (prepared.Repository is not null) logs.Add($"Work repository {prepared.Repository} pinned to {prepared.BaseCommit}.\n");
                if (prepared.Company is { } company) logs.Add($"Company repository {company.Alias} pinned to {company.Commit}.\n");
                using var skills = await RepositorySkills.PrepareAsync(prepared, profile.Harness, text => logs.Add(text), cancellation.Token);
                Volatile.Write(ref workspace, prepared with { StagedSkillPaths = skills.StagedPaths });
                var (prompt, messages) = Harness.MakePrompt(run, prepared.HandoffFile, skills.StagedPaths, prepared.IsSparse);
                includedMessages = messages;
                var tools = run.Agent is not null
                    ? new RunToolsConnection($"{connection.Origin}/api/run-tools/{run.Id:D}", run.LeaseToken.ToString("D"))
                    : null;
                outcome = await Harness.ExecuteAsync(profile, prompt, prepared.DirectoryPath, logs.Add, tools, cancellation.Token,
                    skills.PluginDirectory, run.Instructions);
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
                acknowledgedIds = outcome.Status == "succeeded" ? includedMessages : null,
            };
            for (var attempt = 0; attempt < 3 && !lease.IsCancellationRequested; attempt++)
            {
                try
                {
                    await connection.PostAsync(route + "/finish", finish, lease.Token);
                    Console.WriteLine($"Run {run.Id:D} {outcome.Status}.");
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
