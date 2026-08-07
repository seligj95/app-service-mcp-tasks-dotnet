namespace McpTasksApp.Server.Tasks;

/// <summary>Configuration for durable task dispatch via Azure Service Bus.</summary>
public sealed class DurableTaskOptions
{
    public const string SectionName = "DurableTasks";

    /// <summary>Fully-qualified Service Bus namespace, e.g. <c>my-namespace.servicebus.windows.net</c>.</summary>
    public string? ServiceBusNamespace { get; set; }

    /// <summary>Name of the work queue. Configure duplicate detection + a dead-letter policy on this queue in Bicep.</summary>
    public string QueueName { get; set; } = "mcp-task-work";

    /// <summary>Azure Table Storage name backing <see cref="AzureTableMcpTaskStore"/>.</summary>
    public string TableName { get; set; } = "McpTasks";

    /// <summary>Azure Storage account endpoint (table), e.g. <c>https://mystorage.table.core.windows.net</c>.</summary>
    public string? StorageTableEndpoint { get; set; }

    /// <summary>Maximum number of messages the worker processes concurrently per instance.</summary>
    public int MaxConcurrentCalls { get; set; } = 4;

    /// <summary>How long the Service Bus SDK keeps auto-renewing the message lock while a handler runs.</summary>
    public TimeSpan MaxAutoLockRenewalDuration { get; set; } = TimeSpan.FromMinutes(10);
}
