using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiStudio.Relay;

internal sealed record ProviderProfile(string Id, string Harness, string Account, string? Command,
    IReadOnlyDictionary<string, string> Environment, string? SandboxMode, string? Model = null, string? ReasoningEffort = null, string? Security = null, bool NativeChatImages = false, bool ChatCompletionOnly = false)
{
    internal const string WorkspaceSandbox = "workspace-write";
    internal const string FullAccess = "danger-full-access";
}
internal sealed record RelayConfig(IReadOnlyDictionary<string, ProviderProfile> Profiles,
    IReadOnlyDictionary<string, string> Repositories, string WorkspaceRoot, IReadOnlyDictionary<string, RoutingProfile> RoutingProfiles);

internal sealed class RelayConfigFile(string? profilePath)
{
    private const string DefaultConfiguration = """{"profiles":[]}""";

    private static readonly string[] StandardVariables =
    [
        "PATH", "Path", "HOME", "USER", "LOGNAME", "SHELL", "TMPDIR", "TEMP", "TMP", "SystemRoot",
        "WINDIR", "ComSpec", "PATHEXT", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "LANG", "LC_ALL", "SSH_AUTH_SOCK", "TZ"
    ];
    private static readonly HashSet<string> ProfileDirectories = new(StringComparer.OrdinalIgnoreCase)
        { "CODEX_HOME", "CLAUDE_CONFIG_DIR", "CLAUDE_SECURESTORAGE_CONFIG_DIR", "COPILOT_HOME", "XDG_CONFIG_HOME" };
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly string path = Path.GetFullPath(profilePath ?? "relay.local.json");
    private RelayConfig? current;
    private string? attempted;

    public async Task<RelayConfig> LoadAsync(CancellationToken cancellationToken)
    {
        var source = File.Exists(path) ? await File.ReadAllTextAsync(path, cancellationToken) : DefaultConfiguration;
        if (source == attempted && current is not null) return current;
        attempted = source;
        try
        {
            current = await ParseAsync(source, cancellationToken);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            Console.Error.WriteLine($"Relay configuration: {error.Message}");
            current ??= await ParseAsync(DefaultConfiguration, cancellationToken);
        }
        return current;
    }

    public static async Task<string> ReadTokenAsync(string profilePath, CancellationToken cancellationToken)
    {
        var token = Environment.GetEnvironmentVariable("AI_STUDIO_RELAY_TOKEN")?.Trim();
        if (!string.IsNullOrEmpty(token)) return token;
        var path = Path.GetFullPath(profilePath);
        var source = await File.ReadAllTextAsync(path, cancellationToken);
        var settings = Deserialize(source);
        if (!string.IsNullOrWhiteSpace(settings.TokenFile))
        {
            token = (await File.ReadAllTextAsync(LocalPath(settings.TokenFile, Path.GetDirectoryName(path)!),
                cancellationToken)).Trim();
        }
        return !string.IsNullOrEmpty(token) ? token
            : throw new InvalidOperationException("Set AI_STUDIO_RELAY_TOKEN or configure tokenFile.");
    }

