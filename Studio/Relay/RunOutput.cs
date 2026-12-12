using System.Text.Json;

namespace AiStudio.Relay;

internal sealed class RunOutput
{
    private readonly object sync = new();
    private string pending = "";
    private string tail = "";
    private string partialLine = "";
    private string providerResult = "";

    public string Summary
    {
        get { lock (sync) return providerResult.Length > 0 ? providerResult : tail.Trim(); }
    }

    public void Add(string text, bool fromStdout = false)
    {
        lock (sync)
        {
            pending += text;
            if (pending.Length > 64_000) pending = "[older live output truncated]\n" + pending[^64_000..];
            tail = Last(tail + text, 8000);
            if (!fromStdout) return;
            var lines = (partialLine + text).Split('\n');
            partialLine = Last(lines[^1], 32_000);
            foreach (var line in lines.AsSpan(0, lines.Length - 1))
                CaptureResult(line);
        }
    }

    public async Task FlushAsync(Func<string, Task> write)
    {
        for (var i = 0; i < 16; i++)
        {
            string batch;
            lock (sync)
            {
                if (pending.Length == 0) return;
                var size = Math.Min(4000, pending.Length);
                if (size < pending.Length && char.IsHighSurrogate(pending[size - 1])) size--;
                batch = pending[..size];
                pending = pending[size..];
            }
            try
            {
                await write(batch);
            }
            catch
            {
                lock (sync) pending = Last(batch + pending, 64_000);
                throw;
            }
        }
    }

    private void CaptureResult(string line)
    {
        if (!line.StartsWith('{')) return;
        try
        {
            using var document = JsonDocument.Parse(line);
            var item = document.RootElement;
            if (!item.TryGetProperty("type", out var kind) || kind.ValueKind != JsonValueKind.String) return;
            if (kind.GetString() == "result" && item.TryGetProperty("result", out var response)
                && response.ValueKind == JsonValueKind.String)
                providerResult = Last(response.GetString()!, 8000);
            if (kind.GetString() == "item.completed" && item.TryGetProperty("item", out var detail)
                && detail.TryGetProperty("type", out var type) && type.GetString() == "agent_message"
                && detail.TryGetProperty("text", out var text) && text.ValueKind == JsonValueKind.String)
                providerResult = Last(text.GetString()!, 8000);
        }
        catch (Exception error) when (error is JsonException or InvalidOperationException) { }
    }

    private static string Last(string text, int length) => text.Length <= length ? text : text[^length..];
}
