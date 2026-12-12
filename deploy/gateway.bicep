@description('Name of the Azure Container App.')
param appName string = 'ai-studio-gateway'

@description('Resource ID of the existing Container Apps environment.')
param environmentId string

@description('Registry image of the gateway that the Container App can pull.')
param image string

@description('ID returned by the Studio cluster status endpoint.')
param clusterId string

@secure()
@description('Token phone and browser users enter to access Studio.')
param operatorToken string

@secure()
@description('JSON mapping each authorized peer node ID to its gateway token.')
param peerCredentials string

@secure()
@description('Shared AI Studio cluster token for peer-to-peer tunnels. Leave empty for phone access only.')
param clusterTransportToken string = ''

@description('Replica size. Small uses 0.25 vCPU and 0.5 GiB.')
@allowed(['small', 'medium'])
param replicaSize string = 'small'

@description('Location of the Container Apps environment.')
param location string = resourceGroup().location

resource gateway 'Microsoft.App/containerApps@2024-03-01' = {
  name: appName
  location: location
  properties: {
    environmentId: environmentId
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'http'
        allowInsecure: false
      }
      secrets: concat([
        {
          name: 'operator-token'
          value: operatorToken
        }
        {
          name: 'peer-credentials'
          value: peerCredentials
        }
      ], empty(clusterTransportToken) ? [] : [
        {
          name: 'cluster-transport-token'
          value: clusterTransportToken
        }
      ])
    }
    template: {
      containers: [
        {
          name: 'gateway'
          image: image
          env: concat([
            {
              name: 'STUDIO_GATEWAY_CLUSTER_ID'
              value: clusterId
            }
            {
              name: 'STUDIO_GATEWAY_OPERATOR_TOKEN'
              secretRef: 'operator-token'
            }
            {
              name: 'STUDIO_GATEWAY_PEERS'
              secretRef: 'peer-credentials'
            }
          ], empty(clusterTransportToken) ? [] : [
            {
              name: 'STUDIO_CLUSTER_TOKEN'
              secretRef: 'cluster-transport-token'
            }
          ])
          resources: {
            cpu: replicaSize == 'small' ? json('0.25') : json('0.5')
            memory: replicaSize == 'small' ? '0.5Gi' : '1Gi'
          }
          probes: [
            {
              type: 'Readiness'
              httpGet: {
                path: '/gateway/health'
                port: 8080
              }
              periodSeconds: 5
            }
            {
              type: 'Liveness'
              httpGet: {
                path: '/gateway/health'
                port: 8080
              }
              periodSeconds: 10
            }
          ]
        }
      ]
      scale: {
        minReplicas: 1
        maxReplicas: 1
      }
    }
  }
}

output gatewayUrl string = 'https://${gateway.properties.configuration.ingress.fqdn}'
