using System.Text.Json;
using System.Security.Cryptography;
using System.Text;
using Npgsql;
using NpgsqlTypes;

namespace AiStudio;

public sealed class ApiError(int status, string message) : Exception(message)
{
    public int Status { get; } = status;
}

public static class Input
{
    public static void Require(bool condition, int status, string message)
    {
        if (!condition) throw new ApiError(status, message);
    }

    public static JsonElement Property(this JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) ? value : default;

    public static string? Optional(this JsonElement value) =>
        value.ValueKind is JsonValueKind.Undefined or JsonValueKind.Null ? null :
        value.ValueKind == JsonValueKind.String ? value.GetString() : throw new ApiError(400, "Expected text.");

    public static string Text(this JsonElement value, string label, int maximum = 500, bool required = true)
    {
        var text = value.Optional()?.Trim() ?? "";
        Require((!required || text.Length > 0) && text.Length <= maximum && !text.Contains('\0'), 400,
            $"{label} must be {(required ? "1 to " : "at most ")}{maximum} characters.");
        return text;
    }

    public static Guid Id(string? value, string label = "ID") =>
        Guid.TryParseExact(value, "D", out var id) ? id : throw new ApiError(400, $"{label} must be a UUID.");

    public static Guid? OptionalId(this JsonElement value, string label) =>
        value.Optional() is { Length: > 0 } text ? Id(text, label) : null;

    public static string Choice(this JsonElement value, string label, params string[] choices)
    {
        var text = value.Optional();
        Require(text != null && choices.Contains(text), 400, $"{label} must be one of {string.Join(", ", choices)}.");
        return text!;
    }

    public static string Digest(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    public static bool Matches(string a, string b) => CryptographicOperations.FixedTimeEquals(
        SHA256.HashData(Encoding.UTF8.GetBytes(a)), SHA256.HashData(Encoding.UTF8.GetBytes(b)));
    public static string Token() => Convert.ToBase64String(RandomNumberGenerator.GetBytes(32)).TrimEnd('=').Replace('+', '-').Replace('/', '_');
    public static string Bearer(HttpRequest request)
    {
        var header = request.Headers.Authorization.ToString();
        return header.StartsWith("Bearer ", StringComparison.Ordinal) ? header[7..] : "";
    }

    public static Guid GuidValue(this Dictionary<string, object?> row, string key) => (Guid)row[key]!;
    public static string? TextValue(this Dictionary<string, object?> row, string key) => row.GetValueOrDefault(key) as string;
    public static JsonElement JsonValue(this Dictionary<string, object?> row, string key) =>
        row.GetValueOrDefault(key) is JsonElement json ? json : default;
}

public static class Sql
{
    public static async Task<List<Dictionary<string, object?>>> ManyAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, object?[] args, CancellationToken ct = default)
    {
        await using var command = Command(connection, transaction, sql, args);
        await using var reader = await command.ExecuteReaderAsync(ct);
        var result = new List<Dictionary<string, object?>>();
        while (await reader.ReadAsync(ct))
        {
            var row = new Dictionary<string, object?>(StringComparer.Ordinal);
            for (var i = 0; i < reader.FieldCount; i++)
            {
                object? value = null;
                if (!await reader.IsDBNullAsync(i, ct))
                {
                    value = reader.GetDataTypeName(i) is "json" or "jsonb"
                        ? JsonSerializer.Deserialize<JsonElement>(reader.GetString(i)) : reader.GetValue(i);
                }
                row[Camel(reader.GetName(i))] = value;
            }
            result.Add(row);
        }
        return result;
    }

    public static async Task<Dictionary<string, object?>?> OneAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, object?[] args, CancellationToken ct = default) =>
        (await ManyAsync(connection, transaction, sql, args, ct)).FirstOrDefault();

    public static async Task<int> ExecuteAsync(
        NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, object?[] args, CancellationToken ct = default)
    {
        await using var command = Command(connection, transaction, sql, args);
        return await command.ExecuteNonQueryAsync(ct);
    }

    private static NpgsqlCommand Command(NpgsqlConnection connection, NpgsqlTransaction? transaction, string sql, object?[] args)
    {
        var command = new NpgsqlCommand(sql, connection, transaction);
        foreach (var arg in args)
        {
            if (arg is JsonElement element)
                command.Parameters.Add(new NpgsqlParameter { NpgsqlDbType = NpgsqlDbType.Jsonb, Value = element.GetRawText() });
            else
                command.Parameters.Add(new NpgsqlParameter { Value = arg ?? DBNull.Value });
        }
        return command;
    }

    private static string Camel(string column)
    {
        if (!column.Contains('_')) return column;
        var parts = column.Split('_', StringSplitOptions.RemoveEmptyEntries);
        return parts[0] + string.Concat(parts.Skip(1).Select(p => char.ToUpperInvariant(p[0]) + p[1..]));
    }
}