    private async Task<RelayConfig> ParseAsync(string source, CancellationToken cancellationToken)
    {
        var settings = Deserialize(source);
        var root = Path.GetDirectoryName(path)!;
        var profiles = new Dictionary<string, ProviderProfile>(StringComparer.Ordinal);
        foreach (var profile in settings.Profiles ?? [])
        {
            if (profile.Harness == "demo" && settings.EnableDemoProfile is not true) continue;
            if (profile.Id is null || !Regex.IsMatch(profile.Id, @"\A[a-zA-Z0-9_-]{1,64}\z") || profiles.ContainsKey(profile.Id))
                throw new InvalidOperationException("Profiles require distinct IDs containing letters, digits, underscores, or hyphens.");
            if (profile.Harness is not ("codex" or "claude" or "copilot" or "demo") || string.IsNullOrWhiteSpace(profile.Account))
                throw new InvalidOperationException($"Profile {profile.Id} needs a supported harness and account label.");
            if (profile.SandboxMode is not null && (profile.Harness != "codex" ||
                profile.SandboxMode is not (ProviderProfile.WorkspaceSandbox or ProviderProfile.FullAccess)))
                throw new InvalidOperationException($"Profile {profile.Id} has an invalid Codex execution sandbox mode.");
            if (profile.ChatCompletionOnly && profile.Harness != "codex")
                throw new InvalidOperationException($"Profile {profile.Id} can only enable completion-only Chat for Codex.");
            var sandbox = profile.Harness == "codex" ? profile.SandboxMode ?? ProviderProfile.WorkspaceSandbox : null;
            profiles.Add(profile.Id, new ProviderProfile(profile.Id, profile.Harness, profile.Account, profile.Command,
                ProcessEnvironment(profile, root), sandbox, NativeChatImages: profile.Harness == "codex" && profile.NativeChatImages, ChatCompletionOnly: profile.ChatCompletionOnly));
        }

        var repositories = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (alias, repository) in settings.Repositories ?? [])
        {
            var local = LocalPath(repository, root);
            var sourcePath = (await GitWorkspace.GitAsync(local, ["rev-parse", "--show-toplevel"], cancellationToken)).Trim();
            if (!Directory.Exists(sourcePath)) throw new InvalidOperationException($"{alias} is not a Git checkout.");
            repositories.Add(alias, sourcePath);
        }
        var accounts = profiles.ToDictionary(entry => entry.Key, entry => entry.Value.Harness, StringComparer.Ordinal);
        var routing = (settings.RoutingProfiles ?? []).Select(row =>
            RoutingProfile.Read(row, Input.Text(Input.Property(row, "id"), "Profile ID", 64), accounts))
            .ToDictionary(profile => profile.Id, StringComparer.Ordinal);
        if (routing.Keys.Any(profiles.ContainsKey)) throw new InvalidOperationException("Routing profile IDs must differ from account IDs.");
        return new RelayConfig(profiles, repositories, LocalPath(settings.WorkspaceRoot ?? "workspaces", root), routing);
    }

    private static Configuration Deserialize(string source) => JsonSerializer.Deserialize<Configuration>(source, Json)
        ?? throw new InvalidOperationException("Expected a JSON relay configuration.");

    private static string LocalPath(string value, string root)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new InvalidOperationException("A local path is missing.");
        if (value.StartsWith("~/") || value.StartsWith("~\\"))
            return Path.GetFullPath(value[2..], Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        return Path.GetFullPath(value, root);
    }

    private static Dictionary<string, string> ProcessEnvironment(Profile profile, string root)
    {
        var result = new Dictionary<string, string>(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);
        foreach (var key in StandardVariables.Concat(profile.CopyEnv ?? []))
        {
            CheckVariable(key);
            if (Environment.GetEnvironmentVariable(key) is { } value) result[key] = value;
        }
        foreach (var (key, value) in profile.Env ?? [])
        {
            CheckVariable(key);
            result[key] = ProfileDirectories.Contains(key) ? LocalPath(value, root) : value;
        }
        foreach (var (key, source) in profile.EnvFrom ?? [])
        {
            CheckVariable(key);
            CheckVariable(source);
            var value = Environment.GetEnvironmentVariable(source);
            if (string.IsNullOrEmpty(value)) throw new InvalidOperationException($"Profile {profile.Id} requires local variable {source}.");
            result[key] = ProfileDirectories.Contains(key) ? LocalPath(value, root) : value;
        }
        return result;
    }

    private static void CheckVariable(string key)
    {
        if (key.StartsWith("AI_STUDIO_", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Relay credentials cannot be passed to the harness.");
        if (!Regex.IsMatch(key, @"\A[A-Za-z_][A-Za-z0-9_]*\z"))
            throw new InvalidOperationException($"Invalid environment variable name \"{key}\".");
    }

    private sealed record Configuration(string? TokenFile, string? WorkspaceRoot,
        Dictionary<string, string>? Repositories, Profile[]? Profiles, JsonElement[]? RoutingProfiles, bool? EnableDemoProfile);
    private sealed record Profile(string? Id, string? Harness, string? Account, string? Command,
        Dictionary<string, string>? Env, string[]? CopyEnv, Dictionary<string, string>? EnvFrom, string? SandboxMode, bool NativeChatImages = false, bool ChatCompletionOnly = false);
}
