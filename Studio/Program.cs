using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using AiStudio;
using AiStudio.Gateway;
using AiStudio.Relay;
using Npgsql;
using Photino.NET;

if (args is ["mcp"])
{
    await RelayWorker.RunMcpAsync();
    return;
}

if (args is ["--desktop-window", var windowUrl])
{
    if (!Uri.TryCreate(windowUrl, UriKind.Absolute, out var desktopUri) || !desktopUri.IsLoopback || desktopUri.Scheme != "http")
        throw new InvalidOperationException("The desktop window requires the local app URL.");
    new PhotinoWindow().SetTitle("AI Studio").SetSize(1260, 850).Load(desktopUri).WaitForClose();
    return;
}

LoadLocalEnvironment();
if (args is ["--add-claude-profile", var id, var account, var directory, var file])
{
    ProfileEditor.AddClaude(id, account, directory, file);
    return;
}
var gatewayMode = args.Contains("--gateway");
var headless = gatewayMode || args.Contains("--headless");
var host = Env("BIND_HOST", "127.0.0.1");
var port = int.Parse(Env("PORT", "4317"), System.Globalization.CultureInfo.InvariantCulture);
var loopbackHost = host == "::" || host == "::1" ? "[::1]" : "127.0.0.1";
var localOrigin = $"http://{loopbackHost}:{port}";
var listenHost = host.Contains(':') ? $"[{host}]" : host;
var adminToken = Environment.GetEnvironmentVariable("STUDIO_ADMIN_TOKEN")?.Trim();
var origins = Env("STUDIO_PUBLIC_ORIGIN", "").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
var databaseUrl = Environment.GetEnvironmentVariable("DATABASE_URL");
var profilePath = Environment.GetEnvironmentVariable("STUDIO_LOCAL_PROFILES");
var sharedServer = Environment.GetEnvironmentVariable("STUDIO_SERVER_URL");
if (!gatewayMode && string.IsNullOrWhiteSpace(databaseUrl) && !string.IsNullOrWhiteSpace(sharedServer))
{
    using var relayStop = new CancellationTokenSource();
    using var signal = System.Runtime.InteropServices.PosixSignalRegistration.Create(
        System.Runtime.InteropServices.PosixSignal.SIGTERM, context => { context.Cancel = true; relayStop.Cancel(); });
    Console.CancelKeyPress += (_, e) => { e.Cancel = true; relayStop.Cancel(); };
    try { await RelayWorker.RunConnectedAsync(sharedServer, profilePath ?? "relay.local.json", relayStop.Token); }
    catch (OperationCanceledException) when (relayStop.IsCancellationRequested) { }
    return;
}

if (!gatewayMode && (!IsLoopbackHost(host) || origins.Length > 0 || !string.IsNullOrEmpty(Environment.GetEnvironmentVariable("STUDIO_CLUSTER_TOKEN"))) && adminToken?.Length is not >= 24)
    throw new InvalidOperationException("Set STUDIO_ADMIN_TOKEN to at least 24 characters for remote or cluster access.");

if (!headless)
{
    using var probe = new HttpClient { Timeout = TimeSpan.FromMilliseconds(500) };
    try
    {
        using var response = await probe.GetAsync(localOrigin + "/api/health");
        if (response.IsSuccessStatusCode)
        {
            var identity = await response.Content.ReadFromJsonAsync<JsonElement>();
            if (identity.Property("runtime").Optional() == "dotnet")
            {
                OpenWindow(localOrigin);
                return;
            }
        }
    }
    catch (Exception error) when (error is HttpRequestException or TaskCanceledException or JsonException) { }
}

var builder = WebApplication.CreateBuilder(new WebApplicationOptions
{
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
    Args = args.Where(a => a is not "--headless" and not "--gateway").ToArray()
});
builder.WebHost.UseUrls($"http://{listenHost}:{port}");
builder.WebHost.ConfigureKestrel(options => options.Limits.MaxRequestBodySize = 8 * 1024 * 1024);
await using var app = builder.Build();
app.Use(async (context, next) =>
{
    var response = context.Response;
    response.Headers["X-Content-Type-Options"] = "nosniff";
    response.Headers["Referrer-Policy"] = "no-referrer";
    response.Headers["Content-Security-Policy"] = "default-src 'self'; script-src 'self'; style-src 'self'; img-src 'self' data: blob:; object-src 'none'; frame-ancestors 'none'; base-uri 'none'";
    try
    {
        await next(context);
    }
    catch (ApiError error) when (!response.HasStarted)
    {
        response.StatusCode = error.Status;
        await response.WriteAsJsonAsync(new { error = error.Message });
    }
    catch (JsonException) when (!response.HasStarted)
    {
        response.StatusCode = 400;
        await response.WriteAsJsonAsync(new { error = "Invalid JSON." });
    }
    catch (OperationCanceledException) when (context.RequestAborted.IsCancellationRequested) { }
    catch (Exception error) when (!response.HasStarted)
    {
        app.Logger.LogError(error, "Request failed");
        response.StatusCode = 500;
        await response.WriteAsJsonAsync(new { error = "An internal error occurred." });
    }
});
app.UseDefaultFiles();
app.UseStaticFiles();

