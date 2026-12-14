using System.Text;
using System.Text.Json;
using static AiStudio.Input;

namespace AiStudio.Relay;

internal sealed class ConversationOutput(Action<string> answer)
{
    private const int MaxLine = 300_000;
    private readonly StringBuilder line = new();
    private readonly PublicConversationText partial = new(answer);
    private bool skipLine;
    private bool toolStarted;
    public bool AccountRejected { get; private set; }
    public bool CanFallback => !partial.Published && !toolStarted;
    public string Result { get; private set; } = "";

    // Process output arrives in arbitrary blocks. An oversized record is skipped in full.
    public void Add(string text)
    {
        var start = 0;
        while (start < text.Length)
        {
            var end = text.IndexOf('\n', start);
            var length = (end < 0 ? text.Length : end) - start;
            if (!skipLine && line.Length + length <= MaxLine) line.Append(text, start, length);
            else skipLine = true;
            if (end < 0) break;
            Complete();
            start = end + 1;
        }
    }

    public void Complete()
    {
        if (!skipLine && line.Length > 0) ReadRecord(line.ToString());
        line.Clear();
        skipLine = false;
    }

    private void ReadRecord(string record)
    {
        try
        {
            using var document = JsonDocument.Parse(record);
            var root = document.RootElement;
            if (root.Property("parent_tool_use_id").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                return;
            switch (String(root, "type"))
            {
                case "assistant":
                    if (root.Property("is_api_error_message").ValueKind == JsonValueKind.True &&
                        String(root, "error") is "authentication_failed" or "authentication_error" or "invalid_api_key" or "rate_limit")
                        AccountRejected = true;
                    var content = root.Property("message").Property("content");
                    if (content.ValueKind == JsonValueKind.Array && content.EnumerateArray().Any(IsToolUse))
                        toolStarted = true;
                    break;
                case "result":
                    if (root.Property("is_error").ValueKind == JsonValueKind.True &&
                        String(root, "result") is { } error && IsLoginDiagnostic(error))
                        AccountRejected = true;
                    Result = record;
                    break;
                case "stream_event" when Result.Length == 0:
                    var notification = root.Property("event");
                    var type = String(notification, "type");
                    if (type == "content_block_start" && IsToolUse(notification.Property("content_block")))
                        toolStarted = true;
                    if (type == "message_start")
                    {
                        partial.Clear();
                        return;
                    }
                    var delta = notification.Property("delta");
                    if (type == "content_block_delta" && !AccountRejected && String(delta, "type") == "text_delta")
                        partial.Append(String(delta, "text"));
                    break;
            }
        }
        catch (JsonException) { }
    }

    private static bool IsToolUse(JsonElement block) => String(block, "type") is "tool_use" or "server_tool_use";

    private static bool IsLoginDiagnostic(string message) =>
        message.StartsWith("Not logged in", StringComparison.OrdinalIgnoreCase) ||
        message.StartsWith("Invalid API key", StringComparison.OrdinalIgnoreCase) ||
        message.StartsWith("Failed to authenticate.", StringComparison.OrdinalIgnoreCase) ||
        message.StartsWith("Please run /login", StringComparison.OrdinalIgnoreCase);

    private static string? String(JsonElement element, string field)
        => element.Property(field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}

internal sealed class PublicConversationText(Action<string> answer)
{
    private const int MaxPartial = 16_000;
    private readonly StringBuilder partial = new();

    public bool Published { get; private set; }

    public void Clear() => partial.Clear();

    public void Append(string? text)
    {
        if (string.IsNullOrEmpty(text) || text.Contains('\0')) return;
        var length = Math.Min(text.Length, MaxPartial - partial.Length);
        if (length > 0 && char.IsHighSurrogate(text[length - 1])) length--;
        if (length == 0) return;
        partial.Append(text, 0, length);
        var value = partial.ToString();
        if (!ConversationHarness.NoReply.StartsWith(value.Trim(), StringComparison.Ordinal))
        {
            Published = true;
            answer(value);
        }
    }
}
