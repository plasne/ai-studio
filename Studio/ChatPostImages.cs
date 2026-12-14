using System.Buffers.Text;
using System.Text.Json;
using Npgsql;
using static AiStudio.Input;
using static AiStudio.Sql;

namespace AiStudio;

internal static class ChatPostImages
{
    internal const string HasImageProfile = """
        EXISTS (SELECT 1 FROM jsonb_array_elements(r.profiles) profile
                WHERE profile->>'id'=cr.profile_id AND profile->>'harness' IN ('codex','routing')
                  AND profile->'nativeChatImages'='true'::jsonb)
        """;

    internal static Guid[] AttachmentIds(JsonElement body)
    {
        var attachments = body.Property("attachmentIds");
        if (attachments.ValueKind == JsonValueKind.Undefined) return [];
        Require(attachments.ValueKind == JsonValueKind.Array && attachments.GetArrayLength() <= ChatImageUploads.MaxFiles,
            400, "A message allows up to four images.");
        var ids = attachments.EnumerateArray().Select(item => Id(item.Optional(), "Image upload")).ToArray();
        Require(ids.Distinct().Count() == ids.Length, 400, "An image can only be attached once.");
        return ids;
    }

    internal static async Task<object?> ReviewAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid[] requested,
        Guid[] attachments, CancellationToken ct)
    {
        if (attachments.Length == 0 || requested.Length == 0) return null;
        var routes = await ManyAsync(conn, tx, $"""
            SELECT cr.id, {HasImageProfile} AS can_receive_images
            FROM agent_chat_routes cr JOIN runners r ON r.id=cr.runner_id AND r.revoked_at IS NULL
            WHERE cr.id=ANY($1::uuid[]) FOR SHARE OF cr,r
            """, [requested], ct);
        var capable = routes.Where(row => row["canReceiveImages"] is true).Select(row => row.GuidValue("id")).ToArray();
        var unsupported = requested.Except(capable).ToArray();
        return unsupported.Length > 0 ? new { unsupported, capable } : null;
    }

    internal static async Task CommitAsync(NpgsqlConnection conn, NpgsqlTransaction tx, Guid company, string actor,
        ChatImageUploads.Destination destination, Guid[] ids, Guid post, CancellationToken ct)
    {
        if (ids.Length == 0) return;
        var count = await ExecuteAsync(conn, tx, """
            WITH staged AS (
              DELETE FROM chat_image_uploads u USING unnest($5::uuid[]) WITH ORDINALITY AS selected(id,position)
              WHERE u.company_id=$1 AND u.actor=$2 AND u.destination_id=$3 AND u.destination_kind=$4
                AND u.id=selected.id AND u.expires_at>now() AND octet_length(u.contents)=u.byte_count
              RETURNING gen_random_uuid() AS image_id,u.file_name,u.content_type,u.byte_count,u.contents,selected.position
            ), images AS (
              INSERT INTO chat_post_images(id,post_id,position,file_name,content_type,byte_count)
              SELECT image_id,$6,position,file_name,content_type,byte_count FROM staged
            )
            INSERT INTO chat_image_contents(id,contents) SELECT image_id,contents FROM staged
            """, [company, actor, destination.Id, destination.Kind, ids, post], ct);
        Require(count == ids.Length, 422, "An image is missing or still uploading. Reattach it before sending.");
    }

    internal static async Task<object> ReadAsync(NpgsqlConnection conn, NpgsqlTransaction? tx, Guid image, int offset,
        Guid? thread, Guid? post, CancellationToken ct)
    {
        var row = await OneAsync(conn, tx, """
            SELECT m.byte_count,substring(b.contents FROM $2 FOR $3) AS chunk
            FROM chat_post_images m JOIN chat_image_contents b USING (id)
            JOIN chat_posts p ON p.id=m.post_id
            WHERE m.id=$1 AND ($4::uuid IS NULL OR p.thread_id=$4) AND ($5::uuid IS NULL OR p.id=$5)
            """, [image, offset + 1, ChatImageUploads.ChunkBytes, thread, post], ct)
            ?? throw new ApiError(404, "Image not found.");
        return new { data = Base64Url.EncodeToString((byte[])row["chunk"]!), byteCount = row["byteCount"] };
    }

    internal static int Offset(JsonElement body)
    {
        var offset = body.Property("offset");
        Require(offset.ValueKind == JsonValueKind.Number && offset.TryGetInt32(out _) &&
            offset.GetInt32() >= 0 && offset.GetInt32() < ChatImageUploads.MaxBytes, 400, "Invalid image offset.");
        return offset.GetInt32();
    }
}
