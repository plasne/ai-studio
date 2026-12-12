using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AiStudio.Relay;

internal sealed record CompanySkillSource(string Alias, string GitDirectory, string Commit, IReadOnlyList<string> SkillDirectories)
{
    public static async Task<CompanySkillSource?> ResolveAsync(RelayConfig config, RelayRun run, CancellationToken ct)
    {
        var savedAlias = run.Checkpoint?.CompanyRepository;
        var savedCommit = run.Checkpoint?.CompanyBaseCommit;
        var request = run.CompanyRepository;
        if (request is null && savedAlias is null && savedCommit is null) return null;
        var alias = request?.Alias ?? savedAlias;
        if (string.IsNullOrWhiteSpace(alias) || (savedAlias is not null && savedAlias != alias))
            throw new InvalidOperationException("The company repository does not match the saved handoff.");
        if (!config.Repositories.TryGetValue(alias, out var source))
            throw new InvalidOperationException($"This relay has no checkout for company repository {alias}.");
        if (savedCommit is not null && (!GitWorkspace.IsCommitId(savedCommit) || (request?.Revision is { } revision
            && GitWorkspace.IsCommitId(revision) && !savedCommit.Equals(revision, StringComparison.OrdinalIgnoreCase))))
            throw new InvalidOperationException("The company repository revision does not match the saved handoff.");

        var reference = savedCommit ?? (string.IsNullOrWhiteSpace(request?.Revision) ? "HEAD" : request.Revision);
        if (reference.Length > 256 || reference.Any(char.IsControl))
            throw new InvalidOperationException("Invalid company repository revision.");
        var result = (await GitWorkspace.GitAsync(source, ["rev-parse", "--verify", "--end-of-options", reference + "^{commit}"],
            ct, outputLimit: 2048, localObjectsOnly: true)).Trim();
        if (!GitWorkspace.IsCommitId(result))
            throw new InvalidOperationException("Invalid company repository commit.");
        var directories = request?.SkillDirectories ?? [];
        if (directories.Length > 100 || directories.Any(path => SkillScopePriority(path) < 0))
            throw new InvalidOperationException("Invalid company skill directory scope.");
        return new CompanySkillSource(alias, source, result, directories.Distinct(StringComparer.Ordinal)
            .OrderBy(SkillScopePriority).ToArray());
    }

    private static int SkillScopePriority(string path)
    {
        var parts = path?.Split('/');
        if (parts is not [var scope, var id, ".agents", "skills"] || !Guid.TryParseExact(id, "D", out var guid) || guid == Guid.Empty)
            return -1;
        return scope switch { "roles" => 0, "teams" => 1, "departments" => 2, _ => -1 };
    }
}

internal sealed class RepositorySkills : IDisposable
{
    private const string Root = ".agents/skills";
    private const int MaxSkills = 64;
    private const int MaxFiles = 384;
    private const int MaxAssetBytes = 256 * 1024;
    private const long MaxPackBytes = 4 * 1024 * 1024;
    private static readonly Regex Slug = new(@"\A[a-z0-9]+(?:-[a-z0-9]+)*\z", RegexOptions.CultureInvariant);
    private static readonly Regex PathSegment = new(@"\A[A-Za-z0-9][A-Za-z0-9_.-]{0,127}\z", RegexOptions.CultureInvariant);
    private static readonly Regex NameField = new("""(?m)^name:[ \t]*(?<name>[a-z0-9-]+|"[a-z0-9-]+"|'[a-z0-9-]+')[ \t]*(?:\#[^\r\n]*)?$""",
        RegexOptions.CultureInvariant);

    private readonly string checkout;
    private readonly List<string> copies = [];
    private readonly List<string> createdDirectories = [];
    private string? pluginDirectory;
    public string? PluginDirectory => pluginDirectory;
    public IReadOnlyList<string> StagedPaths => copies;

    private RepositorySkills(string checkout) => this.checkout = checkout;

    public static async Task<RepositorySkills> PrepareAsync(GitWorkspace workspace, string harness, Action<string> report,
        CancellationToken ct)
    {
        var result = new RepositorySkills(workspace.DirectoryPath);
        try
        {
            var company = workspace.Company is null ? [] : await ReadCompanyPacksAsync(workspace.Company, report, ct);
            if (harness == "claude")
            {
                var work = workspace.BaseCommit is null ? [] : await ReadPackAsync(workspace.DirectoryPath,
                    workspace.BaseCommit, Root, "work", new PackBudget(), report, ct);
                await result.CreateClaudePluginAsync(work, company, report, ct);
            }
            else if (company.Count > 0)
            {
                await result.StageInCheckoutAsync(company, harness, report, ct);
            }
            return result;
        }
        catch
        {
            result.Dispose();
            throw;
        }
    }

