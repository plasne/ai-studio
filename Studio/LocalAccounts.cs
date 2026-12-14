using AiStudio.Relay;
using System.Diagnostics;
using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static AiStudio.Input;
using static AiStudio.ProfileEditor;

namespace AiStudio;

internal sealed partial class LocalAccounts(string? profilePath)
{
    private readonly string _profilePath = Path.GetFullPath(profilePath ?? "relay.local.json");
    private readonly object _gate = new();
    private readonly HashSet<string> _signedIn = new(StringComparer.Ordinal);
    private Login? _login;
    private const string ClaudeCredentialsDirectory = "CLAUDE_SECURESTORAGE_CONFIG_DIR";

    [GeneratedRegex(@"\A[a-z0-9][a-z0-9-]{0,42}\z", RegexOptions.CultureInvariant)]
    private static partial Regex AccountId();

    [GeneratedRegex(@"https://[^\s<>""]+", RegexOptions.CultureInvariant)]
    private static partial Regex SignInUrl();

    [GeneratedRegex(@"\b[A-Z0-9]{4}-[A-Z0-9]{4}\b", RegexOptions.CultureInvariant)]
    private static partial Regex DeviceCode();

    [GeneratedRegex(@"\x1b\[[0-?]*[ -/]*[@-~]", RegexOptions.CultureInvariant)]
    private static partial Regex Ansi();

    internal static void RequireLocal(HttpRequest request)
    {
        var peer = request.HttpContext.Connection.RemoteIpAddress;
        var host = request.Host.Host.Trim('[', ']');
        Require(peer is not null && IPAddress.IsLoopback(peer.IsIPv4MappedToIPv6 ? peer.MapToIPv4() : peer)
            && (host is "localhost" or "127.0.0.1" or "::1")
            && !request.Headers.ContainsKey("Forwarded") && !request.Headers.ContainsKey("X-Forwarded-For")
            && !request.Headers.ContainsKey("X-Forwarded-Host") && !request.Headers.ContainsKey("X-Forwarded-Proto"),
            403, "Open AI Studio directly on this computer.");
    }

    private static readonly string[] CredentialVariables =
    [
        "OPENAI_API_KEY", "CODEX_API_KEY", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "CLAUDE_CODE_OAUTH_TOKEN",
        "COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"
    ];

    public async Task<object> ListAsync(CancellationToken ct)
    {
        var profiles = Read(_profilePath)["profiles"]!.AsArray().OfType<JsonObject>();
        using var checks = new SemaphoreSlim(6);
        var items = await Task.WhenAll(profiles.Select(async profile =>
        {
            var id = (string?)profile["id"];
            var harness = (string?)profile["harness"];
            if (id is null || harness is not ("codex" or "claude" or "copilot")) return null;
            var credentialOverride = HasCredentialOverride(profile);
            var directory = (string?)profile["env"]?[DirectoryVariable(harness)];
            var credentialsDirectory = (string?)profile["env"]?[ClaudeCredentialsDirectory];
            string? status;
            lock (_gate) status = _signedIn.Contains(id) ? "signed-in" : null;
            if (!credentialOverride && harness != "copilot")
            {
                await checks.WaitAsync(ct);
                try
                {
                    status = await CheckAsync(harness, directory, credentialsDirectory, ct);
                }
                catch (Exception error) when (error is System.ComponentModel.Win32Exception or IOException or JsonException)
                {
                    status = error is System.ComponentModel.Win32Exception ? "unavailable" : "unverified";
                }
                finally { checks.Release(); }
            }
            var sandboxMode = harness == "codex" ? (string?)profile["sandboxMode"] ?? ProviderProfile.WorkspaceSandbox : null;
            return new { id, harness, account = (string?)profile["account"] ?? id,
                status = credentialOverride ? "managed" : status ?? "unverified", sandboxMode };
        }));
        return new { profiles = items.Where(item => item is not null) };
    }

    public object RoutingProfiles() => new { profiles = Read(_profilePath)["routingProfiles"] as JsonArray ?? new JsonArray() };

    public object SaveRoutingProfile(string id, JsonElement body) => ProfileEditor.SaveRoutingProfile(_profilePath, id, body);

    private static bool HasCredentialOverride(JsonNode profile) =>
        profile["envFrom"] is not null || profile["copyEnv"] is not null ||
        CredentialVariables.Any(variable => profile["env"]?[variable] is not null);

