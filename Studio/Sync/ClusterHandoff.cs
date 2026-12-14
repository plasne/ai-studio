using System.Text.Json;
using Npgsql;
using static AiStudio.SyncStore;

namespace AiStudio;

public sealed partial class Cluster
{
    private async Task<object> SnapshotForPeerAsync(JsonElement body, CancellationToken ct)
    {
        var expectedClusterId = OptionalGuid(body, "clusterId");
        var state = _state;
        Require(expectedClusterId is null || expectedClusterId == state.ClusterId,
            409, "This node belongs to another cluster.");
        if (state.Role == "follower")
            return new { Redirect = state.MasterOrigin, state.Epoch, state.MasterId, state.ClusterId };

        Require(IsLeader, 409, "Handoff in progress.");
        var knownRevision = Integer(body, "epoch") == state.Epoch ? Text(body, "revision") : null;
        await using var connection = await _database.OpenConnectionAsync(ct);
        var image = await SnapshotAsync(connection, null, knownRevision, ct);
        Require(IsLeader && _state.Epoch == state.Epoch, 409, "The master changed during this sync. Retry.");
        return new { image.Revision, image.Data, state.Epoch, MasterId = state.NodeId, state.ClusterId, MasterOrigin = _origin };
    }

    private async Task<object> TransferAsync(JsonElement body, CancellationToken ct)
    {
        var destinationId = ReadGuid(body, "nodeId", "Destination node");
        var destination = PeerOrigin(Text(body, "origin") ?? "");
        var expectedEpoch = Integer(body, "expectedEpoch");
        var expectedMasterId = OptionalGuid(body, "expectedMasterId");
        var expectedClusterId = OptionalGuid(body, "clusterId");
        Task[]? writes = null;
        Handoff? retry = null;
        Identity before;
        lock (_gate)
        {
            before = _state;
            Require(expectedClusterId == before.ClusterId, 409, "The destination belongs to another cluster.");
            Require(destinationId != before.NodeId && destination != _origin, 400, "Choose a different node.");
            var recent = before.Handoff;
            if (before.Role == "follower" && recent?.NodeId == destinationId && recent.Origin == destination
                && recent.FromEpoch == expectedEpoch && recent.FromNodeId == expectedMasterId)
                retry = recent;
            else
            {
                Require(CanWrite && before.MasterId == expectedMasterId && before.Epoch == expectedEpoch,
                    409, "The current master or term changed. Sync before trying again.");
                _freezing = true;
                writes = [.. _writes];
            }
        }

        if (retry is not null)
        {
            await using var connection = await _database.OpenConnectionAsync(ct);
            return Grant(retry, await SnapshotAsync(connection, null, null, ct));
        }

        try
        {
            await Task.WhenAll(writes!).WaitAsync(ct);
            await using var connection = await _database.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            Require(await Sql.OneAsync(connection, transaction, "SELECT id FROM runs WHERE status='running' UNION ALL SELECT id FROM conversation_turns WHERE status='running' LIMIT 1", [], ct)
                is null, 409, "Finish or cancel running work before moving the master.");

            var handoff = new Handoff(destinationId, destination, before.Epoch, checked(before.Epoch + 1), before.NodeId, before.ClusterId);
            var row = (await Sql.OneAsync(connection, transaction, """
                UPDATE sync_identity SET role='follower',master_id=$1,master_origin=$2,epoch=$3,handoff=$4::jsonb,
                  last_synced_at=NULL,synced_revision=NULL WHERE singleton RETURNING *
                """, [destinationId, destination, handoff.Epoch, JsonSerializer.Serialize(handoff, Wire)], ct))!;
            var image = await SnapshotAsync(connection, transaction, null, ct);
            var changed = ReadIdentity(row);
            await CommitRoleAsync(transaction, changed);
            return Grant(handoff, image);
        }
        finally
        {
            lock (_gate) _freezing = false;
        }
    }

    public async Task<object> PromoteAsync(CancellationToken ct)
    {
        Task? sync;
        lock (_gate)
        {
            Require(_state.Role == "follower" && _state.MasterId is not null && !_promoting && !_guardLost,
                409, "Sync with the current master before requesting a handoff.");
            _promoting = true;
            sync = _currentSync;
        }

        try
        {
            if (sync is not null) await sync.WaitAsync(ct);
            var before = _state;
            JsonElement grant;
            try
            {
                grant = await RequestAsync<JsonElement>(before.MasterOrigin!, "/api/cluster/transfer", _clusterToken!,
                    new { before.NodeId, Origin = _origin, ExpectedEpoch = before.Epoch, ExpectedMasterId = before.MasterId, before.ClusterId },
                    TimeSpan.FromSeconds(10), ct);
            }
            catch (Exception exception) when (exception is HttpRequestException or JsonException
                || exception is OperationCanceledException && !ct.IsCancellationRequested)
            {
                throw new ApiError(503, "The current master is unreachable. Retry the handoff when it reconnects.");
            }

            var epoch = Integer(grant, "epoch");
            Require(OptionalGuid(grant, "nodeId") == before.NodeId && Text(grant, "origin") == _origin &&
                OptionalGuid(grant, "fromNodeId") == before.MasterId && OptionalGuid(grant, "clusterId") == before.ClusterId &&
                Integer(grant, "fromEpoch") == before.Epoch && epoch == before.Epoch + 1,
                409, "The handoff did not authorize this node.");
            var image = new SyncImage(Text(grant, "revision") ?? "", Property(grant, "data"));
            await using var connection = await _database.OpenConnectionAsync(ct);
            await using var transaction = await connection.BeginTransactionAsync(ct);
            await CopyChatImagesAsync(connection, transaction, image.Data, before.MasterOrigin!, ct);
            await InstallAsync(connection, transaction, image, ct);
            var row = (await Sql.OneAsync(connection, transaction, """
                UPDATE sync_identity SET role='master',master_id=node_id,master_origin=$1,epoch=$2,handoff=NULL,
                  last_synced_at=now(),synced_revision=$3 WHERE singleton RETURNING *
                """, [_origin, epoch, image.Revision], ct))!;
            await CommitRoleAsync(transaction, ReadIdentity(row));
            _lastError = null;
            return await StatusAsync(ct);
        }
        finally
        {
            lock (_gate) _promoting = false;
        }
    }

    private async Task CommitRoleAsync(NpgsqlTransaction transaction, Identity newState)
    {
        try
        {
            // Once the role change reaches COMMIT, finish it even if the client disconnects.
            await transaction.CommitAsync(CancellationToken.None);
            _state = newState;
        }
        catch
        {
            // A connection failure can make COMMIT ambiguous. Refuse writes until a restart reloads the durable role.
            _guardLost = true;
            throw;
        }
    }

    private static object Grant(Handoff handoff, SyncImage image) => new
    {
        handoff.NodeId, handoff.Origin, handoff.FromEpoch, handoff.Epoch, handoff.FromNodeId,
        handoff.ClusterId, image.Revision, image.Data,
    };
}
