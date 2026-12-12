using System.Diagnostics;
using System.Text;

namespace AiStudio;

internal static class GitContextProcess
{
    private const int OutputLimit = 24 * 1024 * 1024;

    public static async Task<string> TextAsync(string repository, string[] args, CancellationToken ct,
        string? index = null, byte[]? input = null, bool allowNotFound = false)
    {
        var bytes = await RunAsync(repository, args, ct, index, input, allowNotFound);
        return Encoding.UTF8.GetString(bytes).Trim();
    }

    public static async Task<byte[]> RunAsync(string repository, string[] args, CancellationToken ct,
        string? index = null, byte[]? input = null, bool allowNotFound = false)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        var start = new ProcessStartInfo("git")
        {
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        foreach (var key in start.Environment.Keys.Where(key => key.StartsWith("GIT_", StringComparison.OrdinalIgnoreCase)).ToArray())
            start.Environment.Remove(key);
        start.Environment["GIT_AUTHOR_NAME"] = "AI Studio";
        start.Environment["GIT_AUTHOR_EMAIL"] = "ai-studio@localhost";
        start.Environment["GIT_COMMITTER_NAME"] = "AI Studio";
        start.Environment["GIT_COMMITTER_EMAIL"] = "ai-studio@localhost";
        start.Environment["GIT_TERMINAL_PROMPT"] = "0";
        start.Environment["GIT_NO_REPLACE_OBJECTS"] = "1";
        start.Environment["GIT_NO_LAZY_FETCH"] = "1";
        if (index is not null) start.Environment["GIT_INDEX_FILE"] = index;
        start.ArgumentList.Add("-C");
        start.ArgumentList.Add(repository);
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("commit.gpgsign=false");
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("core.hooksPath=" + Path.Combine(
            OperatingSystem.IsWindows() ? Path.GetTempPath() : "/dev/null", $"ai-studio-no-hooks-{Guid.NewGuid():N}"));
        foreach (var argument in args) start.ArgumentList.Add(argument);

        using var process = new Process { StartInfo = start };
        try
        {
            if (!process.Start()) throw new InvalidOperationException("Git did not start.");
        }
        catch (System.ComponentModel.Win32Exception)
        {
            throw new ApiError(503, "Git is required on this machine to read or edit company context.");
        }

        var stdout = CaptureAsync(process.StandardOutput.BaseStream, OutputLimit);
        var stderr = CaptureAsync(process.StandardError.BaseStream, 64 * 1024);
        var stdin = WriteAsync();
        try
        {
            await Task.WhenAll(stdout, stderr, stdin, process.WaitForExitAsync(deadline.Token));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiError(504, "Git did not finish reading or writing the context repository in time.");
        }
        finally
        {
            Stop(process);
        }

        if (process.ExitCode == 0) return stdout.Result;
        if (allowNotFound && process.ExitCode == 1) return [];
        var diagnostics = Encoding.UTF8.GetString(stderr.Result).Trim();
        if (diagnostics.Length > 300) diagnostics = diagnostics[..300];
        throw new ApiError(409, diagnostics.Length == 0
            ? $"Git could not complete the context operation (exit {process.ExitCode})."
            : $"Git could not complete the context operation. {diagnostics}");

        async Task<byte[]> CaptureAsync(Stream stream, int maximum)
        {
            using var data = new MemoryStream();
            var buffer = new byte[8192];
            int count;
            while ((count = await stream.ReadAsync(buffer, deadline.Token)) != 0)
            {
                if (data.Length + count > maximum)
                {
                    Stop(process);
                    throw new ApiError(413, "The committed context is too large to read in one request.");
                }
                data.Write(buffer, 0, count);
            }
            return data.ToArray();
        }

        async Task WriteAsync()
        {
            try
            {
                if (input is not null) await process.StandardInput.BaseStream.WriteAsync(input, deadline.Token);
            }
            catch (IOException) when (process.HasExited) { }
            finally { process.StandardInput.Close(); }
        }
    }

    private static void Stop(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
    }
}
