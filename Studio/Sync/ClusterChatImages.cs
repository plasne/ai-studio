using System.Buffers.Text;
using System.Text.Json;
using Npgsql;
using static AiStudio.SyncStore;

namespace AiStudio;

public sealed partial class Cluster
{
    private async Task CopyChatImagesAsync(NpgsqlConnection conn, NpgsqlTransaction tx, JsonElement? snapshot,
        string masterOrigin, CancellationToken ct)
    {
        if (snapshot is not { ValueKind: JsonValueKind.Object } data ||
            !data.TryGetProperty("chat_post_images", out var metadata) || metadata.ValueKind != JsonValueKind.Array)
            return;
        var known = (await Sql.ManyAsync(conn, tx, "SELECT id FROM chat_image_contents", [], ct))
            .Select(row => (Guid)row["id"]!).ToHashSet();
        foreach (var image in metadata.EnumerateArray())
        {
            var id = ReadGuid(image, "id", "Image");
            if (known.Contains(id)) continue;
            var size = Integer(image, "byte_count") ?? 0;
            Require(size is >= 1 and <= ChatImageUploads.MaxBytes, 502, "Invalid image in peer snapshot.");
            var contents = new byte[size];
            for (var offset = 0; offset < size;)
            {
                var reply = await RequestAsync<JsonElement>(masterOrigin, "/api/cluster/chat-image", _clusterToken!,
                    new { id, offset }, TimeSpan.FromSeconds(10), ct);
                var chunk = Base64Url.DecodeFromChars(Text(reply, "data") ?? "");
                Require(chunk.Length == Math.Min(ChatImageUploads.ChunkBytes, size - offset) &&
                    Integer(reply, "byteCount") == size, 502, "Incomplete image in peer snapshot.");
                chunk.CopyTo(contents, offset);
                offset += chunk.Length;
            }
            await Sql.ExecuteAsync(conn, tx, "INSERT INTO chat_image_contents(id,contents) VALUES ($1,$2) ON CONFLICT DO NOTHING",
                [id, contents], ct);
        }
    }
}
