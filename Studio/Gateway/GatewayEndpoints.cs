using System.Collections.Concurrent;
using System.Globalization;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Http.Extensions;

namespace AiStudio.Gateway;

public static class GatewayEndpoints
{
    public static void Map(WebApplication app)
    {
        var config = GatewayConfig.Load();
        var routes = new GatewayRoutes(config, app.Logger);
        app.UseWebSockets(new WebSocketOptions { KeepAliveInterval = TimeSpan.FromSeconds(15), KeepAliveTimeout = TimeSpan.FromSeconds(15) });
        app.MapGet("/gateway/health", () => Results.Ok(new { status = "ok" }));
        app.MapGet(GatewayProtocol.PeerPath, (HttpContext context) => routes.ConnectPeerAsync(context));
        app.Map("/api/{**path}", (HttpContext context) => routes.ForwardAsync(context, null, false));
        app.Map("/leader/api/{**path}", (HttpContext context) => routes.ForwardAsync(context, null, true));
        app.Map("/peers/{node:guid}/api/{**path}", (HttpContext context, Guid node) => routes.ForwardAsync(context, node, true));
    }

    sealed record GatewayConfig(Guid ClusterId, string OperatorToken, IReadOnlyDictionary<Guid, string> Peers, string? ClusterToken)
    {
        public static GatewayConfig Load()
        {
            var operatorToken = GatewayProtocol.Secret("STUDIO_GATEWAY_OPERATOR_TOKEN");
            if (!Guid.TryParse(Environment.GetEnvironmentVariable("STUDIO_GATEWAY_CLUSTER_ID"), out var clusterId) || clusterId == Guid.Empty)
                throw new InvalidOperationException("STUDIO_GATEWAY_CLUSTER_ID must be the cluster ID.");
            var json = Environment.GetEnvironmentVariable("STUDIO_GATEWAY_PEERS") ?? "{}";
            var peers = JsonSerializer.Deserialize<Dictionary<Guid, string>>(json);
            if (peers is null || peers.Count == 0 ||
                peers.Any(pair => pair.Key == Guid.Empty || pair.Value is not { Length: >= 24 and <= 512 }) ||
                peers.Values.Distinct(StringComparer.Ordinal).Count() != peers.Count ||
                peers.Values.Contains(operatorToken, StringComparer.Ordinal))
                throw new InvalidOperationException("STUDIO_GATEWAY_PEERS must map each node ID to its own unique token.");
            var clusterToken = Environment.GetEnvironmentVariable("STUDIO_CLUSTER_TOKEN")?.Trim();
            if (!string.IsNullOrEmpty(clusterToken) && (clusterToken.Length < 32 || clusterToken == operatorToken || peers.Values.Contains(clusterToken)))
                throw new InvalidOperationException("Use a distinct cluster token of at least 32 characters.");
            return new GatewayConfig(clusterId, operatorToken, peers, clusterToken);
        }
    }

    sealed class GatewayRoutes(GatewayConfig config, ILogger logger)
    {
        readonly object sync = new();
        readonly SemaphoreSlim concurrency = new(GatewayProtocol.MaxConcurrentRequests);
        PeerConnection? current;
        readonly Dictionary<Guid, PeerConnection> connected = [];
        int highestEpoch = -1;
        Guid highestEpochNode;

