using System.Threading.Channels;
using Npgsql;

namespace AiStudio;

internal sealed class RunnerWake(NpgsqlDataSource database)
{
    private readonly Dictionary<Channel<bool>, Guid> _subscriptions = [];
    private readonly object _gate = new();

    public async Task ListenAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await using var conn = await database.OpenConnectionAsync(ct);
                var row = await Sql.OneAsync(conn, null, "SELECT md5(current_schema()) AS scope", [], ct);
                conn.Notification += (_, notification) => { if (Guid.TryParse(notification.Payload, out var company)) Wake(company); };
                await Sql.ExecuteAsync(conn, null, $"LISTEN studio_runner_wake_{row!["scope"]}", [], ct);
                while (!ct.IsCancellationRequested) await conn.WaitAsync(ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (NpgsqlException)
            {
                await Task.Delay(1500, ct);
            }
        }
    }

    private void Wake(Guid company)
    {
        lock (_gate)
            foreach (var subscriber in _subscriptions)
                if (subscriber.Value == company) subscriber.Key.Writer.TryWrite(true);
    }

    public async Task StreamAsync(HttpContext context, Guid company)
    {
        var ct = context.RequestAborted;
        var channel = Channel.CreateBounded<bool>(new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropWrite });
        lock (_gate) _subscriptions.Add(channel, company);
        try
        {
            context.Response.ContentType = "text/event-stream";
            context.Response.Headers["X-Accel-Buffering"] = "no";
            await context.Response.WriteAsync(": ready\n\n", ct);
            await context.Response.Body.FlushAsync(ct);
            while (!ct.IsCancellationRequested)
            {
                using var heartbeat = CancellationTokenSource.CreateLinkedTokenSource(ct);
                heartbeat.CancelAfter(TimeSpan.FromSeconds(15));
                var notified = false;
                try { notified = await channel.Reader.ReadAsync(heartbeat.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
                await context.Response.WriteAsync(notified ? "event: wake\ndata: {}\n\n" : ": keepalive\n\n", ct);
                await context.Response.Body.FlushAsync(ct);
            }
        }
        finally
        {
            lock (_gate) _subscriptions.Remove(channel);
        }
    }
}