    public object Begin(JsonElement body, CancellationToken stopping)
    {
        var harness = body.Property("harness").Choice("Harness", "codex", "claude", "copilot");
        var existingId = body.Property("profileId").Optional();
        var slug = body.Property("accountId").Text("Account ID", 43, false);
        var label = body.Property("account").Text("Display name", 140, false);
        lock (_gate)
        {
            Require(_login is not { Status: "running" }, 409, "Finish or cancel the current sign-in before starting another.");
            var profiles = Read(_profilePath)["profiles"]!.AsArray();
            var add = existingId is null;
            var id = existingId ?? $"{harness}-{(slug.Length == 0 ? Guid.NewGuid().ToString("N") : slug)}";
            string? directory;
            string? credentialsDirectory;
            if (add)
            {
                Require(label.Length > 0, 400, "Enter an account name.");
                Require(slug.Length == 0 || AccountId().IsMatch(slug), 400,
                    "An account ID may use lowercase letters, digits, and hyphens.");
                Require(!profiles.Any(p => (string?)p?["id"] == id), 409, "That account ID is already in use.");
                directory = Path.Combine(Path.GetDirectoryName(_profilePath)!, ".local", "accounts", harness, Guid.NewGuid().ToString("N"));
                if (OperatingSystem.IsWindows()) Directory.CreateDirectory(directory);
                else Directory.CreateDirectory(directory, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
                credentialsDirectory = harness == "claude" ? directory : null;
            }
            else
            {
                var existing = profiles.FirstOrDefault(p => (string?)p?["id"] == id && (string?)p?["harness"] == harness)
                    ?? throw new ApiError(404, "Account profile not found.");
                Require(!HasCredentialOverride(existing), 409,
                    "This profile uses externally supplied credentials. Manage its login on the runner.");
                label = (string?)existing["account"] ?? id;
                directory = (string?)existing["env"]?[DirectoryVariable(harness)];
                credentialsDirectory = (string?)existing["env"]?[ClaudeCredentialsDirectory];
            }
            var login = new Login(Guid.NewGuid(), harness, id, label, directory, credentialsDirectory, add, stopping);
            _login = login;
            _ = RunAsync(login);
            return View(login);
        }
    }

    public object UpdateProfile(string id, JsonElement body)
    {
        var name = body.Property("account");
        var mode = body.Property("sandboxMode");
        Require(name.ValueKind != JsonValueKind.Undefined || mode.ValueKind != JsonValueKind.Undefined,
            400, "Choose a profile setting to update.");
        var account = name.ValueKind == JsonValueKind.Undefined ? null : name.Text("Account name", 140);
        var sandboxMode = mode.ValueKind == JsonValueKind.Undefined ? null
            : mode.Choice("Sandbox mode", ProviderProfile.WorkspaceSandbox, ProviderProfile.FullAccess);
        UpdateAccount(_profilePath, id, account, sandboxMode);
        return new { ok = true };
    }

    public object Status(Guid id)
    {
        lock (_gate) return View(Get(id));
    }

    public async Task<object> CodeAsync(Guid id, JsonElement body)
    {
        var code = body.Property("code").Text("One-time code", 512);
        Require(!code.Any(char.IsControl), 400, "Enter a single-line one-time code.");
        Login login;
        StreamWriter input;
        lock (_gate)
        {
            login = Get(id);
            Require(login.Harness == "claude" && login.Status == "running" && login.Input is not null,
                409, "There’s no Claude sign-in waiting for a code.");
            input = login.Input!;
        }
        try
        {
            await input.WriteLineAsync(code);
            await input.FlushAsync();
        }
        catch (IOException)
        {
            throw new ApiError(409, "The sign-in is no longer accepting a code.");
        }
        lock (_gate) return View(login);
    }

    public object Cancel(Guid id)
    {
        lock (_gate)
        {
            var login = Get(id);
            if (login.Status == "running") login.Stop.Cancel();
            return View(login);
        }
    }

    private async Task RunAsync(Login login)
    {
        try
        {
            var info = StartInfo(login.Harness, login.Directory, login.CredentialsDirectory, login.Harness switch
            {
                "claude" => ["auth", "login", "--claudeai"],
                "copilot" => ["login", "--device-code"],
                _ => ["login"]
            });
            using var child = Process.Start(info) ?? throw new IOException("The provider CLI could not start.");
            lock (_gate) login.Input = child.StandardInput;
            using var cancel = login.Stop.Token.Register(() =>
            {
                try { if (!child.HasExited) child.Kill(entireProcessTree: true); }
                catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { }
            });
            await Task.WhenAll(ReadHintsAsync(child.StandardOutput, login), ReadHintsAsync(child.StandardError, login), child.WaitForExitAsync(login.Stop.Token));
            login.Stop.Token.ThrowIfCancellationRequested();
            Require(child.ExitCode == 0, 409, "The provider did not complete sign-in. Start a new sign-in and finish authorization in the browser.");
            if (login.Add) SaveAccount(login.ProfileId, login.Harness, login.Label, login.Directory!, _profilePath);
            lock (_gate)
            {
                _signedIn.Add(login.ProfileId);
                login.Status = "succeeded";
            }
        }
        catch (OperationCanceledException)
        {
            lock (_gate) login.Status = "canceled";
        }
        catch (Exception error)
        {
            lock (_gate)
            {
                login.Status = "failed";
                login.Error = error switch
                {
                    System.ComponentModel.Win32Exception => "The provider CLI could not be found or started on this machine.",
                    ApiError => error.Message,
                    InvalidOperationException => error.Message,
                    _ => "AI Studio could not complete sign-in or save the local profile."
                };
            }
        }
        finally
        {
            lock (_gate)
            {
                login.Input = null;
                login.Stop.Dispose();
            }
        }
    }

