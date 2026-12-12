using System.ComponentModel;
using System.Diagnostics;
using System.Text;
using AiStudio.Relay;
using static AiStudio.Input;

namespace AiStudio;

internal static class LocalFolderPicker
{
    private static readonly SemaphoreSlim Gate = new(1, 1);

    private const string MacScript = """
        ObjC.import("AppKit");
        const app = $.NSApplication.sharedApplication;
        app.setActivationPolicy($.NSApplicationActivationPolicyRegular);
        const panel = $.NSOpenPanel.openPanel;
        panel.title = "Choose a Git checkout";
        panel.prompt = "Choose";
        panel.canChooseFiles = false;
        panel.canChooseDirectories = true;
        panel.allowsMultipleSelection = false;
        app.activateIgnoringOtherApps(true);
        panel.makeKeyAndOrderFront(null);
        panel.orderFrontRegardless;
        panel.runModal === $.NSModalResponseOK ? ObjC.unwrap(panel.URL.path) : "";
        """;

    private const string WindowsScript = """
        $ErrorActionPreference = 'Stop'
        [Console]::OutputEncoding = [Text.Encoding]::UTF8
        Add-Type -AssemblyName System.Windows.Forms
        $picker = New-Object System.Windows.Forms.FolderBrowserDialog
        try {
            $picker.Description = 'Choose a Git checkout'
            $picker.ShowNewFolderButton = $false
            if ($picker.ShowDialog() -eq [System.Windows.Forms.DialogResult]::OK) {
                [Console]::WriteLine($picker.SelectedPath)
            }
        } finally {
            $picker.Dispose()
        }
        """;

    public static async Task<object> PickAsync(CancellationToken ct)
    {
        Require(Gate.Wait(0), 409, "A folder picker is already open.");
        using var timeLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeLimit.CancelAfter(TimeSpan.FromMinutes(3));
        try
        {
            var token = timeLimit.Token;
            string? selected;
            if (OperatingSystem.IsMacOS())
                selected = await RunAsync("/usr/bin/osascript", ["-l", "JavaScript", "-e", MacScript], false, token);
            else if (OperatingSystem.IsWindows())
                selected = await RunAsync("powershell.exe", ["-NoProfile", "-STA", "-Command", WindowsScript], false, token);
            else
            {
                try
                {
                    selected = await RunAsync("zenity", ["--file-selection", "--directory", "--title=Choose a Git checkout"], true, token);
                }
                catch (Win32Exception)
                {
                    selected = await RunAsync("kdialog", ["--getexistingdirectory", "--title", "Choose a Git checkout"], true, token);
                }
            }

            if (selected is null) return new { path = (string?)null };
            Require(Path.IsPathFullyQualified(selected) && Directory.Exists(selected), 409, "The selected folder is unavailable.");
            return new { path = Path.TrimEndingDirectorySeparator(selected) };
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new ApiError(408, "The folder picker timed out.");
        }
        catch (Win32Exception)
        {
            throw new ApiError(503, "A system folder picker is unavailable. Open AI Studio in a desktop session with a folder picker installed.");
        }
        finally
        {
            Gate.Release();
        }
    }

    private static async Task<string?> RunAsync(string executable, string[] arguments, bool exitOneCancels, CancellationToken ct)
    {
        var info = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var argument in arguments) info.ArgumentList.Add(argument);
        using var process = Process.Start(info) ?? throw new ApiError(503, "The system folder picker could not start.");
        using var stop = ct.Register(() => GitWorkspace.StopProcess(process));
        var output = process.StandardOutput.ReadToEndAsync(ct);
        var errors = process.StandardError.ReadToEndAsync(ct);
        await Task.WhenAll(output, errors, process.WaitForExitAsync(ct));
        ct.ThrowIfCancellationRequested();
        if (exitOneCancels && process.ExitCode == 1 && string.IsNullOrWhiteSpace(await errors)) return null;
        Require(process.ExitCode == 0, 503, "The system folder picker could not open. Use AI Studio in a desktop session.");
        var path = (await output).TrimEnd('\r', '\n');
        return path.Length == 0 ? null : path;
    }
}