    private static async Task<List<Skill>> ReadCompanyPacksAsync(CompanySkillSource company, Action<string> report,
        CancellationToken ct)
    {
        var skills = new Dictionary<string, Skill>(StringComparer.Ordinal);
        var budget = new PackBudget();
        foreach (var root in company.SkillDirectories.Append(Root))
        {
            var pack = await ReadPackAsync(company.GitDirectory, company.Commit, root, "company", budget, report, ct);
            foreach (var skill in pack)
            {
                if (skills.TryAdd(skill.Name, skill)) continue;
                report($"Company skill {skill.Name} from {root} skipped because a higher-priority company pack already provides it.\n");
            }
        }
        return skills.Values.ToList();
    }

    private async Task CreateClaudePluginAsync(List<Skill> work, List<Skill> company, Action<string> report,
        CancellationToken ct)
    {
        var seen = WorkSkillNames([".claude/skills", Root]);
        foreach (var skill in work) seen.Add(skill.Name);
        var extra = DistinctCompanySkills(company, seen, report);
        if (work.Count == 0 && extra.Count == 0) return;

        pluginDirectory = Directory.CreateTempSubdirectory("ai-studio-skill-plugin-").FullName;
        var manifestDirectory = Path.Combine(pluginDirectory, ".claude-plugin");
        Directory.CreateDirectory(manifestDirectory);
        var manifest = JsonSerializer.Serialize(new
        {
            name = "ai-studio-skills", version = "1.0.0", description = "Repository skills selected by AI Studio."
        });
        await File.WriteAllTextAsync(Path.Combine(manifestDirectory, "plugin.json"), manifest, ct);
        var skills = Path.Combine(pluginDirectory, "skills");
        foreach (var skill in work.Concat(extra)) await CopySkillAsync(skill, skills, ct);
        ReportLoaded(work, "work", report);
        ReportLoaded(extra, "company", report);
    }

    private async Task StageInCheckoutAsync(List<Skill> company, string harness, Action<string> report, CancellationToken ct)
    {
        var searchRoots = harness == "copilot" ? new[] { Root, ".github/skills", ".claude/skills" } : [Root];
        var workNames = WorkSkillNames(searchRoots);
        var extra = DistinctCompanySkills(company, workNames, report);
        if (extra.Count == 0) return;
        var parent = EnsureDirectory(checkout, ".agents");
        var root = EnsureDirectory(parent, "skills");
        foreach (var skill in extra)
        {
            var relative = $"{Root}/{skill.Name}";
            if (EntryAttributes(Path.Combine(root, skill.Name)) is not null)
                throw new InvalidOperationException($"Cannot stage company skill {skill.Name} over existing work.");
            copies.Add(relative);
            await CopySkillAsync(skill, root, ct);
        }
        ReportLoaded(extra, "company", report);
    }

    private HashSet<string> WorkSkillNames(IEnumerable<string> roots)
    {
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var count = 0;
        foreach (var root in roots)
        {
            var segments = root.Split('/');
            var parent = Path.Combine(checkout, segments[0]);
            if (!SafeExistingDirectory(parent)) continue;
            var path = Path.Combine(parent, segments[1]);
            if (!SafeExistingDirectory(path)) continue;
            foreach (var entry in Directory.EnumerateFileSystemEntries(path))
            {
                if (++count > 1024) throw new InvalidOperationException("Too many work skill directory entries to check for collisions.");
                names.Add(Path.GetFileName(entry));
            }
        }
        return names;
    }

    private static List<Skill> DistinctCompanySkills(IEnumerable<Skill> company, HashSet<string> work, Action<string> report)
    {
        var extra = new List<Skill>();
        foreach (var skill in company)
        {
            if (work.Contains(skill.Name)) report($"Company skill {skill.Name} skipped because a work skill has the same name.\n");
            else extra.Add(skill);
        }
        return extra;
    }

    private static void ReportLoaded(IReadOnlyCollection<Skill> skills, string source, Action<string> report)
    {
        if (skills.Count > 0) report($"Loaded {source} skills: {string.Join(", ", skills.Select(skill => skill.Name))}.\n");
    }

    private string EnsureDirectory(string parent, string name)
    {
        var path = Path.Combine(parent, name);
        if (!SafeExistingDirectory(path))
        {
            Directory.CreateDirectory(path);
            createdDirectories.Add(path);
        }
        return path;
    }