        public async Task ConnectPeerAsync(HttpContext context)
        {
            var headers = context.Request.Headers;
            if (!Guid.TryParse(headers["X-Studio-Node"], out var nodeId) ||
                !config.Peers.TryGetValue(nodeId, out var expected) ||
                !GatewayProtocol.MatchesSecret(Bearer(context), expected))
            {
                await WriteErrorAsync(context, 401, "Invalid gateway peer credentials.");
                return;
            }
            if (!Guid.TryParse(headers["X-Studio-Cluster"], out var clusterId) || clusterId != config.ClusterId ||
                !int.TryParse(headers["X-Studio-Epoch"], NumberStyles.None, CultureInfo.InvariantCulture, out var epoch))
            {
                await WriteErrorAsync(context, 403, "Invalid cluster ID or leader epoch.");
                return;
            }
            if (!context.WebSockets.IsWebSocketRequest ||
                !context.WebSockets.WebSocketRequestedProtocols.Contains(GatewayProtocol.Subprotocol, StringComparer.Ordinal))
            {
                await WriteErrorAsync(context, 400, "Gateway WebSocket upgrade expected.");
                return;
            }

            var leading = headers["X-Studio-Role"] != "peer";
            bool conflict;
            lock (sync) conflict = leading && ConflictsWithCurrentEpoch(nodeId, epoch);
            if (conflict)
            {
                await WriteErrorAsync(context, 409, "The gateway has already seen a competing or newer leader.");
                return;
            }

            using var socket = await context.WebSockets.AcceptWebSocketAsync(GatewayProtocol.Subprotocol);
            var peer = new PeerConnection(socket);
            PeerConnection? replaced;
            lock (sync)
            {
                if (leading && ConflictsWithCurrentEpoch(nodeId, epoch))
                {
                    socket.Abort();
                    return;
                }
                connected.TryGetValue(nodeId, out replaced);
                connected[nodeId] = peer;
                if (ReferenceEquals(current, replaced)) current = null;
                if (leading)
                {
                    highestEpoch = epoch;
                    highestEpochNode = nodeId;
                    current = peer;
                }
            }
            replaced?.Abort();
            logger.LogInformation("Gateway connected to node {NodeId} at epoch {Epoch}", nodeId, epoch);
            try
            {
                await peer.ReceiveResponsesAsync(context.RequestAborted);
            }
            catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or InvalidDataException or JsonException)
            {
                logger.LogDebug(ex, "Gateway peer disconnected");
            }
            finally
            {
                lock (sync)
                {
                    if (ReferenceEquals(current, peer)) current = null;
                    if (connected.TryGetValue(nodeId, out var registered) && ReferenceEquals(registered, peer))
                        connected.Remove(nodeId);
                }
                peer.Abort();
            }
        }

        bool ConflictsWithCurrentEpoch(Guid nodeId, int epoch) =>
            epoch < highestEpoch || epoch == highestEpoch && nodeId != highestEpochNode;

