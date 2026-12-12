using System.Text.Json;
using Markdig;
using static AiStudio.Input;

namespace AiStudio;

internal static class DocumentMarkdown
{
    private static readonly MarkdownPipeline Pipeline = new MarkdownPipelineBuilder()
        .DisableHtml().UsePipeTables().UseEmphasisExtras().Build();

    public static object Render(JsonElement body)
    {
        var markdown = body.Property("markdown").Optional() ?? "";
        Require(markdown.Length <= 128_000 && !markdown.Contains('\0'), 400, "Markdown must be at most 128,000 characters.");
        return new { html = Markdown.ToHtml(markdown, Pipeline) };
    }
}
