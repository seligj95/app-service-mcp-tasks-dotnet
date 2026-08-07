using System.Text.Json;
using Azure;
using Azure.Data.Tables;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace McpTasksApp.Server.Tasks;

/// <summary>
/// Durable <see cref="IMcpTaskStore"/> backed by Azure Table Storage.
/// </summary>
/// <remarks>
/// <para>
/// This is the piece of the sample that satisfies the SDK's own durability contract on
/// <see cref="IMcpTaskStore.CreateTaskAsync"/>: "the same <c>IMcpTaskStore</c> instance MUST be shared
/// across requests ... or backed by external storage that every server instance can reach." Azure Table
/// Storage gives every scaled-out App Service instance (and every process restart) a single, strongly
/// consistent view of task state, so <c>tasks/get</c> polling works no matter which instance a client's
/// poll request lands on.
/// </para>
/// <para>
/// It also exposes two members beyond the <see cref="IMcpTaskStore"/> contract that the durable worker
/// (<see cref="ServiceBusTaskWorker"/>) relies on: <see cref="UpdateStatusMessageAsync"/> for progress
/// reporting while <c>Working</c>, and durable input-response retrieval via
/// <see cref="TryGetResolvedInputResponseAsync"/>. See the README section "Known SDK gap: cross-instance
/// input-required resolution" for why the latter exists.
/// </para>
/// </remarks>
public sealed class AzureTableMcpTaskStore : IMcpTaskStore
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.General);

    private readonly TableClient _table;
    private readonly ILogger<AzureTableMcpTaskStore> _logger;

    public TimeSpan DefaultTimeToLive { get; set; } = TimeSpan.FromHours(24);

    public long DefaultPollIntervalMs { get; set; } = 2000;

    /// <inheritdoc />
    public event Action<InputResponseReceivedEventArgs>? InputResponseReceived;

    public AzureTableMcpTaskStore(TableServiceClient tableServiceClient, ILogger<AzureTableMcpTaskStore> logger, string tableName = "McpTasks")
    {
        _logger = logger;
        _table = tableServiceClient.GetTableClient(tableName);
        _table.CreateIfNotExists();
    }

    /// <inheritdoc />
    public async Task<McpTaskInfo> CreateTaskAsync(CancellationToken cancellationToken = default)
        => await CreateTaskAsync(toolName: null, argumentsJson: null, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// Creates a task and, when known, records the tool name/arguments needed to dispatch durable
    /// (Service Bus) execution without a live JSON-RPC request context.
    /// </summary>
    public async Task<McpTaskInfo> CreateTaskAsync(string? toolName, string? argumentsJson, CancellationToken cancellationToken = default)
    {
        var now = DateTimeOffset.UtcNow;
        var entity = new McpTaskEntity
        {
            RowKey = Guid.NewGuid().ToString("N"),
            Status = "working",
            CreatedAt = now,
            LastUpdatedAt = now,
            TimeToLiveMs = (long)DefaultTimeToLive.TotalMilliseconds,
            PollIntervalMs = DefaultPollIntervalMs,
            ToolName = toolName,
            ArgumentsJson = argumentsJson,
        };

        // Azure Table Storage point-writes are strongly consistent within the storage account's
        // primary location, so once this call returns, a GetTaskAsync from any instance will see it.
        await _table.AddEntityAsync(entity, cancellationToken).ConfigureAwait(false);
        _logger.LogInformation("Created durable task {TaskId} for tool {ToolName}", entity.RowKey, toolName ?? "(unspecified)");
        return ToInfo(entity);
    }

    /// <inheritdoc />
    public async Task<McpTaskInfo?> GetTaskAsync(string taskId, CancellationToken cancellationToken = default)
    {
        var entity = await TryGetEntityAsync(taskId, cancellationToken).ConfigureAwait(false);
        if (entity is null)
        {
            return null;
        }

        if (IsExpired(entity))
        {
            _logger.LogInformation("Task {TaskId} expired (TTL elapsed); treating as not found", taskId);
            return null;
        }

        return ToInfo(entity);
    }

    /// <inheritdoc />
    public Task SetCompletedAsync(string taskId, JsonElement result, CancellationToken cancellationToken = default)
        => UpdateIfNotTerminalAsync(taskId, entity =>
        {
            entity.Status = "completed";
            entity.ResultJson = result.GetRawText();
        }, cancellationToken);

    /// <inheritdoc />
    public Task SetFailedAsync(string taskId, JsonElement error, CancellationToken cancellationToken = default)
        => UpdateIfNotTerminalAsync(taskId, entity =>
        {
            entity.Status = "failed";
            entity.ErrorJson = error.GetRawText();
        }, cancellationToken);

    /// <inheritdoc />
    public async Task<bool> SetCancelledAsync(string taskId, CancellationToken cancellationToken = default)
    {
        var outcome = await UpdateIfNotTerminalAsync(taskId, entity =>
        {
            entity.Status = "cancelled";
        }, cancellationToken).ConfigureAwait(false);
        return outcome == GuardedUpdateOutcome.Applied;
    }

    /// <summary>
    /// Store-specific extension for durable progress reporting. Not part of <see cref="IMcpTaskStore"/>
    /// because the base interface has no notion of an in-flight status message update; <c>tasks/get</c>
    /// still surfaces it via <see cref="McpTaskInfo.StatusMessage"/> regardless of how it was set.
    /// </summary>
    public async Task UpdateStatusMessageAsync(string taskId, string statusMessage, CancellationToken cancellationToken = default)
    {
        var entity = await TryGetEntityAsync(taskId, cancellationToken).ConfigureAwait(false);
        if (entity is null || IsTerminal(entity.Status))
        {
            return;
        }

        entity.StatusMessage = statusMessage;
        entity.LastUpdatedAt = DateTimeOffset.UtcNow;
        await TryReplaceAsync(entity, cancellationToken).ConfigureAwait(false);
    }

    /// <inheritdoc />
    /// <remarks>
    /// Guarded against resurrecting a terminal task: if the task has already reached
    /// <c>completed</c>/<c>failed</c>/<c>cancelled</c> (e.g. a client called <c>tasks/cancel</c> while the
    /// worker was mid-execution, racing with this approval-gate call), this silently no-ops rather than
    /// unconditionally moving the row back to <c>input_required</c>. The tool's own cooperative
    /// cancellation check (<see cref="DurableToolExecutionContext.IsCancelledAsync"/>) observes the
    /// still-terminal state on its very next poll and stops waiting.
    /// </remarks>
    public async Task SetInputRequestsAsync(string taskId, IDictionary<string, InputRequest> inputRequests, CancellationToken cancellationToken = default)
    {
        var outcome = await UpdateIfNotTerminalAsync(taskId, entity =>
        {
            var existing = DeserializeOrEmpty<InputRequest>(entity.InputRequestsJson);
            foreach (var (key, value) in inputRequests)
            {
                existing[key] = value;
            }

            entity.InputRequestsJson = JsonSerializer.Serialize(existing, JsonOptions);
            entity.Status = "input_required";
        }, cancellationToken).ConfigureAwait(false);

        if (outcome == GuardedUpdateOutcome.NotFound)
        {
            throw new InvalidOperationException($"Unknown task '{taskId}'.");
        }

        // Terminal or ConflictExhausted: the task already reached (or concurrently reached) a terminal
        // state. Do not resurrect it into input_required - see remarks above.
    }

    /// <inheritdoc />
    /// <remarks>
    /// Guarded against resurrecting a terminal task: if the task has already reached
    /// <c>completed</c>/<c>failed</c>/<c>cancelled</c> by the time this <c>tasks/update</c> resolution is
    /// durably applied (e.g. a stale/duplicate <c>tasks/update</c> call, or a race with <c>tasks/cancel</c>
    /// against a different App Service instance), this silently no-ops rather than unconditionally moving
    /// the row back to <c>working</c>/<c>input_required</c>. No <see cref="InputResponseReceived"/> event
    /// is raised in that case either, since nothing should still be waiting on a terminal task.
    /// </remarks>
    public async Task ResolveInputRequestsAsync(string taskId, IDictionary<string, InputResponse> inputResponses, CancellationToken cancellationToken = default)
    {
        var appliedResponses = new List<(string Key, InputResponse Response)>();

        var outcome = await UpdateIfNotTerminalAsync(taskId, entity =>
        {
            // The mutate delegate may run more than once (once per optimistic-concurrency retry
            // attempt), so recompute from this attempt's freshly-fetched entity each time.
            appliedResponses.Clear();

            var pending = DeserializeOrEmpty<InputRequest>(entity.InputRequestsJson);
            var resolved = DeserializeOrEmpty<InputResponse>(entity.InputResponsesJson);

            foreach (var (key, response) in inputResponses)
            {
                if (pending.Remove(key))
                {
                    // Persist the actual response payload so a worker polling from a *different* App
                    // Service instance than the one handling this tasks/update call can retrieve it.
                    // The stock IMcpTaskStore contract only relays this via the in-memory
                    // InputResponseReceived event, which is invisible across instances.
                    resolved[key] = response;
                    appliedResponses.Add((key, response));
                }
            }

            entity.InputRequestsJson = JsonSerializer.Serialize(pending, JsonOptions);
            entity.InputResponsesJson = JsonSerializer.Serialize(resolved, JsonOptions);
            entity.Status = pending.Count == 0 ? "working" : "input_required";
        }, cancellationToken).ConfigureAwait(false);

        if (outcome == GuardedUpdateOutcome.NotFound)
        {
            throw new InvalidOperationException($"Unknown task '{taskId}'.");
        }

        if (outcome != GuardedUpdateOutcome.Applied)
        {
            // Terminal or ConflictExhausted: don't resurrect the task, and don't fire the in-memory
            // event for a response nobody is (or should be) waiting on anymore.
            return;
        }

        foreach (var (key, response) in appliedResponses)
        {
            // Best-effort, same-process notification for callers co-located with the waiter
            // (e.g. a local integration test, or a worker instance that happens to be the one
            // polling). Cross-instance callers must rely on TryGetResolvedInputResponseAsync.
            InputResponseReceived?.Invoke(new InputResponseReceivedEventArgs { TaskId = taskId, RequestId = key, Response = response });
        }
    }

    /// <summary>
    /// Durable, cross-instance lookup for a resolved input response. The durable worker polls this
    /// (rather than relying solely on <see cref="InputResponseReceived"/>) so an approval submitted via
    /// <c>tasks/update</c> against a *different* App Service instance is still observed.
    /// </summary>
    public async Task<InputResponse?> TryGetResolvedInputResponseAsync(string taskId, string requestId, CancellationToken cancellationToken = default)
    {
        var entity = await TryGetEntityAsync(taskId, cancellationToken).ConfigureAwait(false);
        if (entity?.InputResponsesJson is null)
        {
            return null;
        }

        var resolved = DeserializeOrEmpty<InputResponse>(entity.InputResponsesJson);
        return resolved.TryGetValue(requestId, out var response) ? response : null;
    }

    private async Task<McpTaskEntity?> TryGetEntityAsync(string taskId, CancellationToken cancellationToken)
    {
        try
        {
            var response = await _table.GetEntityAsync<McpTaskEntity>(McpTaskEntity.PartitionKeyValue, taskId, cancellationToken: cancellationToken).ConfigureAwait(false);
            return response.Value;
        }
        catch (RequestFailedException ex) when (ex.Status == 404)
        {
            return null;
        }
    }

    private async Task<GuardedUpdateOutcome> UpdateIfNotTerminalAsync(string taskId, Action<McpTaskEntity> mutate, CancellationToken cancellationToken, int maxAttempts = 3)
    {
        for (var attempt = 0; attempt < maxAttempts; attempt++)
        {
            var entity = await TryGetEntityAsync(taskId, cancellationToken).ConfigureAwait(false);
            if (entity is null)
            {
                return GuardedUpdateOutcome.NotFound;
            }

            if (IsTerminal(entity.Status))
            {
                return GuardedUpdateOutcome.Terminal;
            }

            mutate(entity);
            entity.LastUpdatedAt = DateTimeOffset.UtcNow;

            if (await TryReplaceAsync(entity, cancellationToken).ConfigureAwait(false))
            {
                return GuardedUpdateOutcome.Applied;
            }

            // ETag conflict (412): a competing writer (e.g. a concurrent tasks/cancel, or another
            // ServiceBusTaskWorker delivery) changed the row between our read and write. Re-read the
            // fresh state and retry - critically, this re-checks IsTerminal(entity.Status) against the
            // *new* row, so a task that became terminal in that window is correctly detected rather than
            // blindly overwritten on a naive retry.
        }

        return GuardedUpdateOutcome.ConflictExhausted;
    }

    private async Task<bool> TryReplaceAsync(McpTaskEntity entity, CancellationToken cancellationToken)
    {
        try
        {
            // Optimistic concurrency via ETag: if another instance updated the row concurrently
            // this throws 412 and the caller's next poll/attempt will read fresh state.
            await _table.UpdateEntityAsync(entity, entity.ETag, TableUpdateMode.Replace, cancellationToken).ConfigureAwait(false);
            return true;
        }
        catch (RequestFailedException ex) when (ex.Status == 412)
        {
            _logger.LogWarning("Concurrent update detected for task {TaskId}; a competing writer already applied a change", entity.RowKey);
            return false;
        }
    }

    private enum GuardedUpdateOutcome
    {
        /// <summary>The mutation was applied and durably persisted.</summary>
        Applied,

        /// <summary>No task exists with the given id.</summary>
        NotFound,

        /// <summary>The task was already in a terminal state; the mutation was intentionally skipped.</summary>
        Terminal,

        /// <summary>Every retry attempt hit a concurrent-write (ETag) conflict; the mutation was dropped.</summary>
        ConflictExhausted,
    }

    private static bool IsTerminal(string status) => status is "completed" or "failed" or "cancelled";

    private static bool IsExpired(McpTaskEntity entity)
        => entity.TimeToLiveMs is long ttl && DateTimeOffset.UtcNow > entity.CreatedAt.AddMilliseconds(ttl);

    private static Dictionary<string, T> DeserializeOrEmpty<T>(string? json)
        => string.IsNullOrEmpty(json)
            ? new Dictionary<string, T>()
            : JsonSerializer.Deserialize<Dictionary<string, T>>(json, JsonOptions) ?? new Dictionary<string, T>();

    private static McpTaskInfo ToInfo(McpTaskEntity entity)
    {
        var status = entity.Status switch
        {
            "working" => McpTaskStatus.Working,
            "input_required" => McpTaskStatus.InputRequired,
            "completed" => McpTaskStatus.Completed,
            "failed" => McpTaskStatus.Failed,
            "cancelled" => McpTaskStatus.Cancelled,
            _ => throw new InvalidOperationException($"Unknown task status '{entity.Status}' for task {entity.RowKey}."),
        };

        IReadOnlyDictionary<string, InputRequest>? inputRequests = string.IsNullOrEmpty(entity.InputRequestsJson)
            ? null
            : DeserializeOrEmpty<InputRequest>(entity.InputRequestsJson);

        return new McpTaskInfo(
            entity.RowKey,
            status,
            entity.CreatedAt,
            entity.LastUpdatedAt,
            entity.TimeToLiveMs is long ttl ? TimeSpan.FromMilliseconds(ttl) : null,
            entity.PollIntervalMs,
            entity.StatusMessage,
            string.IsNullOrEmpty(entity.ResultJson) ? null : JsonDocument.Parse(entity.ResultJson).RootElement,
            string.IsNullOrEmpty(entity.ErrorJson) ? null : JsonDocument.Parse(entity.ErrorJson).RootElement,
            inputRequests);
    }
}
