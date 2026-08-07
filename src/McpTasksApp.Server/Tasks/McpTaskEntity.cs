using Azure;
using Azure.Data.Tables;

namespace McpTasksApp.Server.Tasks;

/// <summary>
/// Azure Table Storage row for a single MCP task (SEP-2663). One row is the single source of truth
/// for a task's lifecycle and is readable by every App Service instance, which is what makes
/// <c>tasks/get</c> polling and <c>tasks/update</c>/<c>tasks/cancel</c> work correctly regardless of
/// which scaled-out instance handles a given HTTP request.
/// </summary>
public sealed class McpTaskEntity : ITableEntity
{
    /// <summary>Fixed partition so a small demo table stays trivially queryable; see README for sharding guidance at scale.</summary>
    public const string PartitionKeyValue = "task";

    public string PartitionKey { get; set; } = PartitionKeyValue;

    /// <summary>The MCP task id.</summary>
    public string RowKey { get; set; } = string.Empty;

    public DateTimeOffset? Timestamp { get; set; }

    public ETag ETag { get; set; }

    /// <summary>One of working / input_required / completed / failed / cancelled.</summary>
    public string Status { get; set; } = "working";

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset LastUpdatedAt { get; set; }

    /// <summary>Time-to-live in milliseconds from <see cref="CreatedAt"/>, or null for unlimited.</summary>
    public long? TimeToLiveMs { get; set; }

    public long? PollIntervalMs { get; set; }

    public string? StatusMessage { get; set; }

    /// <summary>Serialized <see cref="System.Text.Json.JsonElement"/> tool result, present when Completed.</summary>
    public string? ResultJson { get; set; }

    /// <summary>Serialized JSON-RPC error detail, present when Failed.</summary>
    public string? ErrorJson { get; set; }

    /// <summary>Serialized <c>IDictionary&lt;string, InputRequest&gt;</c>, present while pending approval/input.</summary>
    public string? InputRequestsJson { get; set; }

    /// <summary>
    /// Serialized <c>IDictionary&lt;string, InputResponse&gt;</c> of responses already resolved via
    /// <c>tasks/update</c>. The stock <see cref="ModelContextProtocol.Extensions.Tasks.IMcpTaskStore"/> contract only
    /// raises an in-memory event with the response payload, which is invisible to a worker polling from a
    /// different process/instance than the one that received the <c>tasks/update</c> call. We persist the
    /// resolved payload here so any instance's background worker can retrieve the actual decision. See
    /// README "Known SDK gap: cross-instance input-required resolution" for details.
    /// </summary>
    public string? InputResponsesJson { get; set; }

    /// <summary>Name of the tool this task is executing, so the durable worker can dispatch without a live MCP request.</summary>
    public string? ToolName { get; set; }

    /// <summary>Serialized tool call arguments, captured at task-creation time.</summary>
    public string? ArgumentsJson { get; set; }
}
