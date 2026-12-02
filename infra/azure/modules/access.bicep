param identityName string
param registryName string
param vaultName string
param caBundleSecretName string
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = { name: identityName }
resource registry 'Microsoft.ContainerRegistry/registries@2025-11-01' existing = { name: registryName }
resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = { name: vaultName }
resource caSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' existing = {
  parent: vault
  name: caBundleSecretName
}
var pullRole = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '7f951dda-4ed3-4680-a7ca-43fe172d538d')
resource pull 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(registry.id, identity.id, pullRole)
  scope: registry
  properties: { principalId: identity.properties.principalId, principalType: 'ServicePrincipal', roleDefinitionId: pullRole }
}
var readSecretRole = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')
resource readCA 'Microsoft.Authorization/roleAssignments@2022-04-01' = if (!empty(caBundleSecretName)) {
  name: guid(caSecret.id, identity.id, readSecretRole)
  scope: caSecret
  properties: { principalId: identity.properties.principalId, principalType: 'ServicePrincipal', roleDefinitionId: readSecretRole }
}
output clientId string = identity.properties.clientId
output principalId string = identity.properties.principalId
output registryLoginServer string = registry.properties.loginServer
