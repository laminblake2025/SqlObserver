param name string
param location string
param environmentName string
param identityName string
param registryName string
param imageRepository string
param imageDigest string
param tenantId string
param gatewayClientId string
param publicEndpoint string
param upstreamUrl string
param upstreamScope string
param otlpEndpoint string
param caBundleSecretName string
param caBundleSecretVersion string
param vaultName string
param allowedIngressCidrs string[]
param externalIngress bool
param cpu string
param memory string
param minReplicas int
param maxReplicas int

resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = { name: identityName }
resource registry 'Microsoft.ContainerRegistry/registries@2025-11-01' existing = { name: registryName }
resource vault 'Microsoft.KeyVault/vaults@2023-07-01' existing = { name: vaultName }
resource environment 'Microsoft.App/managedEnvironments@2024-03-01' existing = { name: environmentName }
var canonicalEndpoint = empty(publicEndpoint) ? 'https://${name}.${environment.properties.defaultDomain}/mcp' : publicEndpoint
var tlsSecret = 'upstream-trust'
var customCa = !empty(caBundleSecretName)
resource app 'Microsoft.App/containerApps@2024-03-01' = {
  name: name
  location: location
  identity: { type: 'UserAssigned', userAssignedIdentities: { '${identity.id}': {} } }
  properties: {
    managedEnvironmentId: environment.id
    configuration: {
      activeRevisionsMode: 'Multiple'
      ingress: {
        external: externalIngress
        allowInsecure: false
        ipSecurityRestrictions: [for (cidr, index) in allowedIngressCidrs: {
          name: 'allow-${index}'
          action: 'Allow'
          ipAddressRange: cidr
        }]
        transport: 'http'
        targetPort: 8080
        traffic: [{ latestRevision: true, weight: 100 }]
      }
      registries: [{ server: registry.properties.loginServer, identity: identity.id }]
      secrets: customCa ? [
        { name: tlsSecret, identity: identity.id, keyVaultUrl: '${vault.properties.vaultUri}secrets/${caBundleSecretName}/${caBundleSecretVersion}' }
      ] : []
    }
    template: {
      containers: [
        {
          name: 'mcp-gateway'
          image: '${registry.properties.loginServer}/${imageRepository}@${imageDigest}'
          resources: { cpu: json(cpu), memory: memory }
          env: concat([
            { name: 'ASPNETCORE_HTTP_PORTS', value: '8080' }
            { name: 'Gateway__PublicEndpoint', value: canonicalEndpoint }
            { name: 'Gateway__TlsTerminatedAtIngress', value: 'true' }
            { name: 'Gateway__TenantId', value: tenantId }
            { name: 'Gateway__ClientId', value: gatewayClientId }
            { name: 'Gateway__ManagedIdentityClientId', value: identity.properties.clientId }
            { name: 'Gateway__UpstreamUrl', value: upstreamUrl }
            { name: 'Gateway__UpstreamScope', value: upstreamScope }
          ], customCa ? [
               { name: 'SSL_CERT_FILE', value: '/trust/ca-bundle.pem' }
               { name: 'SSL_CERT_DIR', value: '/etc/ssl/certs' }
             ] : [],
             empty(otlpEndpoint) ? [] : [{ name: 'OTEL_EXPORTER_OTLP_ENDPOINT', value: otlpEndpoint }])
          volumeMounts: customCa ? [{ volumeName: 'trust', mountPath: '/trust' }] : []
          probes: [
            { type: 'Liveness', httpGet: { path: '/health/live', port: 8080 }, initialDelaySeconds: 5, periodSeconds: 15, failureThreshold: 5 }
            { type: 'Readiness', httpGet: { path: '/health/ready', port: 8080 }, periodSeconds: 10, failureThreshold: 3 }
          ]
        }
      ]
      volumes: customCa ? [
        { name: 'trust', storageType: 'Secret', secrets: [{ secretRef: tlsSecret, path: 'ca-bundle.pem' }] }
      ] : []
      scale: { minReplicas: minReplicas, maxReplicas: maxReplicas }
    }
  }
}
output fqdn string = app.properties.configuration.ingress.fqdn
