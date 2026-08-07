using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasksApp.Server.Tasks;

/// <summary>
/// Registers the durable-dispatch <c>CallToolWithAlternateFilters</c> entry that intercepts calls to
/// registered <see cref="IDurableTool"/> tools from task-capable clients, and durably hands them off to
/// <see cref="ServiceBusTaskDispatcher"/> instead of letting the stock <c>WithTasks()</c> in-process
/// <c>Task.Run</c> dispatch run them (see README "Why not the stock WithTasks() dispatch" for the
/// durability rationale). This filter must be registered *before* calling <c>.WithTasks(...)</c> so it
/// runs outermost in the filter chain and can short-circuit before the built-in Tasks filter ever sees
/// the call: <c>WithTasks()</c> still supplies capability advertisement and the <c>tasks/get</c>,
/// <c>tasks/update</c>, and <c>tasks/cancel</c> handlers, which this sample relies on unmodified.
/// </summary>
public static class DurableTaskCallToolFilterExtensions
{
    public static IMcpServerBuilder WithDurableTaskDispatch(this IMcpServerBuilder builder)
    {
        builder.Services.Configure<McpServerOptions>(options =>
        {
            options.Filters.Request.CallToolWithAlternateFilters.Insert(0, DispatchOrFallThroughAsync);
        });

        return builder;
    }

    private static async ValueTask<ResultOrAlternate<CallToolResult>> DispatchOrFallThroughAsync(
        RequestContext<CallToolRequestParams> context,
        McpRequestHandler<CallToolRequestParams, ResultOrAlternate<CallToolResult>> next,
        CancellationToken cancellationToken)
    {
        var services = context.Services
            ?? throw new InvalidOperationException("Request services are required for durable task dispatch.");
        var toolName = context.Params?.Name;

        var durableTool = toolName is not null
            ? services.GetServices<IDurableTool>().FirstOrDefault(t => string.Equals(t.Name, toolName, StringComparison.Ordinal))
            : null;

        var protocolVersion = context.JsonRpcRequest.Context?.ProtocolVersion;
        var clientDeclaresTasks = HasTaskExtensionOptIn(context.JsonRpcRequest);

        if (durableTool is null || !clientDeclaresTasks || !TaskProtocolGate.SupportsTasksExtension(protocolVersion))
        {
            // Not a durable tool, or the client didn't opt into the Tasks extension (or is on an older
            // protocol version that doesn't support it): fall through to normal synchronous execution.
            // This is the "synchronous fallback" path called out in the sample's requirements.
            return await next(context, cancellationToken).ConfigureAwait(false);
        }

        var store = services.GetRequiredService<AzureTableMcpTaskStore>();
        var dispatcher = services.GetRequiredService<ServiceBusTaskDispatcher>();
        var logger = services.GetRequiredService<ILogger<DurableTaskCallToolFilterMarker>>();

        var argumentsJson = JsonSerializer.Serialize(context.Params?.Arguments);
        var taskInfo = await store.CreateTaskAsync(toolName, argumentsJson, cancellationToken).ConfigureAwait(false);

        try
        {
            var argumentsElement = JsonDocument.Parse(argumentsJson).RootElement;
            await dispatcher.EnqueueAsync(taskInfo.TaskId, toolName!, argumentsElement, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Failed to enqueue durable work item for task {TaskId}; marking failed", taskInfo.TaskId);
            await store.SetFailedAsync(
                taskInfo.TaskId,
                JsonSerializer.SerializeToElement(new { code = -32603, message = "Failed to enqueue durable task for execution." }),
                CancellationToken.None).ConfigureAwait(false);
            throw;
        }

        logger.LogInformation("Dispatched tool '{Tool}' as durable task {TaskId}", toolName, taskInfo.TaskId);

        return ResultOrAlternate<CallToolResult>.FromAlternate(
            new CreateTaskResult
            {
                TaskId = taskInfo.TaskId,
                Status = taskInfo.Status,
                CreatedAt = taskInfo.CreatedAt,
                LastUpdatedAt = taskInfo.LastUpdatedAt,
                TimeToLive = taskInfo.TimeToLive,
                PollIntervalMs = taskInfo.PollIntervalMs,
            },
            McpTasksJsonContext.Default.CreateTaskResult);
    }

    /// <summary>
    /// Mirrors the SDK's own internal <c>HasTaskExtensionOptIn</c> check (see
    /// <c>McpTasksBuilderExtensions</c>): prefer the negotiated <c>ClientCapabilities</c> from the
    /// initialize handshake, falling back to the per-request <c>_meta.io.modelcontextprotocol/clientCapabilities</c>
    /// override some clients use to opt in per-call without renegotiating.
    /// </summary>
    private static bool HasTaskExtensionOptIn(JsonRpcRequest request)
    {
        var declaredAtHandshake = request.Context?.ClientCapabilities?.Extensions?.ContainsKey(TasksProtocol.ExtensionId);
        if (declaredAtHandshake == true)
        {
            return true;
        }

        if (request.Params?["_meta"]?["io.modelcontextprotocol/clientCapabilities"]?["extensions"] is JsonObject extensions)
        {
            return extensions.ContainsKey(TasksProtocol.ExtensionId);
        }

        return false;
    }

    // Purely a stable type token for the generic ILogger<T> category name; carries no behavior.
    private sealed class DurableTaskCallToolFilterMarker;
}