    private static async Task CopySkillAsync(Skill skill, string root, CancellationToken ct)
    {
        var destination = Path.Combine(root, skill.Name);
        Directory.CreateDirectory(destination);
        foreach (var asset in skill.Assets)
        {
            var path = Path.Combine(destination, Path.Combine(asset.Path.Split('/')));
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            await using var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            var bytes = asset.Bytes ?? await GitWorkspace.ReadBlobAsync(skill.GitDirectory, asset.ObjectId, asset.Size, ct);
            await stream.WriteAsync(bytes, ct);
            if (asset.Executable && !OperatingSystem.IsWindows())
            {
                var mode = File.GetUnixFileMode(path);
                mode |= UnixFileMode.UserExecute;
                if ((mode & UnixFileMode.GroupRead) != 0) mode |= UnixFileMode.GroupExecute;
                if ((mode & UnixFileMode.OtherRead) != 0) mode |= UnixFileMode.OtherExecute;
                File.SetUnixFileMode(path, mode);
            }
        }
    }

    private static async Task<List<Skill>> ReadPackAsync(string source, string commit, string root, string label,
        PackBudget budget, Action<string> report, CancellationToken ct)
    {
        // Read committed blobs and tree metadata directly. No checkout, filters, hooks, or repository config files get copied.
        var metadata = await GitWorkspace.GitAsync(source, ["ls-tree", "-rlz", "--full-tree", commit, "--", root],
            ct, outputLimit: 512 * 1024, localObjectsOnly: true);
        var folders = new Dictionary<string, List<Asset>>(StringComparer.Ordinal);
        var disallowed = 0;
        foreach (var entry in metadata.Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            var separator = entry.IndexOf('\t');
            if (separator < 0) { disallowed++; continue; }
            var fields = entry[..separator].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var path = entry[(separator + 1)..];
            if (!path.StartsWith(root + "/", StringComparison.Ordinal)) { disallowed++; continue; }
            var relative = path[(root.Length + 1)..];
            var segments = relative.Split('/');
            if (fields.Length != 4 || fields[0] is not ("100644" or "100755") || fields[1] != "blob"
                || !GitWorkspace.IsCommitId(fields[2]) || !int.TryParse(fields[3], out var size)
                || size is < 0 or > MaxAssetBytes || !ValidAssetPath(relative, segments))
            {
                disallowed++;
                continue;
            }
            if (++budget.Files > MaxFiles || (budget.Bytes += size) > MaxPackBytes)
                throw new InvalidOperationException($"The {label} skill pack exceeds {MaxFiles} files or 4 MiB.");
            if (!folders.TryGetValue(segments[0], out var files))
            {
                if (++budget.Skills > MaxSkills) throw new InvalidOperationException($"The {label} skill pack exceeds {MaxSkills} folders.");
                files = [];
                folders.Add(segments[0], files);
            }
            files.Add(new Asset(relative[(segments[0].Length + 1)..], fields[2], size, fields[0] == "100755"));
        }

        var skills = new List<Skill>();
        foreach (var (name, assets) in folders.OrderBy(pair => pair.Key, StringComparer.Ordinal))
        {
            if (!ValidAssetTree(assets))
            {
                report($"Skipped {label} skill {name} because file paths conflict on case-insensitive filesystems.\n");
                continue;
            }
            var mainIndex = assets.FindIndex(asset => asset.Path == "SKILL.md");
            if (mainIndex < 0) continue;
            var main = assets[mainIndex];
            var bytes = await GitWorkspace.ReadBlobAsync(source, main.ObjectId, main.Size, ct);
            var portable = NormalizeSkill(bytes, name, out var reason);
            if (portable is null)
            {
                report($"Skipped {label} skill {name} because {reason}.\n");
                continue;
            }
            assets[mainIndex] = main with { Bytes = portable, Executable = false };
            skills.Add(new Skill(name, source, assets));
        }
        if (disallowed > 0)
            report($"Skipped {disallowed} nonportable {label} skill entries (links, unsafe paths, or oversized files).\n");
        return skills;
    }

    private static bool ValidAssetPath(string relative, string[] segments) =>
        relative.Length <= 360 && segments.Length is >= 2 and <= 8 && segments[0].Length <= 64 && Slug.IsMatch(segments[0])
        && segments.All(segment => PathSegment.IsMatch(segment) && !segment.EndsWith('.') && !IsReservedPath(segment));

    private static bool IsReservedPath(string segment)
    {
        var name = segment.Split('.', 2)[0].ToUpperInvariant();
        return name is "CON" or "PRN" or "AUX" or "NUL" || (name.Length == 4 && char.IsAsciiDigit(name[3])
            && (name.StartsWith("COM", StringComparison.Ordinal) || name.StartsWith("LPT", StringComparison.Ordinal)));
    }

    private static bool ValidAssetTree(IEnumerable<Asset> assets)
    {
        var paths = new Dictionary<string, (string Exact, bool File)>(StringComparer.OrdinalIgnoreCase);
        foreach (var asset in assets)
        {
            var name = asset.Path;
            var file = true;
            while (name.Length > 0)
            {
                if (paths.TryGetValue(name, out var existing) && (existing.Exact != name || existing.File || file)) return false;
                paths[name] = (name, file);
                var slash = name.LastIndexOf('/');
                if (slash < 0) break;
                name = name[..slash];
                file = false;
            }
        }
        return true;
    }

