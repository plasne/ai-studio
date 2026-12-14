using System.Buffers.Binary;
using System.Buffers.Text;
using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class ChatImageUploads
{
    internal const int MaxFiles = 4;
    internal const int MaxBytes = 10_000_000;
    internal const int ChunkBytes = 2_000_000;
    private const int EncodedChunkLength = ((ChunkBytes + 2) / 3) * 4;

    internal sealed record Destination(Guid Id, string Kind);

    internal static Destination ReadDestination(JsonElement body) => new(
        Id(body.Property("destinationId").Optional(), "Image destination"),
        body.Property("destinationKind").Choice("Image destination type", "draft", "thread"));

    internal static async Task<object> RouteAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company,
        string actor, Destination destination, JsonElement body, CancellationToken ct)
    {
        var id = Id(body.Property("id").Optional(), "Image upload");
        var action = body.Property("action").Choice("Image upload action", "append", "status", "remove");
        // Serialize retries and concurrent new uploads against the same destination limit.
        await ExecuteAsync(conn, tx, "SELECT pg_advisory_xact_lock(hashtextextended($1,0))",
            [$"chat-image:{company:D}:{actor}:{destination.Kind}:{destination.Id:D}"], ct);
        var scope = new object?[] { company, actor, id, destination.Id, destination.Kind };
        const string scopedUpload = """
            company_id=$1 AND actor=$2 AND id=$3 AND destination_id=$4 AND destination_kind=$5
            """;
        if (action == "remove")
        {
            await ExecuteAsync(conn, tx, $"DELETE FROM chat_image_uploads WHERE {scopedUpload}", scope, ct);
            return new { id };
        }

        var upload = await OneAsync(conn, tx, $"""
            SELECT file_name,content_type,byte_count,octet_length(contents) AS uploaded
            FROM chat_image_uploads WHERE {scopedUpload} AND expires_at>now() FOR UPDATE
            """, scope, ct);
        if (action == "status")
        {
            if (upload is null) throw new ApiError(404, "Image upload expired or was removed. Reattach the image.");
            return Status(id, (int)upload["uploaded"]!, (int)upload["byteCount"]!);
        }

        var name = body.Property("fileName").Text("Image filename", 255);
        var mediaType = body.Property("contentType").Choice("Image format", "image/png", "image/jpeg", "image/webp");
        var total = Number(body, "byteCount", 1, MaxBytes, "Images must be between 1 byte and 10 MB.");
        var offset = Number(body, "offset", 0, total - 1, "Image chunk has an invalid offset.");
        var encoded = body.Property("data").Text("Image chunk", EncodedChunkLength);
        var bytes = new byte[Math.Min(ChunkBytes, total - offset)];
        // Base64url keeps JSON forwarding within the gateway limit even for an all-0xff chunk.
        Require(Base64Url.TryDecodeFromChars(encoded, bytes, out var length) && length == bytes.Length,
            400, "Image chunk is incomplete or invalid.");

        if (offset == 0)
            Require(HasImageHeader(bytes, mediaType, total), 415, "Image contents do not match the selected format.");
        if (upload is null)
        {
            Require(offset == 0, 409, "Image upload expired. Restart the upload.");
            if (length == total)
                Require(HasImageEnd(bytes, mediaType), 415, "The image file is incomplete.");
            await ExecuteAsync(conn, tx, $"""
                DELETE FROM chat_image_uploads WHERE {scopedUpload} AND expires_at<=now()
                """, scope, ct);
            var available = await OneAsync(conn, tx, """
                SELECT count(*)<$5 AS allowed FROM chat_image_uploads
                WHERE company_id=$1 AND actor=$2 AND destination_id=$3 AND destination_kind=$4 AND expires_at>now()
                """, [company, actor, destination.Id, destination.Kind, MaxFiles], ct);
            Require(available?["allowed"] is true, 409, "Remove an image before adding another. A message allows four images.");
            var inserted = await ExecuteAsync(conn, tx, """
                INSERT INTO chat_image_uploads(company_id,actor,id,destination_id,destination_kind,file_name,content_type,byte_count,contents,expires_at)
                VALUES ($1,$2,$3,$4,$5,$6,$7,$8,$9,now()+interval '1 day')
                ON CONFLICT DO NOTHING
                """, [..scope, name, mediaType, total, bytes], ct);
            Require(inserted == 1, 409, "Image upload ID already belongs to another destination.");
            return Status(id, length, total);
        }

        Require(upload.TextValue("fileName") == name && upload.TextValue("contentType") == mediaType &&
            upload["byteCount"] is int expectedSize && expectedSize == total, 409, "Image upload metadata changed.");
        var received = (int)upload["uploaded"]!;
        if (offset < received)
        {
            var matching = await OneAsync(conn, tx, $"""
                SELECT substring(contents FROM $6 FOR $7)=$8 AS matches
                FROM chat_image_uploads WHERE {scopedUpload}
                """, [..scope, offset + 1, length, bytes], ct);
            Require(matching?["matches"] is true, 409, "Image upload already has different data at that offset.");
            return Status(id, received, total);
        }

        Require(offset == received, 409, "Resume from the last uploaded byte.");
        if (offset + length == total && mediaType != "image/webp")
        {
            var ending = bytes;
            // The image's end marker can straddle a chunk boundary.
            if (length < 12)
            {
                var tail = await OneAsync(conn, tx, $"""
                    SELECT substring(contents FROM $6 FOR 12) AS tail FROM chat_image_uploads WHERE {scopedUpload}
                    """, [..scope, offset - 11], ct);
                ending = [..(byte[])tail!["tail"]!, ..bytes];
            }
            Require(HasImageEnd(ending, mediaType), 415, "The image file is incomplete.");
        }
        await ExecuteAsync(conn, tx, $"""
            UPDATE chat_image_uploads SET contents=contents||$6,expires_at=now()+interval '1 day'
            WHERE {scopedUpload}
            """, [..scope, bytes], ct);
        return Status(id, received + length, total);
    }

    private static object Status(Guid id, int uploaded, int total) => new { id, uploaded, ready = uploaded == total };

    private static int Number(JsonElement body, string key, int minimum, int maximum, string error)
    {
        var property = body.Property(key);
        if (property.ValueKind != JsonValueKind.Number || !property.TryGetInt32(out var number) ||
            number < minimum || number > maximum)
            throw new ApiError(400, error);
        return number;
    }

    private static bool HasImageHeader(ReadOnlySpan<byte> bytes, string mediaType, int total) => mediaType switch
    {
        "image/png" => bytes.Length >= 33 && bytes.StartsWith(new byte[] { 137, 80, 78, 71, 13, 10, 26, 10 }) &&
            BinaryPrimitives.ReadUInt32BigEndian(bytes[8..]) == 13 && bytes[12..16].SequenceEqual("IHDR"u8) &&
            BinaryPrimitives.ReadUInt32BigEndian(bytes[16..]) > 0 && BinaryPrimitives.ReadUInt32BigEndian(bytes[20..]) > 0,
        "image/jpeg" => bytes.Length >= 4 && bytes[0] == 0xff && bytes[1] == 0xd8 && bytes[2] == 0xff,
        "image/webp" => bytes.Length >= 20 && bytes.StartsWith("RIFF"u8) &&
            BinaryPrimitives.ReadUInt32LittleEndian(bytes[4..]) == total - 8 &&
            bytes[8..12].SequenceEqual("WEBP"u8) &&
            (bytes[12..16].SequenceEqual("VP8 "u8) || bytes[12..16].SequenceEqual("VP8L"u8) ||
                bytes[12..16].SequenceEqual("VP8X"u8)),
        _ => false
    };

    private static bool HasImageEnd(ReadOnlySpan<byte> bytes, string mediaType) => mediaType switch
    {
        "image/png" => bytes.EndsWith(new byte[] { 0, 0, 0, 0, 73, 69, 78, 68, 174, 66, 96, 130 }),
        "image/jpeg" => bytes.EndsWith(new byte[] { 0xff, 0xd9 }),
        _ => true
    };

    // Local staging is recoverable from the browser draft after a leader change.
    internal static async Task ExpireAsync(NpgsqlDataSource database, CancellationToken ct)
    {
        await using var conn = await database.OpenConnectionAsync(ct);
        await ExecuteAsync(conn, null, "DELETE FROM chat_image_uploads WHERE expires_at<=now()", [], ct);
    }
}
