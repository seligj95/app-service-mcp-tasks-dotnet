// Durable MCP Tasks on Azure App Service - root deployment template (subscription scope).
//
// Provisions:
//   - Resource group
//   - App Service Plan (Linux, Basic B1) + App Service (system-assigned managed identity)
//   - Storage account (Table Storage, shared-key access disabled) - shared, durable task state
//   - Service Bus namespace + queue (managed identity only, duplicate detection, dead-lettering) -
//     durable, retryable, cross-instance queued task dispatch
//   - Log Analytics workspace + Application Insights (workspace-based)
//   - RBAC role assignments granting the App Service's managed identity least-privilege data-plane
//     access to the storage table and Service Bus queue (no connection strings/keys)
targetScope = 'subscription'

@minLength(1)
@maxLength(64)
@description('Name of the azd environment. Used to derive a short, unique resource-name token.')
param environmentName string

@minLength(1)
@description('Azure region for all resources.')
param location string

@description('Name of the resource group. Defaults to rg-<environmentName>.')
param resourceGroupName string = 'rg-${environmentName}'

var tags = {
  'azd-env-name': environmentName
}

// Short, deterministic, unique suffix for globally-unique resource names (storage account, Service
// Bus namespace, etc.), following the standard azd Bicep convention.
var resourceToken = toLower(uniqueString(subscription().id, environmentName, location))

resource resourceGroup 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: tags
}

module monitoring 'modules/monitoring.bicep' = {
  name: 'monitoring'
  scope: resourceGroup
  params: {
    location: location
    resourceToken: resourceToken
    tags: tags
  }
}

module appService 'modules/appService.bicep' = {
  name: 'appService'
  scope: resourceGroup
  params: {
    location: location
    resourceToken: resourceToken
    tags: tags
    azdServiceName: 'server'
    appSettings: {
      ASPNETCORE_ENVIRONMENT: 'Production'
      WEBSITE_HTTPLOGGING_RETENTION_DAYS: '3'
    }
  }
}

module storage 'modules/storage.bicep' = {
  name: 'storage'
  scope: resourceGroup
  params: {
    location: location
    resourceToken: resourceToken
    tags: tags
    principalId: appService.outputs.principalId
  }
}

module serviceBus 'modules/servicebus.bicep' = {
  name: 'serviceBus'
  scope: resourceGroup
  params: {
    location: location
    resourceToken: resourceToken
    tags: tags
    principalId: appService.outputs.principalId
  }
}

module appServiceSettings 'modules/appServiceSettings.bicep' = {
  name: 'appServiceSettings'
  scope: resourceGroup
  params: {
    appServiceName: appService.outputs.name
    appSettings: {
      ASPNETCORE_ENVIRONMENT: 'Production'
      WEBSITE_HTTPLOGGING_RETENTION_DAYS: '3'
      APPLICATIONINSIGHTS_CONNECTION_STRING: monitoring.outputs.connectionString
      DurableTasks__StorageTableEndpoint: storage.outputs.tableEndpoint
      DurableTasks__TableName: 'McpTasks'
      DurableTasks__ServiceBusNamespace: serviceBus.outputs.namespaceHostName
      DurableTasks__QueueName: serviceBus.outputs.queueName
    }
  }
}

output RESOURCE_GROUP_NAME string = resourceGroup.name
output APP_SERVICE_NAME string = appService.outputs.name
output APP_SERVICE_HOSTNAME string = appService.outputs.defaultHostName
output STORAGE_ACCOUNT_NAME string = storage.outputs.storageAccountName
output SERVICE_BUS_NAMESPACE string = serviceBus.outputs.namespaceName