if (gatewayMode)
{
    GatewayEndpoints.Map(app);
    await app.RunAsync();
    return;
}

if (string.IsNullOrWhiteSpace(databaseUrl)) throw new InvalidOperationException("DATABASE_URL is required. Run ./scripts/start-local.sh for local setup.");
var assembly = typeof(StudioApi).Assembly;
var build = new
{
    version = assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion,
    id = assembly.ManifestModule.ModuleVersionId,
    assets = new[] { "index.html", "app.js", "styles.css" }.ToDictionary(name => name, name =>
    {
        var path = Path.Combine(app.Environment.WebRootPath, name);
        if (!File.Exists(path)) return null;
        using var file = File.OpenRead(path);
        return Convert.ToHexStringLower(SHA256.HashData(file));
    })
};
await using var database = NpgsqlDataSource.Create(NpgsqlConnectionString(databaseUrl));
await MigrateAsync(database);
await using var cluster = await Cluster.CreateAsync(database, localOrigin, CancellationToken.None);
var workTracker = new GitHubWorkTracker();
var chats = new ChatApi(database);
var organization = new Organization(database);
var companyRepositories = new CompanyRepositories(database, profilePath);
var issueBrowser = new IssueBrowser(database, workTracker, companyRepositories, cluster);
var studio = new StudioApi(database, workTracker, issueBrowser);
var contextStore = companyRepositories.CreateProvider(new PostgresContextProvider(database));
var businessContext = new BusinessContext(contextStore, database);
var relay = new RelayApi(database, contextStore, workTracker);
var wake = new RunnerWake(database);
var prWatches = new PullRequestWatches(database, workTracker, issueBrowser);
var conversationJobs = new ConversationJobs(database, workTracker, issueBrowser, prWatches, workTracker);
var accounts = new LocalAccounts(profilePath);
var activities = new ActivityApi(database);
var watchers = new ActivityWatchers(database);

