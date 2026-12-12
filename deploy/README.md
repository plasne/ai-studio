# Azure Container Apps gateway

The gateway serves the Studio browser UI and forwards API requests to the current cluster master. All company data, work leases, and election state stay on the peers. Phones and runner machines use the gateway’s HTTPS URL. A master connects outbound via a WebSocket.

## Build and configure

Build from the repository root and publish the image to a registry that the Container App can pull from.

```sh
docker build --platform linux/amd64 -f deploy/Dockerfile -t ai-studio-gateway .
```

Deploy [gateway.bicep](gateway.bicep) into an existing Container Apps environment. Provide the image reference, cluster ID, a random operator token, and a JSON object mapping each authorized peer's node ID to its own random gateway token. Use secrets for the tokens. The Bicep template assumes the image is pullable without credentials. Configure registry authentication separately for a private image. A parameters file can supply `environmentId`, `image`, `clusterId`, `operatorToken`, and `peerCredentials`. Keep it outside the repository.

```sh
az deployment group create --resource-group "$AZURE_RESOURCE_GROUP" \
  --template-file deploy/gateway.bicep --parameters @"$AI_STUDIO_PARAMS"
```

On every machine that can become master, set:

| Setting | Value |
| --- | --- |
| `STUDIO_GATEWAY_URL` | The gateway's HTTPS origin |
| `STUDIO_GATEWAY_PEER_TOKEN` | The token in the gateway's peer map for this machine's node ID |
| `STUDIO_ADMIN_TOKEN` | The local Studio administrator token |

Make these settings available to the Studio process when you start or restart it. The gateway operator token is the one to enter on the phone. Runner clients use their existing runner tokens.

Keep one gateway replica. The process remembers the greatest leader epoch it has seen and disconnects an older peer when the next master arrives. The peers still enforce which node may mutate data. Requests may see a 503 while there is no connected master and 504 if a forwarded request times out. On reconnection the UI or relay can reload current state.

The gateway accepts HTTP connections for testing on localhost. Use HTTPS from other machines. The unauthenticated `/gateway/health` endpoint reports the gateway process itself so Azure can leave it running while a peer reconnects.

## Verify locally

```sh
dotnet run --project deploy/GatewaySmoke/GatewaySmoke.csproj
```

The smoke test uses real local HTTP and WebSocket servers. It checks operator credentials, proxied runner credentials, election transitions, and refusal of a rival peer in the same epoch.

[Container Apps image requirements](https://learn.microsoft.com/en-us/azure/container-apps/containers) · [Container Apps ingress documentation](https://learn.microsoft.com/en-us/azure/container-apps/ingress-how-to)

## Sync through Azure without peer inbound ports

Supply `clusterTransportToken` to the Bicep template and set the same value as `STUDIO_CLUSTER_TOKEN` on the peers. Add `STUDIO_GATEWAY_TRANSPORT=1` on each peer. Peers retain their own `STUDIO_GATEWAY_PEER_TOKEN` and `STUDIO_GATEWAY_URL`. Each connects outward, and the gateway routes authenticated cluster calls to their enrolled node IDs. Browser commands continue to use the current leader.

For a joining node with a fresh database, set `STUDIO_SYNC_UPSTREAM=https://<gateway-host>/leader`. Start it to get its node ID from local `/api/sync`, then include the ID and a unique peer token in the gateway configuration. The peer gets its own gateway address and reconnects after enrollment. Run handoff from the destination's own dashboard. The public phone URL remains unchanged.

The default `small` deployment uses 0.25 vCPU and 0.5 GiB. Choose `medium` for 0.5 vCPU and 1 GiB. This version caps a forwarded request or response at 6 MiB. Cluster sync currently transfers a fresh snapshot when shared state changes, so direct HTTPS is available when a snapshot outgrows that limit. Runner streaming is local on full peers. Standalone runners that use the gateway API catch up via their polling fallback.

If your build environment uses a NuGet mirror, supply its public package source as the Docker build argument `NUGET_SOURCE`.