        public async Task ForwardAsync(HttpContext context, Guid? target, bool peerTraffic)
        {
            // The gateway request protocol exchanges complete responses. Let remote
            // workers use their durable polling fallback for this endpoint.
            if (context.Request.Path == "/api/relay/events")
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            var request = context.Request;
            var path = request.Path.Value ?? "";
            if (peerTraffic)
            {
                var prefix = target is null ? "/leader" : $"/peers/{target:D}";
                if (!path.StartsWith(prefix + "/", StringComparison.OrdinalIgnoreCase))
                {
                    await WriteErrorAsync(context, 404, "Peer address not found.");
                    return;
                }
                path = path[prefix.Length..];
            }
            var token = Bearer(context);
            var runner = GatewayProtocol.IsRunnerPath(path) || (!peerTraffic && GatewayProtocol.IsApprovalPath(path)) ||
                GatewayProtocol.IsChatPath(path) && (peerTraffic || !GatewayProtocol.MatchesSecret(token, config.OperatorToken));
            var clusterCall = GatewayProtocol.IsClusterPath(path);
            if (peerTraffic)
            {
                var shared = clusterCall ? token : context.Request.Headers["X-Studio-Cluster-Token"].ToString();
                if (request.Method != "POST" || !(runner || clusterCall) || config.ClusterToken is not { Length: > 0 } secret ||
                    !GatewayProtocol.MatchesSecret(shared, secret) || token is not { Length: > 0 and <= 512 })
                {
                    await WriteErrorAsync(context, 401, "Valid cluster transport credentials are required.");
                    return;
                }
            }
            else
            {
                if (!GatewayProtocol.IsApiPath(path) || !GatewayProtocol.AllowedMethod(request.Method))
                {
                    await WriteErrorAsync(context, 404, "API route not found.");
                    return;
                }
                if (runner ? token is not { Length: > 0 and <= 512 } : !GatewayProtocol.MatchesSecret(token, config.OperatorToken))
                {
                    await WriteErrorAsync(context, 401, "Enter the access token to continue.");
                    return;
                }
            }

            PeerConnection? peer;
            lock (sync) peer = SelectPeer(target);
            if (peer is null)
            {
                await WriteErrorAsync(context, 503, "The current cluster master is unreachable.");
                return;
            }
            if (!await concurrency.WaitAsync(0, context.RequestAborted))
            {
                await WriteErrorAsync(context, 503, "The gateway is busy.");
                return;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
            deadline.CancelAfter(GatewayProtocol.RequestTimeout);
            try
            {
                if (request.ContentLength > GatewayProtocol.MaxBody) throw new GatewayBodyTooLargeException();
                var body = await GatewayProtocol.ReadBodyAsync(request.Body, deadline.Token);
                lock (sync) if (!ReferenceEquals(SelectPeer(target), peer)) throw new GatewayUnavailableException();
                var packet = new GatewayRequest(
                    Guid.NewGuid(), request.Method, peerTraffic ? path : request.GetEncodedPathAndQuery(), request.ContentType,
                    runner || clusterCall ? token : null, body, peerTraffic);
                var response = await peer.ForwardAsync(packet, deadline.Token);
                lock (sync) if (!ReferenceEquals(SelectPeer(target), peer)) throw new GatewayUnavailableException();
                context.Response.StatusCode = response.Status;
                context.Response.ContentType = response.ContentType;
                context.Response.Headers.CacheControl = "no-store";
                await context.Response.Body.WriteAsync(response.Body, context.RequestAborted);
            }
            catch (GatewayBodyTooLargeException)
            {
                await WriteErrorAsync(context, 413, "The request exceeds the gateway size limit.");
            }
            catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
            catch (OperationCanceledException)
            {
                await WriteErrorAsync(context, 504, "The current master did not respond in time.");
            }
            catch (Exception ex) when (ex is GatewayUnavailableException or WebSocketException or ObjectDisposedException)
            {
                await WriteErrorAsync(context, 503, "The current cluster master became unreachable.");
            }
            finally
            {
                concurrency.Release();
            }
        }

        PeerConnection? SelectPeer(Guid? id) => id is Guid node ? connected.GetValueOrDefault(node) : current;

        static string? Bearer(HttpContext context)
        {
            var header = context.Request.Headers.Authorization.ToString();
            return header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) ? header[7..] : null;
        }

        static Task WriteErrorAsync(HttpContext context, int status, string error)
        {
            context.Response.StatusCode = status;
            context.Response.Headers.CacheControl = "no-store";
            return context.Response.WriteAsJsonAsync(new { error }, context.RequestAborted);
        }
    }

    sealed class PeerConnection(WebSocket socket)
    {
        readonly ConcurrentDictionary<Guid, TaskCompletionSource<GatewayResponse>> pending = new();
        readonly SemaphoreSlim sends = new(1);
        int closed;

        public async Task<GatewayResponse> ForwardAsync(GatewayRequest request, CancellationToken cancellationToken)
        {
            if (Volatile.Read(ref closed) != 0) throw new GatewayUnavailableException();
            var completion = new TaskCompletionSource<GatewayResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            if (!pending.TryAdd(request.Id, completion)) throw new InvalidOperationException("Duplicate gateway request ID.");
            try
            {
                await GatewayProtocol.SendAsync(socket, sends, request, cancellationToken);
                return await completion.Task.WaitAsync(cancellationToken);
            }
            finally
            {
                pending.TryRemove(request.Id, out _);
            }
        }

        public async Task ReceiveResponsesAsync(CancellationToken cancellationToken)
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                var received = await GatewayProtocol.ReceiveAsync<GatewayResponse>(socket, cancellationToken);
                if (received is null) return;
                if (received.Status is < 200 or > 599 || received.Body is null || received.Body.Length > GatewayProtocol.MaxBody)
                    throw new InvalidDataException("Invalid gateway response.");
                if (pending.TryGetValue(received.Id, out var completion)) completion.TrySetResult(received);
            }
        }

        public void Abort()
        {
            if (Interlocked.Exchange(ref closed, 1) != 0) return;
            socket.Abort();
            foreach (var completion in pending.Values) completion.TrySetException(new GatewayUnavailableException());
        }
    }

    sealed class GatewayUnavailableException : Exception;
}
