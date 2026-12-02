using './main.bicep'

param name = 'sqlobsprod'
param location = readEnvironmentVariable('AZURE_LOCATION')
param imageDigest = readEnvironmentVariable('MCP_IMAGE_DIGEST')
param gatewayClientId = readEnvironmentVariable('GATEWAY_CLIENT_ID')
param upstreamUrl = readEnvironmentVariable('SQLOBSERVER_MCP_URL')
param upstreamScope = readEnvironmentVariable('SQLOBSERVER_MCP_SCOPE')
// External to the app environment, reachable through the internal VNet load balancer.
param internalEnvironment = true
param externalIngress = true
