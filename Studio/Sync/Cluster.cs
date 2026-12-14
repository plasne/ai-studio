using System.Data;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Npgsql;
using AiStudio.Gateway;
using static AiStudio.SyncStore;

namespace AiStudio;

public sealed partial class Cluster : IAsyncDisposable
{
    private sealed record Identity(Guid NodeId, string Role, Guid? MasterId, string? MasterOrigin,
        int Epoch, string? SyncedRevision, DateTime? LastSyncedAt, Guid? ClusterId, Handoff? Handoff);
    private sealed record Handoff(Guid NodeId, string Origin, int FromEpoch, int Epoch, Guid FromNodeId, Guid? ClusterId);
    private sealed record SyncReply(string? Redirect, int Epoch, Guid? MasterId, Guid? ClusterId,
        string? Revision, JsonElement? Data, string? MasterOrigin);
    private sealed record ReceiptReply(SyncReceipt[] Receipts);
    private sealed record RegisteredRunner(Guid Id);

    private readonly NpgsqlDataSource _database;
    private readonly SyncStore _store;
    private readonly NpgsqlConnection _guard;
    private readonly string _origin;
    private readonly string? _clusterToken;
    private readonly string? _gatewayTransport;
    private readonly HttpClient _client = new(new HttpClientHandler { AllowAutoRedirect = false });
    private readonly CancellationTokenSource _shutdown = new();
    private readonly object _gate = new();
    private readonly HashSet<Task> _writes = [];
    private volatile Identity _state;
    private volatile bool _guardLost;
    private volatile string? _lastError;
    private bool _freezing;
    private bool _promoting;
    private Task? _currentSync;
    private Task? _syncLoop;

    private Cluster(NpgsqlDataSource database, NpgsqlConnection guard, string origin, string? clusterToken, Identity state, string? gatewayTransport)
    {
        _database = database;
        _store = new SyncStore(database);
        _guard = guard;
        _origin = origin;
        _clusterToken = clusterToken;
        _gatewayTransport = gatewayTransport;
        _state = state;
        _guard.StateChange += (_, change) =>
        {
            if (change.CurrentState is ConnectionState.Closed or ConnectionState.Broken) _guardLost = true;
        };
    }

