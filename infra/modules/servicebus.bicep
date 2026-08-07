// Azure Service Bus: durable, retryable, cross-instance queued execution for MCP tool calls (see
// src/McpTasksApp.Server/Tasks/ServiceBusTaskDispatcher.cs + ServiceBusTaskWorker.cs). This is the
// component that makes tool dispatch survive an App Service instance recycle or scale-out event -
// the stock MCP SDK's WithTasks() only offers in-process Task.Run dispatch, which does not.
//
// Standard tier is required (not the cheaper Basic tier) because this sample relies on
// requiresDuplicateDetection for broker-level idempotent duplicate delivery protection.
@description('Azure region for the resource.')
param location string

@description('Base name used to derive resource names.')
param resourceToken string

@description('Tags to apply to the resource.')
param tags object

@description('Name of the durable task work queue.')
param queueName string = 'mcp-task-work'

@description('Principal ID of the App Service managed identity to grant send/receive access to.')
param principalId string

resource serviceBusNamespace 'Microsoft.ServiceBus/namespaces@2024-01-01' = {
  name: 'sb-${resourceToken}'
  location: location
  tags: tags
  // Cost-conscious demo SKU: Standard tier (cheapest tier supporting duplicate detection).
  sku: {
    name: 'Standard'
    tier: 'Standard'
  }
  properties: {
    disableLocalAuth: true // Managed identity / Microsoft Entra ID only - no SAS connection strings.
    minimumTlsVersion: '1.2'
  }
}

resource workQueue 'Microsoft.ServiceBus/namespaces/queues@2024-01-01' = {
  parent: serviceBusNamespace
  name: queueName
  properties: {
    // Matches ServiceBusTaskWorker's MaxAutoLockRenewalDuration (10 min) plus headroom: the lock
    // itself only needs to survive until the SDK's first auto-renewal, but a generous base
    // lockDuration reduces renewal chatter for the ~45-60s demo tool.
    lockDuration: 'PT5M'

    // Broker-level idempotency: rejects a second enqueue with the same MessageId (the durable
    // task's TaskId - see ServiceBusTaskDispatcher.EnqueueAsync) within this window, independent of
    // the worker's own store-level idempotency check (terminal-state guard in
    // AzureTableMcpTaskStore).
    requiresDuplicateDetection: true
    duplicateDetectionHistoryTimeWindow: 'PT10M'

    // Retry/dead-letter behavior: ServiceBusTaskWorker abandons messages on transient failure (Service
    // Bus redelivers, incrementing DeliveryCount) and only marks the durable task itself Failed once
    // maxDeliveryCount is reached; the broker then auto-dead-letters the message as the authoritative
    // backstop.
    maxDeliveryCount: 5
    deadLetteringOnMessageExpiration: true

    // Generous TTL relative to the ~45-60s demo tool and the store's 24h task TTL.
    defaultMessageTimeToLive: 'P1D'
  }
}

// Built-in "Azure Service Bus Data Owner" role: send, receive, and manage entities. A tighter
// least-privilege pairing (Data Sender + Data Receiver) would also work; Data Owner is used here to
// keep the sample's single role assignment simple, since the same identity both dispatches
// (ServiceBusTaskDispatcher) and consumes (ServiceBusTaskWorker) from the same queue.
var serviceBusDataOwnerRoleId = '090c5cfd-751d-490a-894a-3ce6f1109419'

resource serviceBusRoleAssignment 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  name: guid(serviceBusNamespace.id, principalId, serviceBusDataOwnerRoleId)
  scope: serviceBusNamespace
  properties: {
    roleDefinitionId: subscriptionResourceId('Microsoft.Authorization/roleDefinitions', serviceBusDataOwnerRoleId)
    principalId: principalId
    principalType: 'ServicePrincipal'
  }
}

output namespaceHostName string = '${serviceBusNamespace.name}.servicebus.windows.net'
output namespaceName string = serviceBusNamespace.name
output queueName string = workQueue.name
