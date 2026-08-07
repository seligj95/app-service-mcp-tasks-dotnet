using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace McpTasksApp.Server.Tasks;

/// <summary>Wire payload for a durable tool execution work item.</summary>
public sealed record TaskWorkItem(string TaskId, string ToolName, string ArgumentsJson);

/// <summary>
/// Publishes durable task work items to Azure Service Bus. This is the piece that makes tool execution
/// dispatch survive App Service instance recycles and scale-out: the message is durably persisted by the
/// Service Bus broker (not this process's memory), and any instance's <see cref="ServiceBusTaskWorker"/>
/// can pick it up.
/// </summary>
public sealed class ServiceBusTaskDispatcher
{
    private readonly ServiceBusSender _sender;
    private readonly ILogger<ServiceBusTaskDispatcher> _logger;

    public ServiceBusTaskDispatcher(ServiceBusClient client, IOptions<DurableTaskOptions> options, ILogger<ServiceBusTaskDispatcher> logger)
    {
        _sender = client.CreateSender(options.Value.QueueName);
        _logger = logger;
    }

    public async Task EnqueueAsync(string taskId, string toolName, JsonElement arguments, CancellationToken cancellationToken)
    {
        var workItem = new TaskWorkItem(taskId, toolName, arguments.GetRawText());
        var message = new ServiceBusMessage(JsonSerializer.SerializeToUtf8Bytes(workItem))
        {
            // MessageId + duplicate detection (configured on the queue) makes re-enqueue attempts for the
            // same taskId idempotent at the broker level, independent of the store-level idempotency check
            // the worker also performs.
            MessageId = taskId,
            CorrelationId = taskId,
            ContentType = "application/json",
        };

        await _sender.SendMessageAsync(message, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Enqueued durable work item for task {TaskId} (tool {ToolName})", taskId, toolName);
    }
}
