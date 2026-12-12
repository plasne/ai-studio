namespace AiStudio;

internal static class DocumentTemplates
{
    private static readonly string[] Kinds = ["policy", "prompt", "memory", "wiki", "reference"];

    public static async Task<object> ListAsync(CancellationToken ct)
    {
        var templates = new List<Template>();
        foreach (var kind in Kinds)
        {
            var directory = Path.Combine(AppContext.BaseDirectory, "templates", kind);
            if (!Directory.Exists(directory)) continue;

            foreach (var path in Directory.EnumerateFiles(directory, "*.md"))
            {
                var markdown = await File.ReadAllTextAsync(path, ct);
                var headingEnd = markdown.IndexOf('\n');
                if (headingEnd < 0 || !markdown.StartsWith("# ", StringComparison.Ordinal))
                    throw new InvalidDataException($"Template {Path.GetFileName(path)} must start with a Markdown title.");

                var title = markdown[2..headingEnd].Trim();
                var body = markdown[(headingEnd + 1)..].Trim();
                templates.Add(new($"{kind}/{Path.GetFileNameWithoutExtension(path)}", kind, title, body));
            }
        }

        return templates.OrderBy(template => template.Title, StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private sealed record Template(string Id, string Kind, string Title, string Body);
}