app.Map("/api/{**remainder}", async (HttpContext http) =>
{
    var request = http.Request;
    var ct = http.RequestAborted;
    var path = request.Path.Value!;
    var method = request.Method;
    if (string.IsNullOrEmpty(adminToken))
    {
        var remote = http.Connection.RemoteIpAddress;
        Input.Require(IsLoopbackHost(request.Host.Host) && remote is not null &&
            IPAddress.IsLoopback(remote.IsIPv4MappedToIPv6 ? remote.MapToIPv4() : remote), 403,
            "Set an admin token before exposing AI Studio.");
    }
    var origin = request.Headers.Origin.ToString();
    if (origin.Length > 0)
        Input.Require(origins.Contains(origin) || origin == localOrigin || origin == $"http://localhost:{port}", 403, "Browser origin is not configured.");
    http.Response.Headers.CacheControl = "no-store";
    if (method == "GET" && path == "/api/health")
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await Sql.ExecuteAsync(conn, null, "SELECT 1", [], ct);
        return Results.Json(new { status = "ok", runtime = "dotnet", authenticated = !string.IsNullOrEmpty(adminToken), build });
    }
    var token = Input.Bearer(request);
    if (path == "/api/relay/events")
    {
        Input.Require(method == "GET", 405, "Use GET.");
        var runner = await relay.RunnerAsync(token, ct);
        await wake.StreamAsync(http, runner.GuidValue("companyId"));
        return Results.Empty;
    }
    if (path.StartsWith("/api/cluster/", StringComparison.Ordinal))
    {
        Input.Require(method == "POST", 405, "Use POST.");
        return Results.Json(await cluster.InternalAsync(path["/api/cluster/".Length..], token, await ReadBodyAsync(request, ct), ct));
    }
    if (path.StartsWith("/api/relay/", StringComparison.Ordinal) || path.StartsWith("/api/run-tools/", StringComparison.Ordinal))
    {
        Input.Require(method == "POST", 405, "Use POST.");
        var command = await ReadBodyAsync(request, ct);
        if (cluster.IsFollower) return Results.Json(await cluster.ForwardAsync(path, token, command, ct));
        return Results.Json(await cluster.WriteAsync(() => path.StartsWith("/api/relay/", StringComparison.Ordinal)
            ? relay.RouteAsync(path, token, command, ct) : relay.ToolAsync(path, token, command, ct)));
    }

    if (ActivityApi.IsApprovals(path))
        return Results.Json(await activities.ApprovalsAsync(cluster, path, method, token,
            method == "POST" ? await ReadBodyAsync(request, ct) : default, ct));

    if (ChatApi.Matches(path))
    {
        var command = method == "POST" ? await ReadBodyAsync(request, ct) : default;
        if (method == "POST" && cluster.IsFollower)
            return Results.Json(await cluster.ForwardAsync(path, token, command, ct));
        return Results.Json(await chats.RouteAsync(cluster, request, method, token,
            string.IsNullOrEmpty(adminToken) ? token.Length == 0 : Input.Matches(token, adminToken), command, ct));
    }

    Input.Require(string.IsNullOrEmpty(adminToken) || Input.Matches(token, adminToken), 401, "Enter your admin token to continue.");
    if (path == "/api/document-templates")
    {
        Input.Require(method == "GET", 405, "Use GET.");
        return Results.Json(await DocumentTemplates.ListAsync(ct));
    }
    if (path == "/api/markdown")
    {
        Input.Require(method == "POST", 405, "Use POST.");
        return Results.Json(DocumentMarkdown.Render(await ReadBodyAsync(request, ct)));
    }
    if (path == "/api/local-folders/pick")
    {
        LocalAccounts.RequireLocal(request);
        Input.Require(method == "POST", 405, "Use POST.");
        await ReadBodyAsync(request, ct);
        return Results.Json(await LocalFolderPicker.PickAsync(ct));
    }
    if (ActivityApi.Matches(path))
        return Results.Json(await activities.RouteAsync(cluster, path, method,
            method == "POST" ? await ReadBodyAsync(request, ct) : default, ct));
    if (ActivityWatchers.Matches(path))
        return Results.Json(await watchers.RouteAsync(cluster, path, method,
            method is "POST" or "PATCH" ? await ReadBodyAsync(request, ct) : default, ct));
    if (path == "/api/local-accounts" || path.StartsWith("/api/local-accounts/", StringComparison.Ordinal))
    {
        LocalAccounts.RequireLocal(request);
        var accountPath = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (accountPath is ["api", "local-accounts"] && method == "GET")
            return Results.Json(await accounts.ListAsync(ct));
        if (accountPath is ["api", "local-accounts", "routing-profiles"] && method == "GET")
            return Results.Json(accounts.RoutingProfiles());
        if (accountPath is ["api", "local-accounts", "routing-profiles", var routingProfile] && method == "PUT")
            return Results.Json(accounts.SaveRoutingProfile(routingProfile, await ReadBodyAsync(request, ct)));
        if (accountPath is ["api", "local-accounts", "profiles", var modelAccount, "models"] && method == "GET")
            return Results.Json(await accounts.ModelsAsync(modelAccount, ct));
        if (accountPath is ["api", "local-accounts", "usage"] && method == "GET")
            return Results.Json(await accounts.UsageAsync(database, cluster.NodeId, ct));
        if (accountPath is ["api", "local-accounts", "sign-in"] && method == "POST")
            return Results.Json(accounts.Begin(await ReadBodyAsync(request, ct), app.Lifetime.ApplicationStopping));
        if (accountPath is ["api", "local-accounts", "profiles", var profile] && method == "PATCH")
            return Results.Json(accounts.UpdateProfile(profile, await ReadBodyAsync(request, ct)));
        if (accountPath is ["api", "local-accounts", "sign-in", var signIn])
        {
            var id = Input.Id(signIn, "Sign-in session");
            if (method == "GET") return Results.Json(accounts.Status(id));
            if (method == "POST") return Results.Json(await accounts.CodeAsync(id, await ReadBodyAsync(request, ct)));
            if (method == "DELETE") return Results.Json(accounts.Cancel(id));
        }
        throw new ApiError(404, "Local account action not found.");
    }
    if (path == "/api/sync" && method == "GET") return Results.Json(await cluster.StatusAsync(ct));
    if (path == "/api/sync/promote" && method == "POST")
    {
        await ReadBodyAsync(request, ct);
        return Results.Json(await cluster.PromoteAsync(ct));
    }
    if (Organization.Matches(path))
        return Results.Json(await organization.RouteAsync(cluster, path, method,
            method is "POST" or "PATCH" ? await ReadBodyAsync(request, ct) : default, ct));
    if (CompanyRepositories.Matches(path))
        return Results.Json(await companyRepositories.RouteAsync(cluster, request, path, method,
            method is "POST" or "PATCH" ? await ReadBodyAsync(request, ct) : default, ct));
    if (BusinessContext.Matches(path))
        return Results.Json(await businessContext.RouteAsync(cluster, path, method,
            method == "POST" ? await ReadBodyAsync(request, ct) : default, ct));
    if (ContextEndpoints.Matches(path))
        return Results.Json(await ContextEndpoints.RouteAsync(contextStore, cluster, path, method,
            method is "POST" or "PATCH" ? await ReadBodyAsync(request, ct) : default, request.Query, ct));

    if (method == "POST" && path.Split('/', StringSplitOptions.RemoveEmptyEntries) is ["api", "companies", var issuesCompany, "issue-browser"])
        return Results.Json(await studio.BrowseIssuesAsync(Input.Id(issuesCompany), await ReadBodyAsync(request, ct), ct));

    if (method == "GET")
    {
        var match = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        object? found = null;
        if (match is ["api", "work", var workId]) found = await cluster.DraftWorkAsync(Input.Id(workId), ct);
        found ??= await studio.RouteAsync(method, path, default, ct);
        if (found is Dictionary<string, object?> summary && summary.GetValueOrDefault("company") is Dictionary<string, object?> company)
            await cluster.OverlayDraftsAsync(company.GuidValue("id"), summary, ct);
        return Results.Json(found);
    }

    var body = method is "POST" or "PATCH" ? await ReadBodyAsync(request, ct) : default;
    if (cluster.IsFollower)
    {
        Input.Require(method == "POST", 409, "This action requires the current master.");
        return Results.Json(await cluster.QueueOfflineAsync(path, body, ct));
    }
    return Results.Json(await cluster.WriteAsync(() => studio.RouteAsync(method, path, body, ct)));
});

