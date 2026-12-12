using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using AiStudio.Gateway;

WebApplication NewApp()
{
    var builder = WebApplication.CreateBuilder();
    builder.Logging.ClearProviders();
    var app = builder.Build();
    app.Urls.Add("http://127.0.0.1:0");
    return app;
}

async Task<WebApplication> Origin(string name)
{
    var origin = NewApp();
    origin.MapGet("/api/example", (HttpContext context) => Results.Json(new
    {
        name, auth = context.Request.Headers.Authorization.ToString(),
        query = context.Request.Query["check"].ToString()
    }));
    origin.MapPost("/api/relay/heartbeat", async Task<IResult> (HttpContext context) =>
        Results.Json(new
        {
            name, auth = context.Request.Headers.Authorization.ToString(),
            body = await new StreamReader(context.Request.Body).ReadToEndAsync()
        }));
    await origin.StartAsync();
    return origin;
}

var node1 = Guid.NewGuid();
var node2 = Guid.NewGuid();
var cluster = Guid.NewGuid();
var node1Token = new string('1', 24);
var node2Token = new string('2', 24);
var operatorToken = new string('o', 24);
var localToken = new string('l', 24);
Environment.SetEnvironmentVariable("STUDIO_GATEWAY_CLUSTER_ID", cluster.ToString());
Environment.SetEnvironmentVariable("STUDIO_GATEWAY_OPERATOR_TOKEN", operatorToken);
Environment.SetEnvironmentVariable("STUDIO_GATEWAY_PEERS", JsonSerializer.Serialize(new Dictionary<Guid, string>
{
    [node1] = node1Token,
    [node2] = node2Token
}));
Environment.SetEnvironmentVariable("STUDIO_ADMIN_TOKEN", localToken);

await using var gateway = NewApp();
GatewayEndpoints.Map(gateway);
await gateway.StartAsync();
var gatewayUrl = new Uri(gateway.Urls.Single());
await using var first = await Origin("first");
await using var second = await Origin("second");
GatewayLeader? firstLeader = null;
GatewayLeader? secondLeader = null;
using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(40));
using var browser = new HttpClient { BaseAddress = gatewayUrl };

async Task<HttpStatusCode> Status(string path, string? token = null)
{
    using var req = new HttpRequestMessage(HttpMethod.Get, path);
    if (token is not null) req.Headers.Authorization = new("Bearer", token);
    using var result = await browser.SendAsync(req, stop.Token);
    return result.StatusCode;
}

async Task<string?> Current()
{
    using var req = new HttpRequestMessage(HttpMethod.Get, "/api/example?check=hello%20world");
    req.Headers.Authorization = new("Bearer", operatorToken);
    using var result = await browser.SendAsync(req, stop.Token);
    if (!result.IsSuccessStatusCode) return null;
    using var data = JsonDocument.Parse(await result.Content.ReadAsStringAsync(stop.Token));
    if (data.RootElement.GetProperty("auth").GetString() != $"Bearer {localToken}" ||
        data.RootElement.GetProperty("query").GetString() != "hello world") throw new Exception("Proxy auth or query mismatch.");
    return data.RootElement.GetProperty("name").GetString();
}

async Task WaitFor(string? name)
{
    for (var attempts = 0; attempts < 45; attempts++)
    {
        if (await Current() == name) return;
        await Task.Delay(200, stop.Token);
    }
    throw new Exception($"Route failed to select {name ?? "no master"}.");
}

if (await Status("/gateway/health") != HttpStatusCode.OK ||
    await Status("/api/example") != HttpStatusCode.Unauthorized ||
    await Status("/api/example", operatorToken) != HttpStatusCode.ServiceUnavailable)
    throw new Exception("Gateway readiness/authentication mismatch.");

Environment.SetEnvironmentVariable("STUDIO_GATEWAY_PEER_TOKEN", node1Token);
firstLeader = new GatewayLeader(node1, cluster, 3);
var firstTask = GatewayPeer.RunAsync(gatewayUrl, new Uri(first.Urls.Single()), _ => Task.FromResult<GatewayLeader?>(Volatile.Read(ref firstLeader)), stop.Token);
await WaitFor("first");

using (var req = new HttpRequestMessage(HttpMethod.Post, "/api/relay/heartbeat"))
{
    req.Headers.Authorization = new("Bearer", "runner-123");
    req.Content = new StringContent("{\"worker\":\"active\"}", System.Text.Encoding.UTF8, "application/json");
    using var result = await browser.SendAsync(req, stop.Token);
    var relayBody = await result.Content.ReadAsStringAsync(stop.Token);
    using var data = JsonDocument.Parse(relayBody);
    if (data.RootElement.GetProperty("auth").GetString() != "Bearer runner-123" ||
        data.RootElement.GetProperty("body").GetString() != "{\"worker\":\"active\"}")
        throw new Exception("Runner forwarding mismatch.");
}

Environment.SetEnvironmentVariable("STUDIO_GATEWAY_PEER_TOKEN", node2Token);
secondLeader = new GatewayLeader(node2, cluster, 3);
var secondTask = GatewayPeer.RunAsync(gatewayUrl, new Uri(second.Urls.Single()), _ => Task.FromResult<GatewayLeader?>(Volatile.Read(ref secondLeader)), stop.Token);
await Task.Delay(2300, stop.Token);
if (await Current() != "first") throw new Exception("A rival peer took over the same epoch.");
Volatile.Write(ref secondLeader, new GatewayLeader(node2, cluster, 4));
await WaitFor("second");
Volatile.Write(ref secondLeader, null);
await WaitFor(null);
await Task.Delay(2300, stop.Token);
if (await Current() != null) throw new Exception("A stale epoch reconnected.");
await stop.CancelAsync();
try { await Task.WhenAll(firstTask, secondTask); } catch (OperationCanceledException) { }
Console.WriteLine("PASS: auth, proxying, relay token scope, same-epoch rejection, newer leader, and stale leader rejection");
