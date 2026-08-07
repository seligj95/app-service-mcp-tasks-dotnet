// App Service (Linux): hosts the MCP HTTP endpoint itself. This is the "always-on web app/API"
// half of the durability story - App Service instances are stateless with respect to task
// execution; all task state lives in Azure Table Storage and all queued work lives in Service Bus,
// so any instance (after a scale-out, recycle, or deployment swap) can serve tasks/get, tasks/update,
// and tasks/cancel for a task that a *different* instance originally dispatched.
@description('Azure region for the resources.')
param location string

@description('Base name used to derive resource names.')
param resourceToken string

@description('Tags to apply to all resources.')
param tags object

@description('azd service name tag, used by azd to map this App Service to the McpTasksApp.Server project.')
param azdServiceName string

@description('Baseline application settings to apply at creation time. The full settings collection (including values that depend on the storage/Service Bus/monitoring modules) is applied afterwards by the appServiceSettings module, to avoid a circular module dependency on this app\'s managed-identity principalId.')
param appSettings object = {}

resource appServicePlan 'Microsoft.Web/serverfarms@2023-12-01' = {
  name: 'asp-${resourceToken}'
  location: location
  tags: tags
  kind: 'linux'
  // Cost-conscious demo SKU: Basic B1. Bump to a Standard/Premium v3 tier for production workloads
  // that need autoscale, slots, or higher throughput.
  sku: {
    name: 'B1'
    tier: 'Basic'
  }
  properties: {
    reserved: true
  }
}

resource appService 'Microsoft.Web/sites@2023-12-01' = {
  name: 'app-${resourceToken}'
  location: location
  tags: union(tags, { 'azd-service-name': azdServiceName })
  kind: 'app,linux'
  identity: {
    type: 'SystemAssigned'
  }
  properties: {
    serverFarmId: appServicePlan.id
    httpsOnly: true
    // Required so scaled-out instances are interchangeable: no session gets "stuck" to the
    // instance that happened to accept the initial MCP connection or task dispatch. Cross-instance
    // task/get/update/cancel correctness depends on this being false.
    clientAffinityEnabled: false
    siteConfig: {
      linuxFxVersion: 'DOTNETCORE|9.0'
      alwaysOn: true
      ftpsState: 'Disabled'
      minTlsVersion: '1.2'
      http20Enabled: true
      appSettings: [for item in items(appSettings): {
        name: item.key
        value: item.value
      }]
    }
  }
}

output name string = appService.name
output principalId string = appService.identity.principalId
output defaultHostName string = appService.properties.defaultHostName
