// Azure Table Storage: the shared, durable task-state store every scaled-out App Service instance
// reads/writes (see src/McpTasksApp.Server/Tasks/AzureTableMcpTaskStore.cs). Shared-key access is
// disabled; the App Service's managed identity is granted RBAC access instead (see role assignment
// below), following the "managed identity + RBAC over connection strings/keys" Azure best practice.
@description('Azure region for the resource.')
param location string

@description('Base name used to derive resource names.')
param resourceToken string

@description('Tags to apply to the resource.')
param tags object

@description('Name of the table used for durable MCP task state.')
param tableName string = 'McpTasks'

@description('Principal ID of the App Service managed identity to grant table data access to.')
param principalId string

resource storageAccount 'Microsoft.Storage/storageAccounts@2023-05-01' = {
  name: 'st${resourceToken}'
  location: location
  tags: tags
  // Cost-conscious demo SKU: locally redundant, standard tier.
  sku: {
    name: 'Standard_LRS'
  }
  kind: 'StorageV2'
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    // Disables account-key access entirely; only Microsoft Entra ID (RBAC) authorization is permitted,
    // matching the sample's DefaultAzureCredential-based access path in Azure.
    allowSharedKeyAccess: false
    publicNetworkAccess: 'Enabled'
    networkAcls: {
      defaultAction: 'Allow'
    }
  }
}

resource tableService 'Microsoft.Storage/storageAccounts/tableServices@2023-05-01' = {
  parent: storageAccount
  name: 'default'
}

resource table 'Microsoft.Storage/storageAccounts/tableServices/tables@2023-05-01' = {
  parent: tableService
  name: tableName
}

// Built-in "Storage Table Data Contributor" role: read/write/delete table entities, but no
// management-plane (account key, network rule) access.
var storageTableDataContributorRoleId = '0a9a7e1f-b9d0-4cc4-a60d-0319b160aaa3'

resource tableDataRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(storageAccount.id, principalId, storageTableDataContributorRoleId)
  scope: storageAccount
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', storageTableDataContributorRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

output tableEndpoint string = storageAccount.properties.primaryEndpoints.table
output storageAccountName string = storageAccount.name