    private ProcessStartInfo StartInfo(string harness, string? directory, string? credentialsDirectory, string[] args)
    {
        var info = new ProcessStartInfo(harness)
        {
            WorkingDirectory = Path.GetDirectoryName(_profilePath)!,
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true
        };
        foreach (var argument in args) info.ArgumentList.Add(argument);
        foreach (var key in CredentialVariables)
            info.Environment.Remove(key);
        SetDirectory(DirectoryVariable(harness), directory);
        if (harness == "claude") SetDirectory(ClaudeCredentialsDirectory, credentialsDirectory);
        return info;

        void SetDirectory(string variable, string? path)
        {
            info.Environment.Remove(variable);
            if (string.IsNullOrWhiteSpace(path)) return;
            info.Environment[variable] = path.StartsWith("~/", StringComparison.Ordinal) || path.StartsWith("~\\", StringComparison.Ordinal)
                ? Path.GetFullPath(path[2..], Environment.GetFolderPath(Environment.SpecialFolder.UserProfile))
                : Path.GetFullPath(path, info.WorkingDirectory);
        }
    }

    private async Task<string> CheckAsync(string harness, string? directory, string? credentialsDirectory, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(4));
        using var child = Process.Start(StartInfo(harness, directory, credentialsDirectory, harness == "codex" ? ["login", "status"] : ["auth", "status"]))!;
        using var terminate = limit.Token.Register(() => { try { if (!child.HasExited) child.Kill(true); } catch (Exception error) when (error is InvalidOperationException or System.ComponentModel.Win32Exception) { } });
        var output = child.StandardOutput.ReadToEndAsync(limit.Token);
        var errors = child.StandardError.ReadToEndAsync(limit.Token);
        try
        {
            await Task.WhenAll(output, errors, child.WaitForExitAsync(limit.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { return "unverified"; }
        if (harness == "codex") return child.ExitCode == 0 ? "signed-in" : "signed-out";
        using var document = JsonDocument.Parse(await output);
        return document.RootElement.Property("loggedIn").ValueKind == JsonValueKind.True ? "signed-in" : "signed-out";
    }

    private async Task ReadHintsAsync(StreamReader reader, Login login)
    {
        while (await reader.ReadLineAsync(login.Stop.Token) is { } raw)
        {
            var line = Ansi().Replace(raw, "");
            lock (_gate)
            {
                foreach (Match found in SignInUrl().Matches(line))
                {
                    var url = found.Value.TrimEnd('.', ',', ')', ']', ';');
                    if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && AllowedProviderHost(login.Harness, uri))
                        login.Url = uri.AbsoluteUri;
                }
                if (login.Harness == "copilot" && DeviceCode().Match(line) is { Success: true } code)
                    login.DeviceCode = code.Value;
            }
        }
    }

    private static bool AllowedProviderHost(string harness, Uri uri)
    {
        if (uri.Scheme != "https" || !string.IsNullOrEmpty(uri.UserInfo) || !uri.IsDefaultPort) return false;
        var roots = harness switch
        {
            "claude" => new[] { "claude.ai", "anthropic.com", "claude.com" },
            "copilot" => ["github.com"],
            _ => ["openai.com", "chatgpt.com"]
        };
        return roots.Any(root => uri.Host == root || uri.Host.EndsWith("." + root, StringComparison.Ordinal));
    }

    private Login Get(Guid id) => _login?.Id == id ? _login : throw new ApiError(404, "Sign-in session not found.");
    private static object View(Login login) => new
    {
        login.Id, login.Harness, login.ProfileId, account = login.Label, login.Status, login.Error,
        url = login.Status == "running" ? login.Url : null,
        deviceCode = login.Status == "running" ? login.DeviceCode : null,
        acceptsCode = login.Harness == "claude" && login.Status == "running" && login.Input is not null
    };

    private sealed class Login(Guid id, string harness, string profileId, string label, string? directory, string? credentialsDirectory,
        bool add, CancellationToken stopping)
    {
        public Guid Id { get; } = id;
        public string Harness { get; } = harness;
        public string ProfileId { get; } = profileId;
        public string Label { get; } = label;
        public string? Directory { get; } = directory;
        public string? CredentialsDirectory { get; } = credentialsDirectory;
        public bool Add { get; } = add;
        public CancellationTokenSource Stop { get; } = Deadline(stopping);
        public StreamWriter? Input { get; set; }
        public string Status { get; set; } = "running";
        public string? Url { get; set; }
        public string? DeviceCode { get; set; }
        public string? Error { get; set; }

        private static CancellationTokenSource Deadline(CancellationToken stopping)
        {
            var source = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            source.CancelAfter(TimeSpan.FromMinutes(10));
            return source;
        }
    }
}
