using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Text.Json;

internal static class ChatImageUploadScenario
{
    private const int ChunkBytes = 2_000_000;
    private const int MaxBytes = 10_000_000;
    internal static readonly byte[] Png = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAIAAAACCAIAAAD91JpzAAAAFklEQVR42mP8L6fFwMDAxMDAwMDAAAAQUwFLqODtdgAAAABJRU5ErkJggg==");

    internal static async Task RunAsync(Peer peer, string chats, Guid thread, string memberToken, string outsiderToken)
    {
        var path = chats + "/image-uploads";
        var jpeg = Convert.FromBase64String(
            "/9j/4AAQSkZJRgABAQAAAQABAAD/2wBDAAgGBgcGBQgHBwcJCQgKDBQNDAsLDBkSEw8UHRofHh0aHBwgJC4nICIsIxwcKDcpLDAxNDQ0Hyc5PTgyPC4zNDL/2wBDAQkJCQwLDBgNDRgyIRwhMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjIyMjL/wAARCAACAAIDASIAAhEBAxEB/8QAFQABAQAAAAAAAAAAAAAAAAAAAAX/xAAUEAEAAAAAAAAAAAAAAAAAAAAA/8QAFQEBAQAAAAAAAAAAAAAAAAAABQf/xAAUEQEAAAAAAAAAAAAAAAAAAAAA/9oADAMBAAIRAxEAPwCEADWR/9k=");
        var webp = Convert.FromBase64String("UklGRjwAAABXRUJQVlA4IDAAAADQAQCdASoCAAIAAUAmJaACdLoB+AADsAD+7nZ//izkYjs83/5aF8tC+Whf8rQAAAA=");
        var draft = Guid.NewGuid();
        var largeImage = PadPng();
        var largeId = Guid.NewGuid();
        var firstChunk = await SendAsync(largeId, "image/png", largeImage);
        Check(firstChunk.GetProperty("uploaded").GetInt32() == ChunkBytes && !Ready(firstChunk), "Partial upload has progress.");
        await StatusAsync(largeId, thread, "thread", memberToken, HttpStatusCode.NotFound);
        await StatusAsync(largeId, draft, "draft", outsiderToken, HttpStatusCode.NotFound);
        await StatusAsync(largeId, draft, "draft", null, HttpStatusCode.NotFound);
        await SendAsync(largeId, "image/png", largeImage, offset: 2 * ChunkBytes, expected: HttpStatusCode.Conflict);
        largeImage[50] ^= 1;
        await SendAsync(largeId, "image/png", largeImage, expected: HttpStatusCode.Conflict);
        largeImage[50] ^= 1;
        var replay = await SendAsync(largeId, "image/png", largeImage);
        Check(replay.GetProperty("uploaded").GetInt32() == ChunkBytes, "Lost acknowledgement replays the same chunk.");
        for (var offset = ChunkBytes; offset < MaxBytes; offset += ChunkBytes)
        {
            var result = await SendAsync(largeId, "image/png", largeImage, offset);
            Check(result.GetProperty("uploaded").GetInt32() == offset + ChunkBytes, "Each accepted chunk advances the offset.");
        }
        Check(Ready(await StatusAsync(largeId, draft, "draft", memberToken)), "A 10 MB PNG is ready after five chunks.");
        var jpegId = Guid.NewGuid();
        Check(Ready(await SendAsync(jpegId, "image/jpeg", jpeg)), "JPEG is accepted.");
        Check(Ready(await SendAsync(Guid.NewGuid(), "image/webp", webp)), "WebP is accepted.");
        Check(Ready(await SendAsync(Guid.NewGuid(), "image/png", Png)), "Four images can be ready in the same draft.");
        await SendAsync(Guid.NewGuid(), "image/png", Png, expected: HttpStatusCode.Conflict);
        await SendAsync(Guid.NewGuid(), "image/png", webp, expected: HttpStatusCode.UnsupportedMediaType);
        await SendAsync(Guid.NewGuid(), "image/png", Png[..^1], expected: HttpStatusCode.UnsupportedMediaType);
        await SendAsync(Guid.NewGuid(), "image/png", Png, size: MaxBytes + 1, expected: HttpStatusCode.BadRequest);
        await peer.CallAsync(path, new { action = "remove", id = jpegId, destinationId = draft, destinationKind = "draft" }, token: memberToken);
        await StatusAsync(jpegId, draft, "draft", memberToken, HttpStatusCode.NotFound);
        Check(Ready(await SendAsync(Guid.NewGuid(), "image/jpeg", jpeg)), "Removing an image makes space for a replacement.");

        var threadUpload = Guid.NewGuid();
        await SendAsync(threadUpload, "image/png", Png, target: thread, token: outsiderToken, expected: HttpStatusCode.NotFound);
        Check(Ready(await SendAsync(threadUpload, "image/png", Png, target: thread)), "A member can stage an image for the intended chat.");
        await StatusAsync(threadUpload, thread, "thread", outsiderToken, HttpStatusCode.NotFound);
        await StatusAsync(threadUpload, thread, "thread", null, HttpStatusCode.NotFound);
        Console.WriteLine("PASS: Chat image staging formats, 10 MB boundary, four-image limit, replay, removal and destination/actor isolation.");

        Task<JsonElement> SendAsync(Guid id, string contentType, byte[] bytes, int offset = 0, Guid? target = null,
            string? token = null, int? size = null, HttpStatusCode expected = HttpStatusCode.OK)
            => peer.CallAsync(path, new
            {
                action = "append",
                id,
                destinationId = target ?? draft,
                destinationKind = target is null ? "draft" : "thread",
                fileName = "Example image",
                contentType,
                byteCount = size ?? bytes.Length,
                offset,
                data = Base64Url.EncodeToString(bytes.AsSpan(offset, Math.Min(bytes.Length - offset, ChunkBytes)))
            }, expected, token ?? memberToken);

        Task<JsonElement> StatusAsync(Guid id, Guid destinationId, string destinationKind, string? token,
            HttpStatusCode expected = HttpStatusCode.OK)
            => peer.CallAsync(path, new { action = "status", id, destinationId, destinationKind }, expected, token);
    }