    public Guid NodeId => _state.NodeId;
    public string? LeaderOrigin => _state.MasterOrigin;
    public Task<GatewayLeader?> ReadGatewayLeaderAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            return Task.FromResult(!_guardLost && (CanWrite || _gatewayTransport is not null) && _state.ClusterId is { } clusterId
                ? new GatewayLeader(_state.NodeId, clusterId, _state.Epoch, CanWrite)
                : null);
        }
    }
    public bool IsFollower => _state.Role == "follower";
    public bool IsLeader
    {
        get
        {
            lock (_gate) return CanWrite;
        }
    }

    private bool CanWrite => _state.Role == "master" && !_freezing && !_guardLost && !_shutdown.IsCancellationRequested;

    public static async Task<Cluster> CreateAsync(NpgsqlDataSource database, string localOrigin, CancellationToken ct)
    {
        var token = Environment.GetEnvironmentVariable("STUDIO_CLUSTER_TOKEN")?.Trim();
        var origin = PeerOrigin(Environment.GetEnvironmentVariable("STUDIO_PEER_ORIGIN") ?? localOrigin);
        string? gateway = null;
        if (Environment.GetEnvironmentVariable("STUDIO_GATEWAY_TRANSPORT") == "1")
        {
            var configuredGateway = Environment.GetEnvironmentVariable("STUDIO_GATEWAY_URL");
            Require(!string.IsNullOrWhiteSpace(configuredGateway) && token?.Length >= 32, 500,
                "Gateway transport requires STUDIO_GATEWAY_URL and a cluster token.");
            gateway = PeerOrigin(configuredGateway!);
            Require(new Uri(gateway).AbsolutePath == "/", 500, "Set STUDIO_GATEWAY_URL to the gateway origin.");
        }
        var upstreamText = Environment.GetEnvironmentVariable("STUDIO_SYNC_UPSTREAM");
        var upstream = string.IsNullOrWhiteSpace(upstreamText) ? null : PeerOrigin(upstreamText);
        if (!string.IsNullOrEmpty(token) || upstream is not null)
            Require(token?.Length >= 32, 500, "Set a shared STUDIO_CLUSTER_TOKEN of at least 32 characters.");
        Require(gateway is not null || upstream != origin, 500, "The sync upstream must be a different node.");

        var guard = await database.OpenConnectionAsync(ct);
        try
        {
            var held = await Sql.OneAsync(guard, null, """
                SELECT pg_try_advisory_lock(hashtextextended(current_database() || ':' || current_schema(), 431793)) AS held
                """, [], ct);
            Require(held?["held"] is true, 500, "This database is already in use by an AI Studio process.");

            var row = await Sql.OneAsync(guard, null, "SELECT * FROM sync_identity WHERE singleton", [], ct);
            if (row is null)
            {
                if (upstream is not null)
                    Require(await Sql.OneAsync(guard, null, "SELECT id FROM companies LIMIT 1", [], ct)
                        is null, 409, "Join with a new database. This database already has independent company records.");
                row = await Sql.OneAsync(guard, null, """
                    INSERT INTO sync_identity(role,master_origin) VALUES ($1,$2) RETURNING *
                    """, [upstream is null ? "master" : "follower", upstream ?? origin], ct);
            }

            var state = ReadIdentity(row!);
            if (gateway is not null) origin = $"{gateway}/peers/{state.NodeId:D}";
            if (state.Role == "master")
            {
                state = ReadIdentity((await Sql.OneAsync(guard, null, """
                    UPDATE sync_identity SET master_id=node_id,master_origin=$1,cluster_id=COALESCE(cluster_id,node_id)
                    WHERE singleton RETURNING *
                    """, [origin], ct))!);
            }
            else
            {
                Require(token?.Length >= 32, 500, "A joined node requires its cluster token.");
                if (gateway is not null && state.MasterId is Guid master)
                {
                    var routed = $"{gateway}/peers/{master:D}";
                    state = ReadIdentity((await Sql.OneAsync(guard, null, """
                        UPDATE sync_identity SET master_origin=$1 WHERE singleton RETURNING *
                        """, [routed], ct))!);
                }
            }

            var cluster = new Cluster(database, guard, origin, token, state, gateway);
            cluster._syncLoop = cluster.SyncLoopAsync();
            return cluster;
        }
        catch
        {
            await guard.DisposeAsync();
            throw;
        }
    }

    public async Task<object?> WriteAsync(Func<Task<object?>> action) => await MasterWriteAsync(action);

    private async Task<T> MasterWriteAsync<T>(Func<Task<T>> action)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            Require(CanWrite, 409, "This action requires the current master.");
            _writes.Add(completed.Task);
        }

        try
        {
            return await action();
        }
        finally
        {
            lock (_gate) _writes.Remove(completed.Task);
            completed.TrySetResult();
        }
    }

    public async Task<object> StatusAsync(CancellationToken ct)
    {
        var state = _state;
        await using var connection = await _database.OpenConnectionAsync(ct);
        var counts = (await Sql.OneAsync(connection, null, """
            SELECT count(*) FILTER (WHERE status='pending')::int AS pending,
              count(*) FILTER (WHERE status='rejected')::int AS rejected FROM sync_outbox
            """, [], ct))!;
        return new
        {
            state.NodeId, state.Role, state.MasterId, state.MasterOrigin, state.Epoch, state.LastSyncedAt,
            state.ClusterId, PeerOrigin = _origin, Enabled = !string.IsNullOrEmpty(_clusterToken),
            SyncError = _lastError, Pending = counts["pending"], Rejected = counts["rejected"],
        };
    }

    public Task<object> QueueOfflineAsync(string path, JsonElement body, CancellationToken ct)
        => _store.QueueOfflineAsync(path, body, ct);

    public Task OverlayDraftsAsync(Guid companyId, Dictionary<string, object?> company, CancellationToken ct)
        => _store.OverlayDraftsAsync(companyId, company, ct);

    public Task<object?> DraftWorkAsync(Guid id, CancellationToken ct) => _store.DraftWorkAsync(id, ct);

    public async Task<object?> InternalAsync(string path, string token, JsonElement body, CancellationToken ct)
    {
        Require(HasClusterToken(token), 401, "A valid cluster token is required.");
        switch (path)
        {
            case "snapshot":
                return await SnapshotForPeerAsync(body, ct);
            case "transfer":
                return await TransferAsync(body, ct);
            case "operations":
                var operations = ReadOperations(Property(body, "operations"));
                return new ReceiptReply(await MasterWriteAsync(() => _store.ApplyOperationsAsync(operations, ct)));
            case "chat-image":
                await using (var connection = await _database.OpenConnectionAsync(ct))
                    return await ChatPostImages.ReadAsync(connection, null, ReadGuid(body, "id", "Image"),
                        ChatPostImages.Offset(body), null, null, ct);
            case "runner":
                var nodeId = ReadGuid(body, "nodeId", "Node");
                var companyId = ReadGuid(body, "companyId", "Company");
                var runnerToken = Text(body, "token");
                var name = Text(body, "name");
                Require(runnerToken?.Length == 43 && !string.IsNullOrWhiteSpace(name) && name.Length <= 180,
                    400, "Invalid runner registration.");
                return new RegisteredRunner(await MasterWriteAsync(() => RegisterAsync(companyId, nodeId, name!, runnerToken!, false, ct)));
            default:
                throw new ApiError(404, "Unknown cluster endpoint.");
        }
    }

    public async Task<Guid> RegisterLocalAsync(Guid companyId, string name, string token, CancellationToken ct)
    {
        var state = _state;
        if (state.Role == "master")
            return await MasterWriteAsync(() => RegisterAsync(companyId, state.NodeId, name, token, true, ct));

        Require(state.MasterOrigin is not null, 409, "The current master has not synced.");
        var registered = await RequestAsync<RegisteredRunner>(state.MasterOrigin!, "/api/cluster/runner",
            _clusterToken!, new { companyId, state.NodeId, name, token }, TimeSpan.FromSeconds(10), ct);
        return registered.Id;
    }

    public async Task<object?> ForwardAsync(string path, string token, JsonElement body, CancellationToken ct)
    {
        var state = _state;
        Require(path.StartsWith("/api/relay/", StringComparison.Ordinal) || path.StartsWith("/api/run-tools/", StringComparison.Ordinal) ||
            ChatApi.Matches(path), 404, "Unknown peer endpoint.");
        Require(state.Role == "follower" && state.MasterOrigin is not null, 409, "Handoff in progress.");
        try
        {
            return await RequestAsync<JsonElement>(state.MasterOrigin!, path, token, body, TimeSpan.FromSeconds(5.5), ct);
        }
        catch (Exception exception) when (exception is HttpRequestException or JsonException
            || exception is OperationCanceledException && !ct.IsCancellationRequested)
        {
            throw new ApiError(503, "The master is unreachable. This machine will reconnect.");
        }
    }

    public static string PeerOrigin(string origin)
    {
        Require(Uri.TryCreate(origin, UriKind.Absolute, out var url) && !string.IsNullOrEmpty(url.Host),
            400, "Provide a valid AI Studio origin.");
        Require((url!.Scheme == "https" || (url.IsLoopback && url.Scheme == "http")) &&
            string.IsNullOrEmpty(url.UserInfo) && AllowedPeerPath(url.AbsolutePath) &&
            string.IsNullOrEmpty(url.Query) && string.IsNullOrEmpty(url.Fragment),
            400, "Peer addresses must use HTTPS. Loopback can use HTTP.");
        return url.GetLeftPart(UriPartial.Authority) + url.AbsolutePath.TrimEnd('/');
    }

    private static bool AllowedPeerPath(string path)
    {
        if (path is "/" or "/leader" or "/leader/") return true;
        return path.TrimEnd('/').Split('/', StringSplitOptions.RemoveEmptyEntries) is ["peers", var node]
            && Guid.TryParseExact(node, "D", out _);
    }

    private bool HasClusterToken(string token) =>
        !string.IsNullOrEmpty(_clusterToken) && Input.Matches(token, _clusterToken);

    private async Task<Guid> RegisterAsync(Guid companyId, Guid nodeId, string name, string token,
        bool migrateLegacyRunner, CancellationToken ct)
    {
        await using var connection = await _database.OpenConnectionAsync(ct);
        await using var tx = await connection.BeginTransactionAsync(ct);
        Require(await Sql.OneAsync(connection, tx, "SELECT id FROM companies WHERE id=$1", [companyId], ct) is not null,
            404, "Company does not exist.");
        if (migrateLegacyRunner)
        {
            await Sql.ExecuteAsync(connection, tx, """
                UPDATE runners SET owner_node=$1 WHERE company_id=$2 AND built_in AND owner_node IS NULL
                """, [nodeId, companyId], ct);
        }

        var result = (await Sql.OneAsync(connection, tx, """
            INSERT INTO runners(company_id,name,token_hash,built_in,owner_node) VALUES ($1,$2,$3,true,$4)
            ON CONFLICT (company_id,owner_node) WHERE built_in DO UPDATE SET
              token_hash=EXCLUDED.token_hash,name=EXCLUDED.name,revoked_at=NULL
            RETURNING id
            """, [companyId, name, Input.Digest(token), nodeId], ct))!;
        await tx.CommitAsync(ct);
        return (Guid)result["id"]!;
    }

    private async Task<T> RequestAsync<T>(string target, string path, string token, object payload,
        TimeSpan timeout, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeout);
        using var request = new HttpRequestMessage(HttpMethod.Post, PeerOrigin(target) + path)
        {
            Content = JsonContent.Create(payload, options: Wire),
        };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        if (_gatewayTransport is not null && target.StartsWith(_gatewayTransport + "/peers/", StringComparison.Ordinal)
            && !GatewayProtocol.IsClusterPath(path) && _clusterToken is not null)
            request.Headers.Add("X-Studio-Cluster-Token", _clusterToken);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
        if (!response.IsSuccessStatusCode)
        {
            string? error = null;
            try
            {
                var result = await response.Content.ReadFromJsonAsync<JsonElement>(Wire, deadline.Token);
                error = Text(result, "error");
            }
            catch (JsonException) { }

            throw new ApiError((int)response.StatusCode, error ?? "The peer could not complete this request.");
        }

        var data = await response.Content.ReadFromJsonAsync<T>(Wire, deadline.Token);
        return data is null ? throw new ApiError(502, "The peer returned no data.") : data;
    }

    private static JsonElement Property(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? value : default;

    private static string? Text(JsonElement body, string name)
    {
        var value = Property(body, name);
        return value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    }

    private static Guid? OptionalGuid(JsonElement body, string name)
    {
        var value = Property(body, name);
        return value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var result) ? result : null;
    }

    private static Guid ReadGuid(JsonElement body, string name, string label)
        => OptionalGuid(body, name) ?? throw new ApiError(400, $"{label} must be a UUID.");

    private static int? Integer(JsonElement body, string name)
    {
        var value = Property(body, name);
        return value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var result) ? result : null;
    }

    private static Identity ReadIdentity(Dictionary<string, object?> row)
    {
        var handoff = row.GetValueOrDefault("handoff") switch
        {
            JsonElement json => json.Deserialize<Handoff>(Wire),
            JsonDocument document => document.Deserialize<Handoff>(Wire),
            string text => JsonSerializer.Deserialize<Handoff>(text, Wire),
            _ => null,
        };
        return new Identity((Guid)row["nodeId"]!, (string)row["role"]!, row["masterId"] as Guid?,
            row["masterOrigin"] as string, (int)row["epoch"]!, row["syncedRevision"] as string,
            row["lastSyncedAt"] as DateTime?, row["clusterId"] as Guid?, handoff);
    }
}
