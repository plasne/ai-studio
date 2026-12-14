using System.Buffers;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AiStudio.Gateway;

public sealed record GatewayLeader(Guid NodeId, Guid ClusterId, int Epoch, bool IsLeader = true);

internal sealed record GatewayRequest(
    Guid Id, string Method, string PathAndQuery, string? ContentType, string? RunnerToken, byte[] Body, bool PeerTraffic = false);

internal sealed record GatewayResponse(
    Guid Id, int Status, string? ContentType, byte[] Body);

internal static class GatewayProtocol
{
    public const string PeerPath = "/gateway/peer";
    public const string Subprotocol = "ai-studio-gateway-v1";
    public const int MaxBody = 6 * 1024 * 1024;
    public const int MaxConcurrentRequests = 32;
    public static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(25);
    static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    static readonly HashSet<string> Methods = ["GET", "POST", "PATCH", "PUT", "DELETE", "HEAD"];

    public static bool AllowedMethod(string method) => Methods.Contains(method);

    public static bool IsApiPath(string path) =>
        path.StartsWith("/api/", StringComparison.Ordinal) &&
        !path.StartsWith("/api/cluster/", StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith("/api/local-accounts", StringComparison.OrdinalIgnoreCase) &&
        !path.StartsWith("/api/local-folders", StringComparison.OrdinalIgnoreCase) &&
        !path.Contains('\\') && !path.Contains('#') &&
        !path.Any(char.IsControl);

    public static bool IsClusterPath(string path) => path is
        "/api/cluster/snapshot" or "/api/cluster/transfer" or "/api/cluster/operations" or "/api/cluster/runner" or "/api/cluster/chat-image";

    public static bool IsRunnerPath(string path) =>
        path.StartsWith("/api/relay/", StringComparison.Ordinal) ||
        path.StartsWith("/api/run-tools/", StringComparison.Ordinal);

    public static bool IsChatPath(string path) => path.StartsWith("/api/chats/", StringComparison.Ordinal);

    public static bool IsApprovalPath(string path) =>
        path == "/api/approvals" ||
        path.StartsWith("/api/approvals/", StringComparison.Ordinal) &&
        Guid.TryParseExact(path["/api/approvals/".Length..], "D", out _);

    public static bool MatchesSecret(string? supplied, string expected)
    {
        if (string.IsNullOrWhiteSpace(supplied) || supplied.Length > 512) return false;
        return CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(supplied)), SHA256.HashData(Encoding.UTF8.GetBytes(expected)));
    }

    public static string Secret(string name)
    {
        var value = Environment.GetEnvironmentVariable(name)?.Trim();
        return value is { Length: >= 24 and <= 512 }
            ? value : throw new InvalidOperationException($"{name} must contain a token of 24 to 512 characters.");
    }

    public static async Task<byte[]> ReadBodyAsync(Stream stream, CancellationToken cancellationToken)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var contents = new MemoryStream();
            while (true)
            {
                var read = await stream.ReadAsync(buffer.AsMemory(), cancellationToken);
                if (read == 0) return contents.ToArray();
                if (contents.Length + read > MaxBody) throw new GatewayBodyTooLargeException();
                contents.Write(buffer, 0, read);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public static async Task<T?> ReceiveAsync<T>(WebSocket socket, CancellationToken cancellationToken) where T : class
    {
        var buffer = ArrayPool<byte>.Shared.Rent(16 * 1024);
        try
        {
            using var contents = new MemoryStream();
            while (true)
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), cancellationToken);
                if (frame.MessageType == WebSocketMessageType.Close) return null;
                if (frame.MessageType != WebSocketMessageType.Text || contents.Length + frame.Count > 2L * MaxBody)
                    throw new InvalidDataException("Invalid gateway frame.");
                contents.Write(buffer, 0, frame.Count);
                if (frame.EndOfMessage) return JsonSerializer.Deserialize<T>(contents.ToArray(), Json);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer, clearArray: true);
        }
    }

    public static async Task SendAsync<T>(WebSocket socket, SemaphoreSlim gate, T message, CancellationToken cancellationToken)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(message, Json);
        await gate.WaitAsync(cancellationToken);
        try
        {
            await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, cancellationToken);
        }
        finally
        {
            gate.Release();
        }
    }
}

internal sealed class GatewayBodyTooLargeException : Exception;
