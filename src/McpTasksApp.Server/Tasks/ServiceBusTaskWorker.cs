using System.Text.Json;
using Azure.Messaging.ServiceBus;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Tasks;

namespace McpTasksApp.Server.Tasks;

/// <summary>
/// Background service that durably executes MCP tool calls dispatched via Service Bus. This is what
/// actually replaces the stock <c>WithTasks()</c> in-process <c>Task.Run</c> dispatch: this handler can
/// run on any scaled App Service instance (whichever one's <see cref="ServiceBusProcessor"/> receives the
/// message), and the message survives the process that enqueued it going away.
/// </summary>
public sealed class ServiceBusTaskWorker : BackgroundService
{
    private readonly ServiceBusClient _client;
    private readonly DurableTaskOptions _options;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly AzureTableMcpTaskStore _store;
    private readonly IReadOnlyDictionary<string, IDurableTool> _tools;
    private readonly ILogger<ServiceBusTaskWorker> _logger;
    private ServiceBusProcessor? _processor;

    public ServiceBusTaskWorker(
        ServiceBusClient client,
        IOptions<DurableTaskOptions> options,
        IServiceScopeFactory scopeFactory,
        AzureTableMcpTaskStore store,
        IEnumerable<IDurableTool> tools,
        ILogger<ServiceBusTaskWorker> logger)
    {
        _client = client;
        _options = options.Value;
        _scopeFactory = scopeFactory;
        _store = store;
        _tools = tools.ToDictionary(t => t.Name, StringComparer.Ordinal);
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _processor = _client.CreateProcessor(_options.QueueName, new ServiceBusProcessorOptions
        {
            MaxConcurrentCalls = _options.MaxConcurrentCalls,
            AutoCompleteMessages = false,
            MaxAutoLockRenewalDuration = _options.MaxAutoLockRenewalDuration,
        });

        _processor.ProcessMessageAsync += ProcessMessageAsync;
        _processor.ProcessErrorAsync += ProcessErrorAsync;

        await _processor.StartProcessingAsync(stoppingToken).ConfigureAwait(false);
        _logger.LogInformation(
            "ServiceBusTaskWorker started on queue '{Queue}' (max concurrent calls: {MaxConcurrentCalls})",
            _options.QueueName, _options.MaxConcurrentCalls);

        try
        {
            await Task.Delay(Timeout.Infinite, stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected on shutdown.
        }
        finally
        {
            await _processor.StopProcessingAsync(CancellationToken.None).ConfigureAwait(false);
        }
    }

    private async Task ProcessMessageAsync(ProcessMessageEventArgs args)
    {
        TaskWorkItem? workItem;
        try
        {
            workItem = JsonSerializer.Deserialize<TaskWorkItem>(args.Message.Body);
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Poison message {MessageId}: failed to deserialize work item; dead-lettering", args.Message.MessageId);
            await args.DeadLetterMessageAsync(args.Message, "DeserializationFailed", ex.Message, args.CancellationToken).ConfigureAwait(false);
            return;
        }

        if (workItem is null)
        {
            await args.DeadLetterMessageAsync(args.Message, "EmptyWorkItem", cancellationToken: args.CancellationToken).ConfigureAwait(false);
            return;
        }

        using var logScope = _logger.BeginScope(new Dictionary<string, object> { ["TaskId"] = workItem.TaskId, ["Tool"] = workItem.ToolName });

        // Idempotency: duplicate delivery (at-least-once) or a redelivered message after a prior
        // successful-but-uncompleted run must not redo work or clobber a terminal result.
        var existing = await _store.GetTaskAsync(workItem.TaskId, args.CancellationToken).ConfigureAwait(false);
        if (existing is null)
        {
            _logger.LogWarning("Task {TaskId} not found (expired or never created); dropping message", workItem.TaskId);
            await args.CompleteMessageAsync(args.Message, args.CancellationToken).ConfigureAwait(false);
            return;
        }

        if (existing.Status is McpTaskStatus.Completed or McpTaskStatus.Failed or McpTaskStatus.Cancelled)
        {
            _logger.LogInformation("Task {TaskId} already in terminal state {Status}; treating delivery as a duplicate", workItem.TaskId, existing.Status);
            await args.CompleteMessageAsync(args.Message, args.CancellationToken).ConfigureAwait(false);
            return;
        }

        if (!_tools.TryGetValue(workItem.ToolName, out var tool))
        {
            _logger.LogError("No durable tool registered for '{ToolName}'; failing task {TaskId}", workItem.ToolName, workItem.TaskId);
            await _store.SetFailedAsync(workItem.TaskId, ToErrorElement(-32601, $"Unknown durable tool '{workItem.ToolName}'."), args.CancellationToken).ConfigureAwait(false);
            await args.CompleteMessageAsync(args.Message, args.CancellationToken).ConfigureAwait(false);
            return;
        }

        await using var scope = _scopeFactory.CreateAsyncScope();
        var context = new DurableToolExecutionContext
        {
            Arguments = JsonDocument.Parse(workItem.ArgumentsJson).RootElement,
            CancellationToken = args.CancellationToken,
            Logger = _logger,
            Store = _store,
            TaskId = workItem.TaskId,
        };

        try
        {
            var result = await tool.ExecuteAsync(context).ConfigureAwait(false);
            await _store.SetCompletedAsync(workItem.TaskId, result, args.CancellationToken).ConfigureAwait(false);
            await args.CompleteMessageAsync(args.Message, args.CancellationToken).ConfigureAwait(false);
            _logger.LogInformation("Task {TaskId} completed successfully", workItem.TaskId);
        }
        catch (OperationCanceledException)
        {
            // A durable tool observes cancellation cooperatively by polling the store (see
            // DurableToolExecutionContext.IsCancelledAsync) and throws OperationCanceledException on its
            // own initiative - this does NOT cancel args.CancellationToken. That token is only ever
            // cancelled by the Service Bus SDK itself, on host shutdown or message-lock loss. The two
            // causes must be told apart: a client-requested cancellation (already durably reflected as
            // McpTaskStatus.Cancelled in the store) is an expected, successful outcome and must complete
            // the queue message cleanly with no failure logging, abandon, or dead-lettering - none of
            // which would move the task record further anyway (SetFailedAsync/SetCancelledAsync are both
            // guarded against overwriting an already-terminal task).
            var current = await _store.GetTaskAsync(workItem.TaskId, CancellationToken.None).ConfigureAwait(false);
            switch (ClassifyOperationCanceled(current?.Status, args.CancellationToken.IsCancellationRequested))
            {
                case CancellationCause.ClientRequested:
                    _logger.LogInformation("Task {TaskId} cancelled by client request", workItem.TaskId);
                    await args.CompleteMessageAsync(args.Message, CancellationToken.None).ConfigureAwait(false);
                    break;

                case CancellationCause.HostShutdownOrLockLoss:
                    _logger.LogWarning("Task {TaskId} execution interrupted by host shutdown or message-lock loss; abandoning for retry", workItem.TaskId);
                    await args.AbandonMessageAsync(args.Message, cancellationToken: CancellationToken.None).ConfigureAwait(false);
                    break;

                case CancellationCause.Unexpected:
                default:
                    // Neither a recognized client cancellation nor a token cancellation we can attribute
                    // to shutdown/lock loss. Treat this the same as any other unexpected failure so it
                    // still respects the queue's retry/dead-letter policy instead of looping forever.
                    _logger.LogError(
                        "Task {TaskId} threw OperationCanceledException with no recognized cause (delivery count {DeliveryCount})",
                        workItem.TaskId, args.Message.DeliveryCount);
                    await HandleUnexpectedFailureAsync(args, workItem.TaskId, -32603, "Operation was cancelled for an unrecognized reason.").ConfigureAwait(false);
                    break;
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Task {TaskId} failed during durable execution (delivery count {DeliveryCount})", workItem.TaskId, args.Message.DeliveryCount);

            // Let Service Bus's own retry policy govern redelivery: abandon so the broker redelivers up
            // to the queue's configured maxDeliveryCount, after which it auto-dead-letters the message.
            // Only mark the task itself Failed once we know no further retries will occur.
            await HandleUnexpectedFailureAsync(args, workItem.TaskId, -32603, ex.Message).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Distinguishes why a durable tool invocation observed an <see cref="OperationCanceledException"/>.
    /// Extracted as a pure function so the classification logic - the exact source of the "client
    /// cancellation misclassified as a failure" bug - can be unit tested without a live Service Bus
    /// broker or receiver (see <c>ServiceBusTaskWorkerCancellationTests</c>).
    /// </summary>
    internal static CancellationCause ClassifyOperationCanceled(McpTaskStatus? currentTaskStatus, bool tokenCancellationRequested)
    {
        // Check the durable task's own recorded state first: if tasks/cancel already transitioned it to
        // Cancelled, this is a clean, expected client-requested cancellation regardless of whether
        // args.CancellationToken also happens to be cancelled (e.g. a client cancel racing shutdown).
        if (currentTaskStatus == McpTaskStatus.Cancelled)
        {
            return CancellationCause.ClientRequested;
        }

        if (tokenCancellationRequested)
        {
            return CancellationCause.HostShutdownOrLockLoss;
        }

        return CancellationCause.Unexpected;
    }

    internal enum CancellationCause
    {
        ClientRequested,
        HostShutdownOrLockLoss,
        Unexpected,
    }

    private async Task HandleUnexpectedFailureAsync(ProcessMessageEventArgs args, string taskId, int errorCode, string errorMessage)
    {
        if (args.Message.DeliveryCount >= GetMaxDeliveryCountHint(args))
        {
            await _store.SetFailedAsync(taskId, ToErrorElement(errorCode, errorMessage), CancellationToken.None).ConfigureAwait(false);
            await args.DeadLetterMessageAsync(args.Message, "MaxDeliveryCountExceeded", errorMessage, CancellationToken.None).ConfigureAwait(false);
        }
        else
        {
            await args.AbandonMessageAsync(args.Message, cancellationToken: CancellationToken.None).ConfigureAwait(false);
        }
    }

    // ServiceBusReceivedMessage does not expose the queue's configured MaxDeliveryCount, so we use a
    // conservative local hint; the queue-level policy (see infra/modules/servicebus.bicep) still governs
    // the broker's own dead-lettering as the authoritative backstop even if this hint under-counts.
    private static int GetMaxDeliveryCountHint(ProcessMessageEventArgs _) => 5;

    private static JsonElement ToErrorElement(int code, string message)
        => JsonSerializer.SerializeToElement(new { code, message });

    private Task ProcessErrorAsync(ProcessErrorEventArgs args)
    {
        _logger.LogError(args.Exception, "Service Bus processor error in {ErrorSource}", args.ErrorSource);
        return Task.CompletedTask;
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        if (_processor is not null)
        {
            await _processor.StopProcessingAsync(cancellationToken).ConfigureAwait(false);
            await _processor.DisposeAsync().ConfigureAwait(false);
        }

        await base.StopAsync(cancellationToken).ConfigureAwait(false);
    }
}
