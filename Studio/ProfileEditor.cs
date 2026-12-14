using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace AiStudio;

internal static class ProfileEditor
{
    private static readonly object WriteGate = new();

    public static string DirectoryVariable(string harness) => harness switch
    {
        "codex" => "CODEX_HOME", "claude" => "CLAUDE_CONFIG_DIR", "copilot" => "COPILOT_HOME",
        _ => throw new InvalidOperationException("Choose a supported harness.")
    };

    public static JsonObject Read(string file)
    {
        var source = File.Exists(file) ? File.ReadAllText(file) : """{"profiles":[]}""";
        var settings = JsonNode.Parse(source) as JsonObject ??
            throw new InvalidOperationException("Relay profile config must be a JSON object.");
        if (settings["profiles"] is not JsonArray)
            throw new InvalidOperationException("Relay config needs a profiles array.");
        return settings;
    }

    public static void AddClaude(string id, string account, string directory, string file)
        => SaveAccount(id, "claude", account, directory, file, allowExisting: true);

    public static void SaveAccount(string id, string harness, string account, string directory, string file, bool allowExisting = false)
    {
        if (!Regex.IsMatch(id, @"\A[a-zA-Z0-9_-]{1,64}\z") || string.IsNullOrWhiteSpace(account))
            throw new InvalidOperationException("Choose a valid profile ID and display name.");
        var variable = DirectoryVariable(harness);
        lock (WriteGate)
        {
            var settings = Read(file);
            var profiles = settings["profiles"]!.AsArray();
            var profile = profiles.OfType<JsonObject>().FirstOrDefault(p => (string?)p["id"] == id);
            if (profile is not null)
            {
                if (!allowExisting || (string?)profile["harness"] != harness || (string?)profile["env"]?[variable] != directory ||
                    profile["envFrom"]?["CLAUDE_CODE_OAUTH_TOKEN"] is not null)
                    throw new InvalidOperationException($"Profile {id} is already configured with a different login.");
                profile["account"] = account;
            }
            else
            {
                var environment = new JsonObject { [variable] = directory };
                if (harness == "claude" && !allowExisting) environment["CLAUDE_SECURESTORAGE_CONFIG_DIR"] = directory;
                profiles.Add(new JsonObject
                {
                    ["id"] = id, ["harness"] = harness, ["account"] = account, ["env"] = environment
                });
            }
            Write(file, settings);
        }
        Console.WriteLine($"Saved {id}. It will appear on the built-in runner after the configuration reloads.");
    }

    public static void UpdateAccount(string file, string id, string? account, string? sandboxMode)
    {
        lock (WriteGate)
        {
            var settings = Read(file);
            var profile = settings["profiles"]!.AsArray().OfType<JsonObject>().FirstOrDefault(p =>
                (string?)p["id"] == id && (string?)p["harness"] is "codex" or "claude" or "copilot")
                ?? throw new ApiError(404, "Account profile not found.");
            if (sandboxMode is not null)
            {
                Input.Require((string?)profile["harness"] == "codex", 400, "Only Codex execution profiles support this sandbox setting.");
                profile["sandboxMode"] = sandboxMode;
            }
            if (account is not null) profile["account"] = account;
            Write(file, settings);
        }
    }

    public static void MapRepository(string file, string alias, string directory)
    {
        lock (WriteGate) MapRepositoryLocked(file, alias, directory);
    }

    internal static string ResolveRepositoryPath(string file, string value)
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return value.StartsWith("~/", StringComparison.Ordinal) || value.StartsWith("~\\", StringComparison.Ordinal)
            ? Path.GetFullPath(value[2..], home)
            : Path.GetFullPath(value, Path.GetDirectoryName(Path.GetFullPath(file))!);
    }

    private static void MapRepositoryLocked(string file, string alias, string directory)
    {
        var settings = Read(file);
        var repositories = settings["repositories"] as JsonObject;
        if (repositories is null)
        {
            repositories = new JsonObject();
            settings["repositories"] = repositories;
        }
        if ((string?)repositories[alias] is string previous)
        {
            var path = ResolveRepositoryPath(file, previous);
            var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
            if (!string.Equals(Path.TrimEndingDirectorySeparator(path), Path.TrimEndingDirectorySeparator(directory), comparison))
                throw new ApiError(409, "The local runner already uses that alias for a different checkout. Choose a different alias or update the runner mapping.");
            return;
        }
        repositories[alias] = directory;
        Write(file, settings);
    }

    internal static object SaveRoutingProfile(string file, string id, JsonElement body)
    {
        lock (WriteGate)
        {
            var settings = Read(file);
            var accounts = settings["profiles"]!.AsArray().OfType<JsonObject>()
                .ToDictionary(account => (string)account["id"]!, account => (string)account["harness"]!, StringComparer.Ordinal);
            Input.Require(!accounts.ContainsKey(id), 409, "Choose a profile ID different from an account ID.");
            var profile = Relay.RoutingProfile.Read(body, id, accounts);
            if (settings["routingProfiles"] is not JsonArray profiles)
                settings["routingProfiles"] = profiles = new JsonArray();
            var existing = profiles.OfType<JsonObject>().FirstOrDefault(profile => (string?)profile["id"] == id);
            Input.Require(existing is not null || accounts.Count + profiles.Count < 100, 409, "This runner has reached its account and profile limit.");
            var record = JsonSerializer.SerializeToNode(profile, new JsonSerializerOptions(JsonSerializerDefaults.Web));
            if (existing is null) profiles.Add(record); else profiles[profiles.IndexOf(existing)] = record;
            Write(file, settings);
            return profile;
        }
    }

    private static void Write(string file, JsonObject settings)
    {
        var temp = $"{file}.{Guid.NewGuid():N}.token";
        try
        {
            File.WriteAllText(temp, settings.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + Environment.NewLine);
            if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            File.Move(temp, file, overwrite: true);
        }
        finally { if (File.Exists(temp)) File.Delete(temp); }
    }
}
