using System.Buffers.Text;
using System.Net;
using System.Text.Json;

internal static class ChatImageDeliveryScenario
{
    internal static async Task RunAsync(Peer peer)
    {
        var company = (await peer.CallAsync("/companies", new { name = "Image delivery" })).Id();
        var companyPath = $"/companies/{company:D}";
        var chats = $"/chats/{company:D}";
        var checkout = await peer.MakeRepositoryAsync("image-delivery");
        await peer.CallAsync(companyPath + "/context-repository", new { path = checkout });
        var member = await peer.CallAsync(chats + "/people", new { name = "Image reader" });
        var reader = member.GetProperty("person").Id();
        var outsider = await peer.CallAsync(chats + "/people", new { name = "Other reader" });
        var imageAgent = await AgentAsync("Image agent");
        var textAgent = await AgentAsync("Text agent");
        var relay = await peer.CallAsync(companyPath + "/runners", new { name = "Image delivery relay" });
        var token = relay.Text("token");
        await AdvertiseAsync(true);
        await peer.CallAsync(companyPath + $"/agents/{imageAgent:D}/conversation", new { runnerId = relay.Id(), profileId = "native" });
        await peer.CallAsync(companyPath + $"/agents/{textAgent:D}/conversation", new { runnerId = relay.Id(), profileId = "demo" });

        var draftId = Guid.NewGuid();
        var attachment = await UploadAsync(draftId, "draft");
        var first = new { operationId = Guid.NewGuid(), draftId, body = "", title = "First image", people = new[] { reader },
            agents = new[] { imageAgent, textAgent }, askAgents = new[] { imageAgent }, attachmentIds = new[] { attachment } };
        var delivered = (await peer.CallAsync(chats + "/first-message", first)).GetProperty("delivery");
        var thread = delivered.Id();
        var firstPost = delivered.Id("postId");
        Check((await peer.CallAsync(chats + "/first-message", first)).GetProperty("delivery").Id("postId") == firstPost,
            "First send replays one committed image post.");
        var path = $"{chats}/{thread:D}";
        var post = (await peer.CallAsync(path, token: member.Text("token"))).Records("posts").Single();
        var image = post.Records("images").Single();
        Check(post.Id() == firstPost && post.Text("body") == "", "An invited reader sees the image-only post in the new chat.");
        await VerifyImageAsync(await ReadImageAsync(image.Id(), thread, member.Text("token")));
        await ReadImageAsync(image.Id(), thread, outsider.Text("token"), HttpStatusCode.NotFound);

        var turn = (await peer.CallAsync("/relay/claim", new { lane = "chat" }, token: token)).GetProperty("conversation");
        Check(turn.GetProperty("agent").Id() == imageAgent && turn.Records("images").Single().Id() == image.Id(),
            "Only the requested image-capable turn claims the intended image metadata.");
        var imagePath = $"/relay/conversations/{turn.Id():D}/image";
        await peer.CallAsync(imagePath, new { leaseToken = Guid.NewGuid(), id = image.Id(), offset = 0 },
            expected: HttpStatusCode.Conflict, token: token);
        await VerifyImageAsync(await peer.CallAsync(imagePath, new { leaseToken = turn.Id("leaseToken"), id = image.Id(), offset = 0 }, token: token));
        await peer.CallAsync($"/relay/conversations/{turn.Id():D}/finish", new
        {
            leaseToken = turn.Id("leaseToken"),
            status = "succeeded",
            result = "NO_REPLY"
        }, token: token);
        await peer.CallAsync(imagePath, new { leaseToken = turn.Id("leaseToken"), id = image.Id(), offset = 0 },
            expected: HttpStatusCode.Conflict, token: token);

        var next = await UploadAsync(thread, "thread");
        var later = new { operationId = Guid.NewGuid(), body = "A caption", askAgents = new[] { imageAgent }, attachmentIds = new[] { next } };
        await AdvertiseAsync(false);
        var review = (await peer.CallAsync(path, later)).GetProperty("attachmentReview");
        Check(review.Records("unsupported").Single().GetGuid() == imageAgent, "A changed profile requires a fresh confirmation.");
        Check((await peer.CallAsync(path)).Records("posts").Count() == 1, "Review commits neither the post nor its images.");
        await AdvertiseAsync(true);
        var nextPost = (await peer.CallAsync(path, later)).Id();
        Check((await peer.CallAsync(path, later)).Id() == nextPost, "The same retry key returns the committed post.");
        Check((await peer.CallAsync(path)).Records("posts").Last().Records("images").Count() == 1, "A retried existing send has one image.");
        await peer.CallAsync(path, later with { attachmentIds = Array.Empty<Guid>() }, expected: HttpStatusCode.Conflict);
        await ReadImageAsync(image.Id(), Guid.NewGuid(), member.Text("token"), HttpStatusCode.NotFound);

        var fallbackAttachment = await UploadAsync(thread, "thread");
        var fallback = new { operationId = Guid.NewGuid(), body = "Text fallback", askAgents = new[] { textAgent },
            attachmentIds = new[] { fallbackAttachment } };
        Check((await peer.CallAsync(path, fallback)).GetProperty("attachmentReview").Records("unsupported").Single().GetGuid() == textAgent,
            "Text-only recipient information identifies the requested agent.");
        var textOnly = (await peer.CallAsync(path, fallback with { operationId = Guid.NewGuid(), attachmentIds = Array.Empty<Guid>() })).Id();
        var textPost = (await peer.CallAsync(path)).Records("posts").Last();
        Check(textPost.Id() == textOnly && !textPost.Records("images").Any(), "Explicit text-only send commits to the same thread.");
        Console.WriteLine("PASS: first and existing image sends, exact bytes on a leased turn, membership, capability changes, explicit fallback and immutable replay.");

        async Task<Guid> AgentAsync(string name) => (await peer.CallAsync(companyPath + "/agents",
            new { name, teamIds = Array.Empty<Guid>(), roleIds = Array.Empty<Guid>() })).Id();

        async Task AdvertiseAsync(bool capable) => await peer.CallAsync("/relay/heartbeat", new
        {
            profiles = new object[]
            {
                new { id = "native", harness = "routing", supportsConversation = true, nativeChatImages = capable,
                    choices = new[] { new { model = "gpt-5.4", accountId = "native-codex", account = "Fixture Codex",
                        harness = "codex", reservePercent = 0 } } },
                new { id = "demo", harness = "demo", nativeChatImages = false }
            },
            repositories = Array.Empty<string>()
        }, token: token);

        async Task<Guid> UploadAsync(Guid destinationId, string destinationKind)
        {
            var id = Guid.NewGuid();
            await peer.CallAsync(chats + "/image-uploads", new
            {
                action = "append", id, destinationId, destinationKind, fileName = "Selected.png",
                contentType = "image/png", offset = 0, byteCount = ChatImageUploadScenario.Png.Length,
                data = Base64Url.EncodeToString(ChatImageUploadScenario.Png)
            });
            return id;
        }

        Task<JsonElement> ReadImageAsync(Guid id, Guid threadId, string readerToken, HttpStatusCode status = HttpStatusCode.OK) =>
            peer.CallAsync(chats + "/images", new { id, threadId, offset = 0 }, expected: status, token: readerToken);

        static Task VerifyImageAsync(JsonElement result)
        {
            Check(Base64Url.DecodeFromChars(result.Text("data")).SequenceEqual(ChatImageUploadScenario.Png),
                "Delivered bytes match the selected fixture.");
            return Task.CompletedTask;
        }
    }

    private static void Check(bool condition, string message)
    {
        if (!condition) throw new InvalidOperationException(message);
    }
}
