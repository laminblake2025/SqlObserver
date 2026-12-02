param name string
param location string
param vnetCidr string
param subnetCidr string
resource vnet 'Microsoft.Network/virtualNetworks@2024-05-01' = {
  name: name
  location: location
  properties: {
    addressSpace: { addressPrefixes: [vnetCidr] }
  }
}
resource subnet 'Microsoft.Network/virtualNetworks/subnets@2024-05-01' = {
  parent: vnet
  name: 'container-apps'
  properties: {
    addressPrefix: subnetCidr
    delegations: [
      { name: 'container-apps', properties: { serviceName: 'Microsoft.App/environments' } }
    ]
  }
}
output subnetId string = subnet.id
