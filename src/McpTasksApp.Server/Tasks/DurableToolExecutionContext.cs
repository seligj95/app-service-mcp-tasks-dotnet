using System.Text.Json;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace McpTasksApp.Server.Tasks;

/// <summary>
/// Execution context handed to an <see cref="IDurableTool"/>. When the tool call was dispatched
/// through Service Bus, <see cref="Store"/> and <see cref="TaskId"/> are populated and progress/approval
/// calls are backed by Azure Table Storage so they work regardless of which App Service instance is
/// running the worker, or if the worker instance recycles mid-task (a fresh instance simply resumes
/// polling the same durable task row). In the synchronous fallback path (client did not declare the
/// Tasks capability) there is no task row, so these become no-ops/auto-approvals — see the README
/// "Synchronous fallback" section for the trade-off this implies.
/// </summary>
public sealed class DurableToolExecutionContext
{
    private static readonly TimeSpan ApprovalPollInterval = TimeSpan.FromSeconds(2);

    public required JsonElement Arguments { get; init; }

    public required CancellationToken CancellationToken { get; init; }

    public required ILogger Logger { get; init; }

    /// <summary>Non-null only when running as a durable, Service Bus-dispatched task.</summary>
    public AzureTableMcpTaskStore? Store { get; init; }

    /// <summary>Non-null only when running as a durable, Service Bus-dispatched task.</summary>
    public string? TaskId { get; init; }

    public bool IsDurable => Store is not null && TaskId is not null;

    /// <summary>Reports human-readable progress, visible to any client polling <c>tasks/get</c>.</summary>
    public async Task ReportProgressAsync(string message)
    {
        Logger.LogInformation("[{TaskId}] {Message}", TaskId ?? "(sync)", message);
        if (IsDurable)
        {
            await Store!.UpdateStatusMessageAsync(TaskId!, message, CancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Requests human approval before continuing. In durable mode this durably transitions the task to
    /// <c>input_required</c> (SEP-2663) and polls until a client resolves it via <c>tasks/update</c>,
    /// which may happen against a completely different App Service instance than the one running this
    /// worker. In synchronous fallback mode there is no live approval channel wired up in this sample,
    /// so the request is auto-approved with a log entry noting the simplification.
    /// </summary>
    public async Task<bool> RequestApprovalAsync(string prompt)
    {
        if (!IsDurable)
        {
            Logger.LogWarning(
                "Synchronous-mode tool call reached an approval gate ('{Prompt}'); auto-approving because " +
                "this sample does not wire up synchronous elicitation for the no-Tasks-capability fallback.",
                prompt);
            return true;
        }

        var requestId = Guid.NewGuid().ToString("N");
        var elicitRequest = InputRequest.ForElicitation(new ElicitRequestParams
        {
            Message = prompt,
            RequestedSchema = new ElicitRequestParams.RequestSchema
            {
                Properties = new Dictionary<string, ElicitRequestParams.PrimitiveSchemaDefinition>
                {
                    ["approved"] = new ElicitRequestParams.BooleanSchema { Description = "Approve continuing this task?" },
                },
                Required = ["approved"],
            },
        });

        await Store!.SetInputRequestsAsync(TaskId!, new Dictionary<string, InputRequest> { [requestId] = elicitRequest }, CancellationToken).ConfigureAwait(false);
        await ReportProgressAsync($"Waiting for approval: {prompt}").ConfigureAwait(false);

        while (true)
        {
            CancellationToken.ThrowIfCancellationRequested();

            if (await IsCancelledAsync().ConfigureAwait(false))
            {
                throw new OperationCanceledException("Task was cancelled while awaiting approval.");
            }

            var response = await Store.TryGetResolvedInputResponseAsync(TaskId!, requestId, CancellationToken).ConfigureAwait(false);
            if (response is not null)
            {
                var elicitResult = response.Deserialize(InputResponse.ElicitResultJsonTypeInfo);
                var approved = elicitResult?.IsAccepted == true
                    && (elicitResult.Content?.TryGetValue("approved", out var approvedValue) != true
                        || approvedValue.ValueKind != JsonValueKind.False);
                await ReportProgressAsync(approved ? "Approval received; resuming." : "Approval declined.").ConfigureAwait(false);
                return approved;
            }

            await Task.Delay(ApprovalPollInterval, CancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>Cooperative cancellation check: honors a <c>tasks/cancel</c> call made against any instance.</summary>
    public async Task<bool> IsCancelledAsync()
    {
        if (!IsDurable)
        {
            return false;
        }

        var info = await Store!.GetTaskAsync(TaskId!, CancellationToken).ConfigureAwait(false);
        return info?.Status == McpTaskStatus.Cancelled;
    }
}