await app.StartAsync();
var stop = app.Lifetime.ApplicationStopping;
var tasks = new List<Task> { wake.ListenAsync(stop), MaintainAsync(studio, watchers, database, cluster, stop), conversationJobs.RunAsync(cluster, stop), prWatches.RunAsync(cluster, stop) };
if (Env("STUDIO_LOCAL_RUNNER", "1") != "0")
    tasks.Add(RunLocalWorkersAsync(database, cluster, localOrigin, profilePath, stop));
if (Uri.TryCreate(Environment.GetEnvironmentVariable("STUDIO_GATEWAY_URL"), UriKind.Absolute, out var gateway))
    tasks.Add(GatewayPeer.RunAsync(gateway, new Uri(localOrigin), cluster.ReadGatewayLeaderAsync, stop));
if (!headless) OpenWindow(localOrigin);
await app.WaitForShutdownAsync();
try { await Task.WhenAll(tasks); }
catch (OperationCanceledException) when (stop.IsCancellationRequested) { }

static string Env(string name, string fallback) =>
    Environment.GetEnvironmentVariable(name)?.Trim() is { Length: > 0 } val ? val : fallback;

static bool IsLoopbackHost(string name) => name == "localhost" ||
    IPAddress.TryParse(name.Trim('[', ']'), out var ip) && IPAddress.IsLoopback(ip);

static void LoadLocalEnvironment()
{
    if (!File.Exists(".env")) return;
    foreach (var row in File.ReadLines(".env"))
    {
        var line = row.Trim();
        var equals = line.IndexOf('=');
        if (line.StartsWith('#') || equals <= 0) continue;
        var name = line[..equals].Trim();
        var value = line[(equals + 1)..].Trim();
        if (value.Length >= 2 && (value[0] is '\'' or '"') && value[0] == value[^1]) value = value[1..^1];
        if (Environment.GetEnvironmentVariable(name) is null) Environment.SetEnvironmentVariable(name, value);
    }
}

