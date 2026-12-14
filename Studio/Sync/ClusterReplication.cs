using static AiStudio.SyncStore;

namespace AiStudio;

public sealed partial class Cluster
{
    private async Task SyncLoopAsync()
    {
        var ct = _shutdown.Token;
        using var ticker = new PeriodicTimer(TimeSpan.FromSeconds(2.5));
        try
        {
            do { await SyncTickAsync(ct); }
            while (await ticker.WaitForNextTickAsync(ct));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
    }

    private async Task SyncTickAsync(CancellationToken ct)
    {
        var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_gate)
        {
            if (_promoting || _freezing || _guardLost) return;
            _currentSync = completed.Task;
        }

        try
        {
            await CheckGuardAsync(ct);
            await SyncOnceAsync(ct);
            _lastError = null;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception exception)
        {
            if (_lastError != exception.Message) Console.Error.WriteLine($"Peer sync: {exception.Message}");
            _lastError = exception.Message;
        }
        finally
        {
            lock (_gate) _currentSync = null;
            completed.TrySetResult();
        }
    }

    private async Task CheckGuardAsync(CancellationToken ct)
    {
        try
        {
            await Sql.OneAsync(_guard, null, "SELECT 1 AS alive", [], ct);
        }
        catch
        {
            if (!ct.IsCancellationRequested) _guardLost = true;
            throw;
        }
    }

    private async Task SyncOnceAsync(CancellationToken ct)
    {
        var operations = await _store.PendingOperationsAsync(ct);
        var expected = _state;
        if (expected.Role == "master")
        {
            if (operations.Length > 0)
            {
                await MasterWriteAsync(async () =>
                {
                    var receipts = await _store.ApplyOperationsAsync(operations, ct);
                    await _store.AcceptReceiptsAsync(receipts, ct);
                    return true;
                });
            }
            return;
        }

        if (expected.MasterOrigin is null || string.IsNullOrEmpty(_clusterToken)) return;
        var response = await RequestAsync<SyncReply>(expected.MasterOrigin, "/api/cluster/snapshot", _clusterToken,
            new { Revision = expected.SyncedRevision, expected.Epoch, expected.ClusterId },
            TimeSpan.FromSeconds(10), ct);
        Require(response.ClusterId is not null && (expected.ClusterId is null || response.ClusterId == expected.ClusterId),
            409, "This peer belongs to another cluster. Its history will not replace local records.");
        Require(response.MasterId is not null && response.Epoch >= expected.Epoch, 409, "Received data from an older master.");
        Require(response.Epoch > expected.Epoch || expected.MasterId is null || response.MasterId == expected.MasterId,
            409, "This node received a different leader for its current term.");

        if (response.Redirect is not null)
        {
            var nextOrigin = PeerOrigin(response.Redirect);
            Require(nextOrigin != _origin, 409, "This node has a pending handoff. Retry Promote to finish it.");
            Require(nextOrigin != expected.MasterOrigin, 409, "The peer is waiting for promotion.");
            await using var connection = await _database.OpenConnectionAsync(ct);
            var redirected = (await Sql.OneAsync(connection, null, """
                UPDATE sync_identity SET master_id=$1,master_origin=$2,epoch=$3,synced_revision=NULL,cluster_id=$4
                WHERE singleton RETURNING *
                """, [response.MasterId, nextOrigin, response.Epoch, response.ClusterId], ct))!;
            _state = ReadIdentity(redirected);
            return;
        }

        var masterOrigin = expected.MasterOrigin;
        if (response.MasterOrigin is not null && new Uri(expected.MasterOrigin).AbsolutePath == "/leader")
        {
            var advertised = PeerOrigin(response.MasterOrigin);
            Require(new Uri(advertised).Authority == new Uri(expected.MasterOrigin).Authority &&
                new Uri(advertised).AbsolutePath == $"/peers/{response.MasterId:D}", 409,
                "The gateway returned an invalid leader address.");
            masterOrigin = advertised;
        }
        await using (var connection = await _database.OpenConnectionAsync(ct))
        await using (var transaction = await connection.BeginTransactionAsync(ct))
        {
            if (response.Data is { } rows)
            {
                await CopyChatImagesAsync(connection, transaction, rows, masterOrigin, ct);
                await InstallAsync(connection, transaction, new SyncImage(response.Revision ?? "", rows), ct);
            }
            var updated = (await Sql.OneAsync(connection, transaction, """
                UPDATE sync_identity SET master_id=$1,epoch=$2,last_synced_at=now(),synced_revision=$3,
                  handoff=NULL,cluster_id=$4,master_origin=$5 WHERE singleton RETURNING *
                """, [response.MasterId, response.Epoch, response.Revision, response.ClusterId, masterOrigin], ct))!;
            await transaction.CommitAsync(ct);
            _state = ReadIdentity(updated);
        }

        if (operations.Length > 0)
        {
            var receipts = await RequestAsync<ReceiptReply>(masterOrigin, "/api/cluster/operations", _clusterToken,
                new { operations }, TimeSpan.FromSeconds(10), ct);
            await _store.AcceptReceiptsAsync(receipts.Receipts, ct);
        }
    }

    public async ValueTask DisposeAsync()
    {
        await _shutdown.CancelAsync();
        if (_syncLoop is not null) await _syncLoop;
        try
        {
            if (_guard.State == System.Data.ConnectionState.Open)
                await Sql.ExecuteAsync(_guard, null, """
                    SELECT pg_advisory_unlock(hashtextextended(current_database() || ':' || current_schema(), 431793))
                    """, [], CancellationToken.None);
        }
        finally
        {
            await _guard.DisposeAsync();
            _shutdown.Dispose();
            _client.Dispose();
        }
    }
}
