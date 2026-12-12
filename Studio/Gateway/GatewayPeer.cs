using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;

namespace AiStudio.Gateway;

public static class GatewayPeer
{
    static readonly TimeSpan LeaderPollInterval = TimeSpan.FromSeconds(2);

    public static async Task RunAsync(
        Uri gateway, Uri localOrigin, Func<CancellationToken, Task<GatewayLeader?>> readLeader, CancellationToken cancellationToken)
    {
        var endpoint = WebSocketUri(gateway);
        if (!localOrigin.IsAbsoluteUri || !localOrigin.IsLoopback ||
            localOrigin.Scheme is not ("http" or "https") || localOrigin.AbsolutePath != "/" ||
            localOrigin.UserInfo != "" || localOrigin.Query != "" || localOrigin.Fragment != "")
            throw new ArgumentException("The gateway peer requires the local Studio HTTP(S) loopback origin.", nameof(localOrigin));

        var token = GatewayProtocol.Secret("STUDIO_GATEWAY_PEER_TOKEN");
        var localOperatorToken = Environment.GetEnvironmentVariable("STUDIO_ADMIN_TOKEN")?.Trim();
        using var http = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false, UseCookies = false, UseProxy = false,
            ConnectTimeout = TimeSpan.FromSeconds(3),
        })
        {
            Timeout = GatewayProtocol.RequestTimeout
        };

        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                var leader = await readLeader(cancellationToken);
                if (leader is not null)
                    await RunConnectionAsync(endpoint, localOrigin, token, localOperatorToken, leader, readLeader, http, cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { return; }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"Gateway peer disconnected: {ex.GetType().Name}");
            }
            await Task.Delay(LeaderPollInterval, cancellationToken);
        }
    }

    static Uri WebSocketUri(Uri gateway)
    {
        if (!gateway.IsAbsoluteUri || gateway.AbsolutePath != "/" || gateway.UserInfo != "" ||
            gateway.Query != "" || gateway.Fragment != "")
            throw new ArgumentException("STUDIO_GATEWAY_URL must contain an HTTPS origin.", nameof(gateway));
        var scheme = gateway.Scheme switch
        {
            "https" or "wss" => "wss",
            "http" or "ws" when gateway.IsLoopback => "ws",
            _ => throw new ArgumentException("STUDIO_GATEWAY_URL must contain an HTTPS origin.", nameof(gateway))
        };
        return new UriBuilder(gateway) { Scheme = scheme, Path = GatewayProtocol.PeerPath }.Uri;
    }

    static async Task RunConnectionAsync(
        Uri endpoint, Uri localOrigin, string token, string? localOperatorToken, GatewayLeader activeLeader,
        Func<CancellationToken, Task<GatewayLeader?>> readLeader, HttpClient http, CancellationToken cancellationToken)
    {
        using var socket = new ClientWebSocket();
        socket.Options.AddSubProtocol(GatewayProtocol.Subprotocol);
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);
        socket.Options.KeepAliveTimeout = TimeSpan.FromSeconds(15);
        socket.Options.SetRequestHeader("Authorization", $"Bearer {token}");
        socket.Options.SetRequestHeader("X-Studio-Node", activeLeader.NodeId.ToString());
        socket.Options.SetRequestHeader("X-Studio-Cluster", activeLeader.ClusterId.ToString());
        socket.Options.SetRequestHeader("X-Studio-Role", activeLeader.IsLeader ? "leader" : "peer");
        socket.Options.SetRequestHeader("X-Studio-Epoch", activeLeader.Epoch.ToString(CultureInfo.InvariantCulture));

        using var connection = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        using (var deadline = CancellationTokenSource.CreateLinkedTokenSource(connection.Token))
        {
            deadline.CancelAfter(TimeSpan.FromSeconds(10));
            await socket.ConnectAsync(endpoint, deadline.Token);
        }

        using var sends = new SemaphoreSlim(1);
        var inFlight = new ConcurrentDictionary<Guid, Task>();
        var monitor = MonitorLeaderAsync();
        try
        {
            while (await GatewayProtocol.ReceiveAsync<GatewayRequest>(socket, connection.Token) is { } request)
            {
                if (inFlight.Count >= GatewayProtocol.MaxConcurrentRequests || inFlight.ContainsKey(request.Id))
                    throw new InvalidDataException("Gateway sent too many requests or a duplicate ID.");
                var task = ReplyAsync(request);
                inFlight.TryAdd(request.Id, task);
                _ = task.ContinueWith(completed =>
                {
                    inFlight.TryRemove(request.Id, out _);
                    if (completed.IsFaulted)
                    {
                        _ = completed.Exception;
                        socket.Abort();
                    }
                }, CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
            }
        }
        catch (OperationCanceledException) when (connection.IsCancellationRequested) { }
        finally
        {
            await connection.CancelAsync();
            socket.Abort();
            await monitor;
            try { await Task.WhenAll(inFlight.Values); }
            catch (Exception ex) when (ex is OperationCanceledException or WebSocketException or ObjectDisposedException) { }
        }
        return;

        async Task MonitorLeaderAsync()
        {
            try
            {
                using var clock = new PeriodicTimer(LeaderPollInterval);
                while (await clock.WaitForNextTickAsync(connection.Token))
                    if (await readLeader(connection.Token) != activeLeader) break;
            }
            catch (OperationCanceledException) when (connection.IsCancellationRequested) { }
            catch (Exception ex) { Console.Error.WriteLine($"Gateway leader check failed: {ex.GetType().Name}"); }
            finally { await connection.CancelAsync(); }
        }

        async Task ReplyAsync(GatewayRequest request)
        {
            var response = (request.PeerTraffic || activeLeader.IsLeader) && await readLeader(connection.Token) == activeLeader
                ? await HandleAsync(http, localOrigin, localOperatorToken, request, connection.Token)
                : Error(request.Id, 503, "This peer no longer owns the master epoch.");
            await GatewayProtocol.SendAsync(socket, sends, response, connection.Token);
        }
    }

    static async Task<GatewayResponse> HandleAsync(HttpClient http, Uri localOrigin, string? localOperatorToken,
        GatewayRequest request, CancellationToken cancellationToken)
    {
        if (request.PathAndQuery is null || request.Method is null ||
            !(request.PeerTraffic ? GatewayProtocol.IsClusterPath(request.PathAndQuery) || GatewayProtocol.IsRunnerPath(request.PathAndQuery) ||
                GatewayProtocol.IsChatPath(request.PathAndQuery) : GatewayProtocol.IsApiPath(request.PathAndQuery)) || !GatewayProtocol.AllowedMethod(request.Method) ||
            !Uri.TryCreate(localOrigin, request.PathAndQuery, out var target) || target.Authority != localOrigin.Authority ||
            target.Scheme != localOrigin.Scheme ||
            !(request.PeerTraffic ? GatewayProtocol.IsClusterPath(target.AbsolutePath) || GatewayProtocol.IsRunnerPath(target.AbsolutePath) ||
                GatewayProtocol.IsChatPath(target.AbsolutePath) : GatewayProtocol.IsApiPath(target.AbsolutePath)))
            return Error(request.Id, 400, "Invalid gateway API request.");
        if (request.Body is null || request.Body.Length > GatewayProtocol.MaxBody)
            return Error(request.Id, 413, "The request exceeds the gateway size limit.");

        var runner = GatewayProtocol.IsRunnerPath(target.AbsolutePath) || GatewayProtocol.IsClusterPath(target.AbsolutePath) ||
            (!request.PeerTraffic && GatewayProtocol.IsApprovalPath(target.AbsolutePath)) ||
            GatewayProtocol.IsChatPath(target.AbsolutePath) && request.RunnerToken is not null;
        if (runner != (request.RunnerToken is not null))
            return Error(request.Id, 403, "Gateway authorization scope does not match this request.");

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(GatewayProtocol.RequestTimeout - TimeSpan.FromSeconds(1));
        try
        {
            using var message = new HttpRequestMessage(new HttpMethod(request.Method), target);
            var auth = runner ? request.RunnerToken : localOperatorToken;
            if (!string.IsNullOrEmpty(auth)) message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", auth);
            if (request.Body.Length > 0 || request.ContentType is not null)
            {
                message.Content = new ByteArrayContent(request.Body);
                if (MediaTypeHeaderValue.TryParse(request.ContentType, out var contentType))
                    message.Content.Headers.ContentType = contentType;
            }
            using var response = await http.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, deadline.Token);
            if ((int)response.StatusCode is >= 300 and < 400)
                return Error(request.Id, 503, "The master changed while routing this request.");
            if (response.Content.Headers.ContentLength > GatewayProtocol.MaxBody)
                throw new GatewayBodyTooLargeException();
            await using var stream = await response.Content.ReadAsStreamAsync(deadline.Token);
            var body = await GatewayProtocol.ReadBodyAsync(stream, deadline.Token);
            return new GatewayResponse(request.Id, (int)response.StatusCode, response.Content.Headers.ContentType?.ToString(), body);
        }
        catch (GatewayBodyTooLargeException)
        {
            return Error(request.Id, 502, "The master response exceeds the gateway size limit.");
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return Error(request.Id, 504, "The master did not respond in time.");
        }
        catch (HttpRequestException)
        {
            return Error(request.Id, 503, "The master API was unreachable.");
        }
    }

    static GatewayResponse Error(Guid id, int status, string error) =>
        new(id, status, "application/json", JsonSerializer.SerializeToUtf8Bytes(new { error }));
}
