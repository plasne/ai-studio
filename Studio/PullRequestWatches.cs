using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal sealed class PullRequestWatches(NpgsqlDataSource database, IPullRequestTracker tracker, IssueBrowser issueBrowser)
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private const string ActivityKind = ActivityEngine.PullRequestUpdate;
    private const int MaxWatchPages = 5;

    private sealed record WatchSnapshot(PullRequestInfo PullRequest, Dictionary<string, string> Notes, Dictionary<string, string> Threads);
    internal sealed record Observation(PullRequestPage First, PullRequestNote[] Notes, PullRequestThread[] Threads, bool ScanLimited);

    internal static int Interval(JsonElement body)
    {
        var value = body.Property("intervalSeconds");
        if (value.ValueKind == JsonValueKind.Undefined) return 120;
        if (value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out var seconds) || seconds is < 30 or > 3600)
            throw new ApiError(400, "Choose a PR check interval between 30 and 3600 seconds.");
        return seconds;
    }

    internal static PullRequestCursor? ReadCursor(JsonElement value)
    {
        if (value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null) return null;
        Require(value.ValueKind == JsonValueKind.Object, 400, "Pass the older page cursor returned by Read PR.");
        var cursor = new PullRequestCursor(Part("comments"), Part("reviews"), Part("threads"));
        Require(cursor.Comments is not null || cursor.Reviews is not null || cursor.Threads is not null, 400, "No older PR page was selected.");
        return cursor;

        string? Part(string name) => value.Property(name).Text("PR page cursor", 512, false) is { Length: > 0 } text ? text : null;
    }

    internal Task<PullRequestPage> ReadAsync(string source, int number, PullRequestCursor? cursor, CancellationToken ct) =>
        tracker.ReadPullRequestAsync(source, number, cursor, ct);

    internal async Task<Observation> ObserveAsync(string source, int number, CancellationToken ct)
    {
        var first = await ReadAsync(source, number, null, ct);
        var pages = new List<PullRequestPage> { first };
        var older = first.Older;
        while (older is not null && pages.Count < MaxWatchPages)
        {
            var page = await ReadAsync(source, number, older, ct);
            pages.Add(page);
            older = page.Older;
        }
        var threads = pages.SelectMany(page => page.Threads).DistinctBy(thread => thread.Id).ToArray();
        var notes = pages.SelectMany(page => page.Comments.Concat(page.Reviews))
            .Concat(threads.SelectMany(thread => thread.Notes)).DistinctBy(note => note.Id).ToArray();
        return new(first, notes, threads, older is not null || threads.Any(thread => thread.EarlierNotes));
    }

    internal static object Describe(PullRequestPage page, object? studioReview = null) => new
    {
        page.PullRequest,
        studioReview,
        comments = page.Comments.Select(note => DescribeNote(note, 1200)),
        reviews = page.Reviews.Select(note => DescribeNote(note, 1200)),
        inlineThreads = page.Threads.Select(thread => new
        {
            thread.Id, thread.Path, thread.Line, thread.Resolved, thread.Outdated, thread.EarlierNotes,
            notes = thread.Notes.Select(note => DescribeNote(note, 1200))
        }),
        page.Older
    };

    internal static async Task<object> StartAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Dictionary<string, object?> job,
        string repository, Observation observation, int interval, CancellationToken ct)
    {
        var snapshot = Snapshot(observation);
        var state = snapshot.PullRequest.State;
        var watch = (await OneAsync(conn, tx, """
            INSERT INTO pull_request_watches(agent_id,scope_id,origin_turn_id,repository,number,interval_seconds,active,next_at,snapshot)
            SELECT c.agent_id,COALESCE(c.chat_thread_id,c.agent_id),c.id,$2,$3,$4,$5,now()+make_interval(secs=>$4),$6
            FROM conversation_turns c WHERE c.id=$1
            ON CONFLICT(agent_id,scope_id,repository,number) DO UPDATE SET
                interval_seconds=EXCLUDED.interval_seconds,
                next_at=CASE WHEN pull_request_watches.active THEN pull_request_watches.next_at ELSE EXCLUDED.next_at END,
                origin_turn_id=CASE WHEN pull_request_watches.active THEN pull_request_watches.origin_turn_id ELSE EXCLUDED.origin_turn_id END,
                snapshot=CASE WHEN pull_request_watches.active THEN pull_request_watches.snapshot ELSE EXCLUDED.snapshot END,
                active=pull_request_watches.active OR EXCLUDED.active
            RETURNING id,active
            """, [job["originTurnId"], repository, snapshot.PullRequest.Number, interval, state == "open",
                JsonSerializer.SerializeToElement(snapshot, Json)], ct))!;
        return new { watchId = watch["id"], active = watch["active"], intervalSeconds = interval, current = Describe(observation.First) };
    }

    internal static async Task<object> StopAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid turn, Guid id, CancellationToken ct)
    {
        Require(await ExecuteAsync(conn, tx, """
            UPDATE pull_request_watches w SET active=false
            FROM conversation_turns c WHERE c.id=$1 AND w.id=$2 AND w.agent_id=c.agent_id
              AND w.scope_id=COALESCE(c.chat_thread_id,c.agent_id)
            """, [turn, id], ct) == 1, 404, "PR watch not found in this conversation.");
        return new { watchId = id, active = false };
    }

    public async Task RunAsync(Cluster cluster, CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
        while (await timer.WaitForNextTickAsync(ct))
        {
            if (!cluster.IsLeader) continue;
            try
            {
                await cluster.WriteAsync(async () =>
                {
                    await CheckNextAsync(ct);
                    return null;
                });
            }
            catch (ApiError error) when (error.Status == 409) { }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                Console.Error.WriteLine($"PR watch: {error.Message}");
            }
        }
    }

    private async Task CheckNextAsync(CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        var watch = await OneAsync(conn, null, """
            SELECT w.*,a.company_id,a.name AS agent_name,a.team_id FROM pull_request_watches w
            JOIN agents a ON a.id=w.agent_id
            WHERE w.active AND w.next_at<=now() ORDER BY w.next_at,w.id LIMIT 1
            """, [], ct);
        if (watch is null) return;

        var id = watch.GuidValue("id");
        var interval = (int)watch["intervalSeconds"]!;
        var company = watch.GuidValue("companyId");
        var repository = watch.TextValue("repository")!;
        var before = watch.JsonValue("snapshot").Deserialize<WatchSnapshot>(Json)!;
        Observation observed;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(40));
            var sources = await issueBrowser.RepositoriesAsync(conn, company, timeout.Token, repository);
            var source = sources.FirstOrDefault()?.TrackerRepository ?? throw new ApiError(404, "The watched pull request's repository is unavailable.");
            Require(before.PullRequest.Url.Equals($"https://github.com/{source}/pull/{(int)watch["number"]!}", StringComparison.OrdinalIgnoreCase),
                409, "The watched pull request's repository mapping changed.");
            observed = await ObserveAsync(source, (int)watch["number"]!, timeout.Token);
        }
        catch (Exception error) when (!ct.IsCancellationRequested && error is (ApiError or OperationCanceledException))
        {
            await ExecuteAsync(conn, null, """
                UPDATE pull_request_watches SET next_at=now()+make_interval(secs=>$2) WHERE id=$1 AND next_at=$3
                """, [id, interval, watch["nextAt"]], ct);
            return;
        }

        var after = Snapshot(observed);
        var changedNotes = observed.Notes.Where(note => Changed(before.Notes, after.Notes, note.Id))
            .OrderByDescending(note => note.UpdatedAt).ToArray();
        var changedThreads = observed.Threads.Where(thread => Changed(before.Threads, after.Threads, thread.Id)).ToArray();
        var notesRemoved = before.Notes.Keys.Count(key => !after.Notes.ContainsKey(key));
        var threadsRemoved = before.Threads.Keys.Count(key => !after.Threads.ContainsKey(key));
        var prior = before.PullRequest;
        var current = after.PullRequest;
        var stateChanged = prior.State != current.State || prior.HeadCommit != current.HeadCommit ||
            prior.ReviewDecision != current.ReviewDecision || prior.Draft != current.Draft || prior.Title != current.Title;

        await using var tx = await conn.BeginTransactionAsync(ct);
        var updated = await ExecuteAsync(conn, tx, """
            UPDATE pull_request_watches SET snapshot=$2,active=$3,next_at=now()+make_interval(secs=>$4)
            WHERE id=$1 AND active AND next_at=$5
            """, [id, JsonSerializer.SerializeToElement(after, Json), current.State == "open", interval, watch["nextAt"]], ct);
        if (updated == 0) return;

        if (stateChanged || changedNotes.Length > 0 || changedThreads.Length > 0 || notesRemoved > 0 || threadsRemoved > 0 ||
            (observed.ScanLimited && current.UpdatedAt != prior.UpdatedAt))
        {
            var eventId = Guid.NewGuid();
            var result = new
            {
                watchId = id, pullRequest = current, previous = new { prior.State, prior.HeadCommit, prior.ReviewDecision }, stateChanged,
                changedNotes = changedNotes.Take(16).Select(note => DescribeNote(note, 450)),
                changedThreads = changedThreads.Take(16).Select(thread => new { thread.Id, thread.Path, thread.Line, thread.Resolved, thread.Outdated }),
                changedNoteCount = changedNotes.Length, changedThreadCount = changedThreads.Length,
                notesRemovedFromSnapshot = notesRemoved, threadsRemovedFromSnapshot = threadsRemoved, observed.ScanLimited,
                watchActive = current.State == "open"
            };
            var completion = JsonSerializer.SerializeToElement(new { id = eventId, action = "pr_changed", status = "succeeded", result }, Json);
            await ExecuteAsync(conn, tx, """
                INSERT INTO conversation_jobs(id,origin_turn_id,action,arguments,fingerprint,status,result)
                VALUES ($1,$2,'pr_changed','{}',$3,'succeeded',$4)
                """, [eventId, watch["originTurnId"], eventId.ToString("N"), completion], ct);
            await ConversationJobs.QueueResultsAsync(conn, tx, watch.GuidValue("agentId"), ct);

            var evidence = JsonSerializer.SerializeToElement(new
            {
                prUrl = current.Url, current.State, current.ReviewDecision, current.HeadCommit, recipient = watch["agentName"],
                changedNotes = changedNotes.Length, changedThreads = changedThreads.Length
            }, Json);
            var activity = await ActivityEngine.CreateAsync(conn, tx, company, watch["teamId"] as Guid?, ActivityKind,
                new ActivityEngine.Subject(ConversationJobs.Clip($"PR #{current.Number} updated · {current.Title}", 235),
                    current.Url, evidence, JsonSerializer.SerializeToElement(new { })), ActivityKind, eventId, ct);
            await ActivityEngine.StateAsync(conn, tx, activity, "succeeded", evidence, ct);
        }
        await tx.CommitAsync(ct);
    }

    private static WatchSnapshot Snapshot(Observation observation) => new(observation.First.PullRequest,
        observation.Notes.ToDictionary(note => note.Id, note => Digest(JsonSerializer.Serialize(note, Json))),
        observation.Threads.ToDictionary(thread => thread.Id, thread =>
            Digest(JsonSerializer.Serialize(new { thread.Path, thread.Line, thread.Resolved, thread.Outdated }, Json))));

    private static bool Changed(Dictionary<string, string> before, Dictionary<string, string> after, string id) =>
        !before.TryGetValue(id, out var state) || state != after[id];

    private static object DescribeNote(PullRequestNote note, int limit) => new
    {
        note.Id, note.Kind, note.Url, note.Author, body = ConversationJobs.Clip(note.Body, limit), bodyTruncated = note.Body.Length > limit,
        note.UpdatedAt, note.State, note.ThreadId
    };
}
