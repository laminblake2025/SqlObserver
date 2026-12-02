targetScope = 'resourceGroup'

@minLength(2)
@maxLength(16)
@description('Lowercase alphanumeric workload/environment name, beginning with a letter.')
param name string
param location string = resourceGroup().location

param registryName string = 'acr${uniqueString(resourceGroup().id, name)}'
param createRegistry bool = true
param environmentName string = '${name}-env'
param createEnvironment bool = true
@description('Supply a Microsoft.App/environments delegated subnet resource ID, or leave empty to create a dedicated VNet when creating an environment.')
param infrastructureSubnetId string = ''
param vnetCidr string = '10.72.0.0/16'
param subnetCidr string = '10.72.0.0/23'
param internalEnvironment bool = true
param workspaceName string = '${name}-logs'
param createWorkspace bool = true
param vaultName string = 'kv${uniqueString(resourceGroup().id, name)}'
param createVault bool = true
@description('Optional existing Key Vault secret name containing a PEM trust bundle. Set caBundleSecretVersion to the tested secret version.')
param caBundleSecretName string = ''
param caBundleSecretVersion string = ''
param identityName string = '${name}-gateway'
param createIdentity bool = true
param provisionGateway bool = true
param appName string = '${name}-mcp'
@description('Expose at the environment ingress boundary. Internal environments still require private network access.')
param externalIngress bool = false
@description('Optional client IPv4 CIDRs allowed by ACA ingress. Leave empty only when the network boundary provides the intended reachability.')
param allowedIngressCidrs string[] = []
param imageRepository string = 'sqlobserver/mcp-gateway'
@minLength(71)
@maxLength(71)
@description('Registry manifest digest, including the sha256: prefix.')
param imageDigest string
@description('Override the default ACA HTTPS URL for OAuth protected-resource discovery when using a custom hostname.')
param publicEndpoint string = ''
param gatewayClientId string
param tenantId string = tenant().tenantId
param upstreamUrl string
param upstreamScope string
param otlpEndpoint string = ''
@allowed(['0.25', '0.5', '0.75', '1', '1.25', '1.5', '1.75', '2'])
param cpu string = '0.5'
param memory string = '1Gi'
@minValue(1)
param minReplicas int = 1
@minValue(1)
param maxReplicas int = 3

module registryDeployment 'modules/registry.bicep' = if (createRegistry) {
  name: '${name}-registry'
  params: { name: registryName, location: location }
}
module vaultDeployment 'modules/vault.bicep' = if (createVault) {
  name: '${name}-vault'
  params: { name: vaultName, location: location }
}
module monitoring 'modules/monitoring.bicep' = if (createWorkspace) {
  name: '${name}-monitoring'
  params: { name: workspaceName, location: location }
}
module network 'modules/network.bicep' = if (createEnvironment && empty(infrastructureSubnetId)) {
  name: '${name}-network'
  params: { name: '${name}-network', location: location, vnetCidr: vnetCidr, subnetCidr: subnetCidr }
}
module environment 'modules/environment.bicep' = if (createEnvironment) {
  name: '${name}-environment'
  params: {
    name: environmentName
    location: location
    subnetId: empty(infrastructureSubnetId) ? network!.outputs.subnetId : infrastructureSubnetId
    internal: internalEnvironment
    workspaceId: resourceId('Microsoft.OperationalInsights/workspaces', workspaceName)
  }
  dependsOn: [monitoring]
}
module identityDeployment 'modules/identity.bicep' = if (createIdentity) {
  name: '${name}-identity'
  params: { name: identityName, location: location }
}
module access 'modules/access.bicep' = {
  name: '${name}-access'
  params: {
    registryName: registryName
    identityName: identityName
    vaultName: vaultName
    caBundleSecretName: caBundleSecretName
  }
  dependsOn: [registryDeployment, identityDeployment, vaultDeployment]
}
module gateway 'modules/gateway.bicep' = if (provisionGateway) {
  name: '${name}-app'
  params: {
    name: appName
    location: location
    environmentName: environmentName
    identityName: identityName
    registryName: registryName
    imageRepository: imageRepository
    imageDigest: imageDigest
    tenantId: tenantId
    publicEndpoint: publicEndpoint
    gatewayClientId: gatewayClientId
    upstreamUrl: upstreamUrl
    upstreamScope: upstreamScope
    caBundleSecretName: caBundleSecretName
    caBundleSecretVersion: caBundleSecretVersion
    vaultName: vaultName
    otlpEndpoint: otlpEndpoint
    externalIngress: externalIngress
    allowedIngressCidrs: allowedIngressCidrs
    cpu: cpu
    memory: memory
    minReplicas: minReplicas
    maxReplicas: maxReplicas
  }
  dependsOn: [access, environment]
}

output gatewayName string = appName
output gatewayFqdn string = provisionGateway ? gateway!.outputs.fqdn : ''
output identityClientId string = access.outputs.clientId
output identityPrincipalId string = access.outputs.principalId
output registryLoginServer string = access.outputs.registryLoginServer