    internal static async Task<(string Path, Guid Thread, Guid Image, string Token)> VerifyGatewayAsync(Peer follower, Peer leader, string gatewayOrigin)
    {
        var company = (await leader.CallAsync("/companies", new { name = "Gateway image transport" })).Id();
        var checkout = await leader.MakeRepositoryAsync("gateway-image-company");
        await leader.CallAsync($"/companies/{company:D}/context-repository", new { path = checkout });
        var chats = $"/chats/{company:D}";
        var path = chats + "/image-uploads";
        var person = await leader.CallAsync(chats + "/people", new { name = "Gateway image test" });
        var token = person.Text("token");
        var thread = (await leader.CallAsync(chats, new
        {
            title = "Image transport check",
            people = new[] { person.GetProperty("person").Id() }
        })).Id();
        var id = Guid.NewGuid();
        var image = PadPng();
        for (var offset = 0; offset < image.Length; offset += ChunkBytes)
        {
            var result = await follower.CallAsync(path, new
            {
                action = "append", id, destinationKind = "thread", destinationId = thread,
                fileName = "Gateway image.png", contentType = "image/png", byteCount = image.Length, offset,
                data = Base64Url.EncodeToString(image.AsSpan(offset, ChunkBytes))
            }, token: token, origin: offset == 0 ? null : gatewayOrigin);
            Check(result.GetProperty("uploaded").GetInt32() == offset + ChunkBytes,
                "The upload resumes across follower and public gateway ingress.");
        }
        var ready = await follower.CallAsync(path, new { action = "status", id, destinationId = thread, destinationKind = "thread" },
            token: token, origin: gatewayOrigin);
        Check(Ready(ready), "The full image is staged at the leader.");
        await follower.CallAsync($"{chats}/{thread:D}", new
        {
            operationId = Guid.NewGuid(), body = "Transferred image", attachmentIds = new[] { id }
        }, token: token, origin: gatewayOrigin);
        var post = (await leader.CallAsync($"{chats}/{thread:D}")).Records("posts").Single();
        Console.WriteLine("PASS: 10 MB staged image resumes across follower forwarding and public gateway ingress.");
        return (chats + "/images", thread, post.Records("images").Single().Id(), token);
    }

    private static bool Ready(JsonElement upload) => upload.GetProperty("ready").GetBoolean();

    private static byte[] PadPng()
    {
        // Insert a valid private ancillary chunk immediately before IEND.
        const int iendLength = 12;
        const int chunkOverhead = 12;
        var beforeEnd = Png.Length - iendLength;
        var image = new byte[MaxBytes];
        var payload = MaxBytes - Png.Length - chunkOverhead;
        Png.AsSpan(0, beforeEnd).CopyTo(image);
        BinaryPrimitives.WriteInt32BigEndian(image.AsSpan(beforeEnd), payload);
        "stUd"u8.CopyTo(image.AsSpan(beforeEnd + 4));
        image.AsSpan(beforeEnd + 8, payload).Fill(0xff);
        var crc = uint.MaxValue;
        foreach (var value in image.AsSpan(beforeEnd + 4, payload + 4))
        {
            crc ^= value;
            for (var bit = 0; bit < 8; bit++)
                crc = (crc >> 1) ^ ((crc & 1) == 1 ? 0xedb88320 : 0);
        }
        BinaryPrimitives.WriteUInt32BigEndian(image.AsSpan(MaxBytes - iendLength - 4), ~crc);
        Png.AsSpan(beforeEnd).CopyTo(image.AsSpan(MaxBytes - iendLength));
        return image;
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