    private static byte[]? NormalizeSkill(byte[] bytes, string name, out string reason)
    {
        string text;
        reason = "SKILL.md does not declare the matching skill name";
        try { text = new UTF8Encoding(false, true).GetString(bytes).TrimStart('\uFEFF'); }
        catch (DecoderFallbackException) { return null; }
        var lines = text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        if (lines.Length < 3 || lines[0].TrimEnd() != "---") return null;
        var end = Array.FindIndex(lines, 1, line => line.TrimEnd() == "---");
        if (end < 2) return null;
        var match = NameField.Match(string.Join('\n', lines[1..end]));
        if (!match.Success || match.Groups["name"].Value.Trim('"', '\'') != name) return null;

        var body = string.Join('\n', lines[(end + 1)..]);
        if (body.Contains("!`", StringComparison.Ordinal))
        {
            reason = "SKILL.md contains automatic shell interpolation";
            return null;
        }
        // Rebuild frontmatter with data-only fields. Claude extensions such as hooks and allowed-tools
        // must not become runtime configuration just because a skill was copied from a repository.
        var description = ExtractDescription(lines, end, name);
        var frontmatter = new StringBuilder($"---\nname: {name}\ndescription: {JsonSerializer.Serialize(description)}\n");
        foreach (var key in new[] { "disable-model-invocation", "user-invocable" })
        {
            var value = lines[1..end].FirstOrDefault(line => line.StartsWith(key + ":", StringComparison.Ordinal));
            var boolean = value?[(key.Length + 1)..].Split('#', 2)[0].Trim();
            if (boolean is "true" or "false") frontmatter.Append(key).Append(": ").Append(boolean).Append('\n');
        }
        return Encoding.UTF8.GetBytes(frontmatter.Append("---\n").Append(body).ToString());
    }

    private static string ExtractDescription(string[] lines, int end, string name)
    {
        var index = Array.FindIndex(lines, 1, end - 1, line => line.StartsWith("description:", StringComparison.Ordinal));
        if (index < 0) return $"Repository skill {name}.";
        var description = lines[index]["description:".Length..].Trim();
        if (description.StartsWith('|') || description.StartsWith('>'))
        {
            var block = lines[(index + 1)..end].TakeWhile(line => string.IsNullOrWhiteSpace(line) || char.IsWhiteSpace(line[0]));
            description = string.Join(' ', block.Select(line => line.Trim())).Trim();
        }
        else
        {
            description = description.Trim('"', '\'');
        }
        description = string.Concat(description.Where(character => !char.IsControl(character))).Trim();
        if (description.Length == 0) return $"Repository skill {name}.";
        if (description.Length <= 900) return description;
        return description[..(char.IsHighSurrogate(description[899]) ? 899 : 900)];
    }

    private static FileAttributes? EntryAttributes(string path)
    {
        try { return File.GetAttributes(path); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
    }

    private static bool SafeExistingDirectory(string path)
    {
        var attributes = EntryAttributes(path);
        if (attributes is null) return false;
        if ((attributes.Value & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != FileAttributes.Directory)
            throw new InvalidOperationException($"The work skill path {Path.GetFileName(path)} must be a real directory.");
        return true;
    }

    public void Dispose()
    {
        try
        {
            if (pluginDirectory is not null && SafeExistingDirectory(pluginDirectory))
                Directory.Delete(pluginDirectory, recursive: true);
            // Check each parent before removing relay-owned staging directories. Never follow a replacement symlink.
            if (copies.Count > 0 && SafeExistingDirectory(Path.Combine(checkout, ".agents"))
                && SafeExistingDirectory(Path.Combine(checkout, ".agents", "skills")))
            {
                foreach (var relative in copies)
                {
                    var path = Path.Combine(checkout, relative);
                    if (SafeExistingDirectory(path)) Directory.Delete(path, recursive: true);
                }
            }
            foreach (var path in createdDirectories.AsEnumerable().Reverse())
                if (SafeExistingDirectory(path) && !Directory.EnumerateFileSystemEntries(path).Any()) Directory.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        {
            Console.Error.WriteLine($"Could not safely clean a skill staging directory: {error.Message}");
        }
    }

    private sealed record Asset(string Path, string ObjectId, int Size, bool Executable, byte[]? Bytes = null);
    private sealed record Skill(string Name, string GitDirectory, List<Asset> Assets);
    private sealed class PackBudget
    {
        public int Skills;
        public int Files;
        public long Bytes;
    }
}
