using System.Diagnostics;
using System.Text;
using System.Text.RegularExpressions;

namespace AiStudio.Relay;

internal sealed record GitWorkspace(string DirectoryPath, string HandoffFile, string? Repository = null,
    string? BaseCommit = null, CompanySkillSource? Company = null, IReadOnlyList<string>? StagedSkillPaths = null,
    bool IsSparse = false)
{
    private const int PatchLimit = 1024 * 1024;

    public static async Task<GitWorkspace> PrepareAsync(RelayConfig config, RelayRun run, CancellationToken cancellationToken)
    {
        var repository = run.Work.Repository;
        var checkpoint = run.Checkpoint;
        var handoff = $".ai-studio-handoff-{run.Id:D}.md";
        Directory.CreateDirectory(config.WorkspaceRoot);
        if (!string.IsNullOrWhiteSpace(checkpoint?.Repository) && checkpoint.Repository != repository)
            throw new InvalidOperationException("Checkpoint belongs to a different repository.");
        var company = await CompanySkillSource.ResolveAsync(config, run, cancellationToken);
        if (string.IsNullOrWhiteSpace(repository))
        {
            var scratch = Path.Combine(config.WorkspaceRoot, $"{run.Id:D}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(scratch);
            return new GitWorkspace(scratch, handoff, Company: company);
        }

        if (!config.Repositories.TryGetValue(repository, out var source))
            throw new InvalidOperationException($"This relay has no checkout for {repository}.");
        if (!string.IsNullOrWhiteSpace(checkpoint?.PatchUnavailable))
            throw new InvalidOperationException("The checkpoint lacks a complete code snapshot. Recover it from the previous worktree before retrying.");
        var baseCommit = checkpoint?.BaseCommit ?? await GitContextProcess.TextAsync(source,
            ["rev-parse", "--verify", "--quiet", "HEAD^{commit}"], cancellationToken, allowNotFound: true);
        if (baseCommit.Length == 0)
            throw new InvalidOperationException($"The checkout for {repository} needs a commit before a run can create a worktree.");
        if (!IsCommitId(baseCommit))
            throw new InvalidOperationException("Invalid checkpoint commit.");

        var path = Path.Combine(config.WorkspaceRoot, run.Id.ToString("D"));
        // Preserve a retry's checkout scope, including directories added during the previous run.
        var sparsePaths = checkpoint is null ? run.SparsePaths : checkpoint.SparsePaths;
        var isSparse = sparsePaths is { Length: > 0 };
        if (isSparse)
        {
            await GitAsync(source, ["worktree", "add", "--detach", "--no-checkout", path, baseCommit], cancellationToken);
            var directories = sparsePaths!.Concat([".agents/skills", ".github/skills", ".claude/skills"])
                .Distinct(StringComparer.Ordinal);
            await GitAsync(path, ["sparse-checkout", "set", "--cone", "--stdin"], cancellationToken,
                standardInput: string.Join('\n', directories) + "\n");
            await GitAsync(path, ["reset", "--hard", "HEAD"], cancellationToken);
        }
        else
        {
            await GitAsync(source, ["worktree", "add", "--detach", path, baseCommit], cancellationToken);
        }
        if (!string.IsNullOrEmpty(checkpoint?.Patch))
            await GitAsync(path, ["apply", "--binary", "-"], cancellationToken, checkpoint.Patch);
        return new GitWorkspace(path, handoff, repository, baseCommit, company, IsSparse: isSparse);
    }

    public async Task<RelayCheckpoint> CheckpointAsync(string fallback, CancellationToken cancellationToken)
    {
        var handoff = await ReadHandoffAsync(cancellationToken);
        if (string.IsNullOrWhiteSpace(handoff)) handoff = fallback;
        var checkpoint = new RelayCheckpoint(handoff, DirectoryPath, Repository, BaseCommit, null, null, DateTimeOffset.UtcNow,
            Company?.Alias, Company?.Commit);
        if (BaseCommit is null) return checkpoint;

        var temporary = Directory.CreateTempSubdirectory("ai-studio-index-");
        try
        {
            if (IsSparse)
            {
                var directories = await GitAsync(DirectoryPath, ["sparse-checkout", "list"], cancellationToken);
                checkpoint = checkpoint with { SparsePaths = directories.Split('\n', StringSplitOptions.RemoveEmptyEntries) };
            }
            var index = Path.Combine(temporary.FullName, "snapshot.index");
            await GitAsync(DirectoryPath, ["read-tree", BaseCommit], cancellationToken, index: index);
            var excludes = (StagedSkillPaths ?? []).Prepend(HandoffFile).Select(path => $":(exclude,top,literal){path}");
            await GitAsync(DirectoryPath, ["-c", "core.safecrlf=false", "add", "-A", "--", ".", .. excludes], cancellationToken, index: index);
            var patch = await GitAsync(DirectoryPath, ["diff", "--cached", "--binary", "--no-ext-diff", "--no-textconv", BaseCommit],
                cancellationToken, index: index, outputLimit: PatchLimit);
            if (Encoding.UTF8.GetByteCount(patch) > PatchLimit) throw new InvalidOperationException("Git patch exceeds 1 MiB.");
            return checkpoint with { Patch = patch };
        }
        catch (Exception error) when (!cancellationToken.IsCancellationRequested)
        {
            return checkpoint with { PatchUnavailable = error.Message[..Math.Min(error.Message.Length, 500)] };
        }
        finally
        {
            temporary.Delete(recursive: true);
        }
    }

    private async Task<string> ReadHandoffAsync(CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(Path.Combine(DirectoryPath, HandoffFile));
            if (!info.Exists || (info.Attributes & FileAttributes.ReparsePoint) != 0 || info.Length == 0) return "";
            await using var input = File.OpenRead(info.FullName);
            var buffer = new byte[10_000];
            var read = await input.ReadAtLeastAsync(buffer, buffer.Length, false, cancellationToken);
            return Encoding.UTF8.GetString(buffer, 0, read).Trim();
        }
        catch (IOException)
        {
            return "";
        }
        catch (UnauthorizedAccessException)
        {
            return "";
        }
    }

    internal static bool IsCommitId(string value) => Regex.IsMatch(value, @"\A([a-f0-9]{40}|[a-f0-9]{64})\z", RegexOptions.IgnoreCase);

    private static ProcessStartInfo GitStartInfo(string directory, string[] arguments)
    {
        var info = new ProcessStartInfo("git")
        {
            WorkingDirectory = directory, RedirectStandardOutput = true, RedirectStandardError = true,
            RedirectStandardInput = true, StandardInputEncoding = new UTF8Encoding(false), UseShellExecute = false
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        foreach (var key in new[] { "GIT_DIR", "GIT_WORK_TREE", "GIT_INDEX_FILE", "GIT_COMMON_DIR", "GIT_PREFIX", "GIT_OBJECT_DIRECTORY" })
            info.Environment.Remove(key);
        return info;
    }

    internal static async Task<string> GitAsync(string directory, string[] arguments, CancellationToken cancellationToken,
        string? standardInput = null, string? index = null, int outputLimit = 1024 * 1024, bool localObjectsOnly = false)
    {
        var info = GitStartInfo(directory, arguments);
        if (index is not null) info.Environment["GIT_INDEX_FILE"] = index;
        if (localObjectsOnly) info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(20));
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git.");
        using var kill = timeout.Token.Register(() => StopProcess(process));
        var stdout = BoundedReadAsync(process.StandardOutput, outputLimit, timeout.Token);
        var stderr = BoundedReadAsync(process.StandardError, 16_000, timeout.Token);
        try
        {
            if (standardInput is not null) await process.StandardInput.WriteAsync(standardInput.AsMemory(), timeout.Token);
            process.StandardInput.Close();
            await process.WaitForExitAsync(timeout.Token);
            var error = await stderr;
            if (process.ExitCode != 0) throw new InvalidOperationException($"Git {arguments[0]} failed. {error.Trim()}");
            return await stdout;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"Git {arguments[0]} took longer than 20 seconds.");
        }
        finally
        {
            try { await Task.WhenAll(stdout, stderr); } catch (Exception) { /* The main operation surfaces Git failures. */ }
        }
    }

    internal static async Task<byte[]> ReadBlobAsync(string directory, string objectId, int bytes, CancellationToken cancellationToken)
    {
        if (!IsCommitId(objectId) || bytes is < 0 or > 256 * 1024)
            throw new InvalidOperationException("Invalid skill blob metadata.");
        var info = GitStartInfo(directory, ["cat-file", "blob", objectId]);
        info.Environment["GIT_NO_LAZY_FETCH"] = "1";
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start Git.");
        using var kill = timeout.Token.Register(() => StopProcess(process));
        process.StandardInput.Close();
        var error = BoundedReadAsync(process.StandardError, 4000, timeout.Token);
        try
        {
            // Read exact bytes without lossy text decoding of skill assets.
            var buffer = new byte[bytes];
            await process.StandardOutput.BaseStream.ReadExactlyAsync(buffer, timeout.Token);
            if (await process.StandardOutput.BaseStream.ReadAsync(new byte[1], timeout.Token) > 0)
                throw new InvalidOperationException("Skill blob exceeds its recorded size.");
            await process.WaitForExitAsync(timeout.Token);
            var message = await error;
            if (process.ExitCode != 0) throw new InvalidOperationException($"Could not read a committed skill object. {message.Trim()}");
            return buffer;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException("Reading a committed skill object took longer than 10 seconds.");
        }
        finally
        {
            StopProcess(process);
            try { await error; } catch (Exception) { /* The body reports the blob read failure. */ }
        }
    }

    internal static void StopProcess(Process process)
    {
        try { if (!process.HasExited) process.Kill(entireProcessTree: true); }
        catch (InvalidOperationException) { /* Exit raced with cancellation. */ }
        catch (System.ComponentModel.Win32Exception) { /* The process already exited or cannot be signaled. */ }
    }

    private static async Task<string> BoundedReadAsync(StreamReader input, int limit, CancellationToken cancellationToken)
    {
        var result = new StringBuilder();
        var buffer = new char[4096];
        var tooLarge = false;
        int read;
        while ((read = await input.ReadAsync(buffer, cancellationToken)) != 0)
        {
            if (result.Length + read <= limit && !tooLarge) result.Append(buffer, 0, read);
            else tooLarge = true; // Drain the pipe so Git can exit.
        }
        return tooLarge ? throw new InvalidOperationException("Git output exceeds its size limit.") : result.ToString();
    }
}
