param name string
param location string
resource registry 'Microsoft.ContainerRegistry/registries@2025-11-01' = {
  name: name
  location: location
  sku: { name: 'Standard' }
  properties: { roleAssignmentMode: 'LegacyRegistryPermissions', adminUserEnabled: false, anonymousPullEnabled: false, policies: { azureADAuthenticationAsArmPolicy: { status: 'enabled' } } }
}
