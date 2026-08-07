// Applies the full application-settings collection to the App Service after the storage, Service
// Bus, and monitoring modules have been provisioned. Split out from appService.bicep to avoid a
// circular dependency: those modules need the App Service's managed-identity principalId for their
// RBAC role assignments, while the App Service's settings need those modules' output values
// (table endpoint, Service Bus namespace host name, Application Insights connection string).
@description('Name of the existing App Service (Microsoft.Web/sites) to configure.')
param appServiceName string

@description('Full application-settings collection to apply (replaces any existing appsettings).')
param appSettings object

resource appService 'Microsoft.Web/sites@2023-12-01' existing = {
  name: appServiceName
}

resource appSettingsConfig 'Microsoft.Web/sites/config@2023-12-01' = {
  parent: appService
  name: 'appsettings'
  properties: appSettings
}
