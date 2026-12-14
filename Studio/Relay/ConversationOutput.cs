using System.Text;
using System.Text.Json;
using static AiStudio.Input;

namespace AiStudio.Relay;

internal sealed class ConversationOutput(bool codex, Action<string> answer)
{
    private const int MaxLine = 300_000;
    private readonly StringBuilder line = new();
    private readonly PublicConversationText partial = new(answer);
    private bool skipLine;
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
            if (codex)
            {
                var item = root.Property("item");
                if (String(root, "type") == "item.completed" && String(item, "type") == "agent_message" &&
                    String(item, "phase") is "partial_answer" or "final_answer")
                {
                    partial.Clear();
                    partial.Append(String(item, "text"));
                }
                return;
            }

            if (root.Property("parent_tool_use_id").ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
                return;
            switch (String(root, "type"))
            {
                case "result":
                    Result = record;
                    break;
                case "stream_event" when Result.Length == 0:
                    var notification = root.Property("event");
                    if (String(notification, "type") == "message_start")
                    {
                        partial.Clear();
                        return;
                    }
                    var delta = notification.Property("delta");
                    if (String(notification, "type") == "content_block_delta" && String(delta, "type") == "text_delta")
                        partial.Append(String(delta, "text"));
                    break;
            }
        }
        catch (JsonException) { }
    }

    private static string? String(JsonElement element, string field)
        => element.Property(field) is { ValueKind: JsonValueKind.String } value ? value.GetString() : null;
}

internal sealed class PublicConversationText(Action<string> answer)
{
    private const int MaxPartial = 16_000;
    private readonly StringBuilder partial = new();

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
            answer(value);
    }
}