static string NpgsqlConnectionString(string raw)
{
    if (!raw.StartsWith("postgres://", StringComparison.OrdinalIgnoreCase) &&
        !raw.StartsWith("postgresql://", StringComparison.OrdinalIgnoreCase)) return raw;
    var uri = new Uri(raw);
    var user = uri.UserInfo.Split(':', 2);
    var cs = new NpgsqlConnectionStringBuilder
    {
        Host = uri.Host,
        Port = uri.Port < 0 ? 5432 : uri.Port,
        Database = Uri.UnescapeDataString(uri.AbsolutePath.TrimStart('/')),
        Username = Uri.UnescapeDataString(user[0]),
        Password = user.Length == 2 ? Uri.UnescapeDataString(user[1]) : ""
    };
    foreach (var item in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
    {
        var parts = item.Split('=', 2);
        if (parts.Length != 2) continue;
        var value = Uri.UnescapeDataString(parts[1].Replace('+', ' '));
        if (parts[0] == "sslmode") cs.SslMode = Enum.Parse<SslMode>(value.Replace("-", ""), true);
        if (parts[0] == "options") cs.Options = value;
    }
    return cs.ConnectionString;
}

static async Task MigrateAsync(NpgsqlDataSource database)
{
    await using var conn = await database.OpenConnectionAsync();
    await using var tx = await conn.BeginTransactionAsync();
    await Sql.ExecuteAsync(conn, tx, "SELECT pg_advisory_xact_lock(7664317)", []);
    var sql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "schema.sql"));
    await Sql.ExecuteAsync(conn, tx, sql, []);
    var watcherSql = await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory, "Activities", "watchers.sql"));
    await Sql.ExecuteAsync(conn, tx, watcherSql, []);
    await tx.CommitAsync();
}

static async Task<JsonElement> ReadBodyAsync(HttpRequest request, CancellationToken ct)
{
    Input.Require(request.ContentType?.Split(';')[0].Trim() == "application/json", 415, "Use application/json.");
    var body = await JsonSerializer.DeserializeAsync<JsonElement>(request.Body, cancellationToken: ct);
    Input.Require(body.ValueKind == JsonValueKind.Object, 400, "Send a JSON object.");
    return body;
}

static void OpenWindow(string url)
{
    var executable = Environment.ProcessPath ?? throw new InvalidOperationException("Can't find AI Studio executable.");
    var command = new ProcessStartInfo(executable) { UseShellExecute = false };
    if (Path.GetFileNameWithoutExtension(executable) == "dotnet")
        command.ArgumentList.Add(typeof(Program).Assembly.Location);
    command.ArgumentList.Add("--desktop-window");
    command.ArgumentList.Add(url);
    using var process = Process.Start(command);
}

static async Task MaintainAsync(StudioApi studio, ActivityWatchers watchers, NpgsqlDataSource database, Cluster cluster, CancellationToken ct)
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(2));
    while (await timer.WaitForNextTickAsync(ct))
    {
        try
        {
            await ChatImageUploads.ExpireAsync(database, ct);
            if (!cluster.IsLeader) continue;
            await cluster.WriteAsync(async () =>
            {
                await studio.MaintainAsync(ct);
                await watchers.TickAsync(ct);
                return null;
            });
        }
        catch (ApiError error) when (error.Status == 409) { }
        catch (Exception error) when (error is not OperationCanceledException) { Console.Error.WriteLine($"Maintenance: {error.Message}"); }
    }
}

static async Task RunLocalWorkersAsync(NpgsqlDataSource database, Cluster cluster, string origin, string? profilePath, CancellationToken ct)
{
    using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
    var workers = new Dictionary<Guid, Task>();
    try
    {
        do
        {
            try
            {
                List<Dictionary<string, object?>> companies;
                await using (var conn = await database.OpenConnectionAsync(ct))
                    companies = await Sql.ManyAsync(conn, null, "SELECT id FROM companies ORDER BY created_at", [], ct);
                foreach (var company in companies)
                {
                    var companyId = company.GuidValue("id");
                    if (workers.TryGetValue(companyId, out var running) && !running.IsCompleted) continue;
                    var token = Input.Token();
                    await cluster.RegisterLocalAsync(companyId, $"{Environment.MachineName} (built in)", token, ct);
                    workers[companyId] = ObserveWorkerAsync(origin, token, profilePath, ct);
                }
            }
            catch (Exception error) when (error is not OperationCanceledException) { Console.Error.WriteLine($"Local runner: {error.Message}"); }
        } while (await timer.WaitForNextTickAsync(ct));
    }
    finally { await Task.WhenAll(workers.Values); }
}

static async Task ObserveWorkerAsync(string origin, string token, string? profile, CancellationToken ct)
{
    try { await RelayWorker.RunAsync(origin, token, profile, ct); }
    catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    catch (Exception error) { Console.Error.WriteLine($"Local runner: {error.Message}"); }
}
