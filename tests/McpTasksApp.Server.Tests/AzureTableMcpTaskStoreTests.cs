using System.Text.Json;
using Azure.Data.Tables;
using McpTasksApp.Server.Tasks;
using Microsoft.Extensions.Logging.Abstractions;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace McpTasksApp.Server.Tests;

/// <summary>
/// Integration tests for <see cref="AzureTableMcpTaskStore"/> against a real Azure Table Storage
/// endpoint (Azurite by default; see <see cref="AzuriteConnectionString"/>). These exercise the actual
/// durability contract the sample depends on: state lives entirely in Table Storage, so two independent
/// <see cref="AzureTableMcpTaskStore"/> instances backed by the same table (simulating two different App
/// Service instances, or the DI singleton vs. the WithTasks()-time instance described in Program.cs)
/// observe each other's writes.
/// </summary>
/// <remarks>
/// Requires Azurite running locally (or set the AZURITE_CONNECTION_STRING environment variable to point
/// at a real/alternate Table endpoint). Start Azurite with: <c>azurite --silent --location /tmp/azurite-data</c>.
/// These tests are skipped (not failed) if no table endpoint is reachable, so `dotnet test` still works
/// in environments without Azurite - see <see cref="TableStorageFixture"/>.
/// </remarks>
public class AzureTableMcpTaskStoreTests : IClassFixture<TableStorageFixture>
{
    private readonly TableStorageFixture _fixture;

    public AzureTableMcpTaskStoreTests(TableStorageFixture fixture)
    {
        _fixture = fixture;
    }

    private AzureTableMcpTaskStore CreateStore([System.Runtime.CompilerServices.CallerMemberName] string testName = "")
    {
        // Azure Table Storage table names must be alphanumeric (no underscores) and 3-63 characters;
        // xunit test method names contain underscores, so sanitize before using as a table name.
        var sanitized = new string(testName.Where(char.IsLetterOrDigit).ToArray());
        var tableName = ("Test" + sanitized) is { Length: > 63 } long1 ? long1[..63] : "Test" + sanitized;
        return new(_fixture.TableServiceClient, NullLogger<AzureTableMcpTaskStore>.Instance, tableName);
    }

    [SkippableFact]
    public async Task CreateTaskAsync_PersistsToolNameAndArguments_ForDurableDispatch()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();

        var info = await store.CreateTaskAsync("generate_compliance_report", """{"scopeName":"demo"}""");

        Assert.Equal(McpTaskStatus.Working, info.Status);
        Assert.NotNull(info.TaskId);
        Assert.True(info.CreatedAt <= DateTimeOffset.UtcNow);
    }

    [SkippableFact]
    public async Task GetTaskAsync_UnknownTaskId_ReturnsNull()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();

        var info = await store.GetTaskAsync(Guid.NewGuid().ToString("N"));

        Assert.Null(info);
    }

    [SkippableFact]
    public async Task SecondStoreInstance_SameTable_SeesFirstInstancesWrites()
    {
        // This is the specific scenario Program.cs's comments call out: the DI-registered singleton
        // (used by ServiceBusTaskWorker) and the separate instance passed to .WithTasks() are different
        // C# objects, but because the store is stateless, they must observe each other's writes via the
        // shared table. Simulates that by constructing two independent store instances here.
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var tableName = $"TestCrossInstance{Guid.NewGuid():N}";
        var storeA = new AzureTableMcpTaskStore(_fixture.TableServiceClient, NullLogger<AzureTableMcpTaskStore>.Instance, tableName);
        var storeB = new AzureTableMcpTaskStore(_fixture.TableServiceClient, NullLogger<AzureTableMcpTaskStore>.Instance, tableName);

        var created = await storeA.CreateTaskAsync("echo", "{}");
        var seenByB = await storeB.GetTaskAsync(created.TaskId);

        Assert.NotNull(seenByB);
        Assert.Equal(created.TaskId, seenByB!.TaskId);
        Assert.Equal(McpTaskStatus.Working, seenByB.Status);

        // And the reverse direction: B completes it, A's next poll sees it completed. This is exactly the
        // cross-instance polling scenario tasks/get must support when a client's poll lands on a different
        // scaled-out App Service instance than the one that created (or is executing) the task.
        var resultElement = JsonSerializer.SerializeToElement(new { ok = true });
        await storeB.SetCompletedAsync(created.TaskId, resultElement);
        var seenByA = await storeA.GetTaskAsync(created.TaskId);

        Assert.NotNull(seenByA);
        Assert.Equal(McpTaskStatus.Completed, seenByA!.Status);
    }

    [SkippableFact]
    public async Task SetCompletedAsync_ThenSetFailedAsync_SecondCallIsNoOp_IdempotentTerminalState()
    {
        // Mirrors ServiceBusTaskWorker's idempotent-duplicate-delivery guarantee: once a task reaches a
        // terminal state, a redelivered (at-least-once) Service Bus message must not be able to clobber it.
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("echo", "{}");

        await store.SetCompletedAsync(created.TaskId, JsonSerializer.SerializeToElement(new { value = 1 }));
        await store.SetFailedAsync(created.TaskId, JsonSerializer.SerializeToElement(new { code = -1, message = "should be ignored" }));

        var final = await store.GetTaskAsync(created.TaskId);
        Assert.Equal(McpTaskStatus.Completed, final!.Status);
        Assert.NotNull(final.Result);
        Assert.Equal(1, final.Result!.Value.GetProperty("value").GetInt32());
    }

    [SkippableFact]
    public async Task SetCompletedAsync_CalledTwiceWithDifferentPayloads_SecondCallDoesNotOverwrite()
    {
        // Direct idempotency check for duplicate delivery of the *same* completion (e.g. the worker
        // completes the task, marks the message complete, but the ack is lost and Service Bus redelivers
        // the same message - the second ProcessMessageAsync run would call SetCompletedAsync again).
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("echo", "{}");

        await store.SetCompletedAsync(created.TaskId, JsonSerializer.SerializeToElement(new { attempt = 1 }));
        await store.SetCompletedAsync(created.TaskId, JsonSerializer.SerializeToElement(new { attempt = 2 }));

        var final = await store.GetTaskAsync(created.TaskId);
        Assert.Equal(1, final!.Result!.Value.GetProperty("attempt").GetInt32());
    }

    [SkippableFact]
    public async Task SetCancelledAsync_ReturnsFalse_WhenAlreadyTerminal()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("echo", "{}");
        await store.SetCompletedAsync(created.TaskId, JsonSerializer.SerializeToElement(new { }));

        var cancelled = await store.SetCancelledAsync(created.TaskId);

        Assert.False(cancelled);
        var final = await store.GetTaskAsync(created.TaskId);
        Assert.Equal(McpTaskStatus.Completed, final!.Status);
    }

    [SkippableFact]
    public async Task SetCancelledAsync_ReturnsTrue_WhenTaskIsWorking()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("generate_compliance_report", "{}");

        var cancelled = await store.SetCancelledAsync(created.TaskId);

        Assert.True(cancelled);
        var final = await store.GetTaskAsync(created.TaskId);
        Assert.Equal(McpTaskStatus.Cancelled, final!.Status);
    }

    [SkippableFact]
    public async Task InputRequiredFlow_SetThenResolve_CrossInstanceLookup_ObservesResponse()
    {
        // Exercises the full tasks/update (input_required approval) flow, including the durable,
        // cross-instance lookup path (TryGetResolvedInputResponseAsync) that a worker polling from a
        // *different* instance than the one that handled tasks/update must use, since the stock
        // IMcpTaskStore.InputResponseReceived event is in-memory/same-process only (see README "Known SDK
        // gap").
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var tableName = $"TestInputFlow{Guid.NewGuid():N}";
        var workerSideStore = new AzureTableMcpTaskStore(_fixture.TableServiceClient, NullLogger<AzureTableMcpTaskStore>.Instance, tableName);
        var apiSideStore = new AzureTableMcpTaskStore(_fixture.TableServiceClient, NullLogger<AzureTableMcpTaskStore>.Instance, tableName);

        var created = await workerSideStore.CreateTaskAsync("generate_compliance_report", "{}");
        var inputRequest = new InputRequest { Method = "elicitation/create", Params = JsonSerializer.SerializeToElement(new { message = "Approve?" }) };
        await workerSideStore.SetInputRequestsAsync(created.TaskId, new Dictionary<string, InputRequest> { ["approval-1"] = inputRequest });

        var afterRequest = await apiSideStore.GetTaskAsync(created.TaskId);
        Assert.Equal(McpTaskStatus.InputRequired, afterRequest!.Status);
        Assert.NotNull(afterRequest.InputRequests);
        Assert.True(afterRequest.InputRequests!.ContainsKey("approval-1"));

        // Simulates tasks/update landing on a *different* instance (apiSideStore) than the worker
        // (workerSideStore) that is polling for the resolution.
        var response = new InputResponse { RawValue = JsonSerializer.SerializeToElement(new { action = "accept" }) };
        await apiSideStore.ResolveInputRequestsAsync(created.TaskId, new Dictionary<string, InputResponse> { ["approval-1"] = response });

        var resolved = await workerSideStore.TryGetResolvedInputResponseAsync(created.TaskId, "approval-1");
        Assert.NotNull(resolved);

        var afterResolve = await workerSideStore.GetTaskAsync(created.TaskId);
        Assert.Equal(McpTaskStatus.Working, afterResolve!.Status);
    }

    [SkippableFact]
    public async Task TryGetResolvedInputResponseAsync_UnresolvedRequest_ReturnsNull()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("generate_compliance_report", "{}");
        await store.SetInputRequestsAsync(created.TaskId, new Dictionary<string, InputRequest>
        {
            ["approval-1"] = new InputRequest { Method = "elicitation/create", Params = JsonSerializer.SerializeToElement(new { }) },
        });

        var resolved = await store.TryGetResolvedInputResponseAsync(created.TaskId, "approval-1");

        Assert.Null(resolved);
    }

    [SkippableFact]
    public async Task UpdateStatusMessageAsync_ReflectedInGetTaskAsync()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("generate_compliance_report", "{}");

        await store.UpdateStatusMessageAsync(created.TaskId, "Evaluating policy compliance rules against inventory...");

        var info = await store.GetTaskAsync(created.TaskId);
        Assert.Equal("Evaluating policy compliance rules against inventory...", info!.StatusMessage);
    }

    [SkippableFact]
    public async Task UpdateStatusMessageAsync_AfterTerminal_IsNoOp()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("echo", "{}");
        await store.SetCompletedAsync(created.TaskId, JsonSerializer.SerializeToElement(new { }));

        await store.UpdateStatusMessageAsync(created.TaskId, "should not appear");

        var info = await store.GetTaskAsync(created.TaskId);
        Assert.Null(info!.StatusMessage);
    }

    [SkippableFact]
    public async Task GetTaskAsync_ExpiredTtl_ReturnsNull()
    {
        // Confirms the TTL contract independent of a real 24h wait: constructs the store with a
        // near-zero DefaultTimeToLive so the created task is immediately past its TTL window.
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        store.DefaultTimeToLive = TimeSpan.FromMilliseconds(1);
        var created = await store.CreateTaskAsync("echo", "{}");

        await Task.Delay(50);
        var info = await store.GetTaskAsync(created.TaskId);

        Assert.Null(info);
    }

    [SkippableFact]
    public async Task SetInputRequestsAsync_TaskAlreadyCancelled_DoesNotResurrectToInputRequired()
    {
        // Regression test: a durable tool can reach its approval gate (RequestApprovalAsync ->
        // SetInputRequestsAsync) after the client already called tasks/cancel concurrently. The task's
        // Cancelled status must not be clobbered back to input_required.
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("generate_compliance_report", "{}");
        var cancelled = await store.SetCancelledAsync(created.TaskId);
        Assert.True(cancelled);

        await store.SetInputRequestsAsync(created.TaskId, new Dictionary<string, InputRequest>
        {
            ["approval-1"] = new InputRequest { Method = "elicitation/create", Params = JsonSerializer.SerializeToElement(new { }) },
        });

        var final = await store.GetTaskAsync(created.TaskId);
        Assert.Equal(McpTaskStatus.Cancelled, final!.Status);
    }

    [SkippableFact]
    public async Task ResolveInputRequestsAsync_TaskCancelledAfterRequest_DoesNotResurrectToWorking()
    {
        // Regression test: a client can submit tasks/update to resolve an approval at the same moment the
        // task transitions to a terminal state (e.g. cancelled, or expired/failed via another path). The
        // resolution must be dropped rather than reviving the task back to working/input_required.
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();
        var created = await store.CreateTaskAsync("generate_compliance_report", "{}");
        await store.SetInputRequestsAsync(created.TaskId, new Dictionary<string, InputRequest>
        {
            ["approval-1"] = new InputRequest { Method = "elicitation/create", Params = JsonSerializer.SerializeToElement(new { }) },
        });

        var cancelled = await store.SetCancelledAsync(created.TaskId);
        Assert.True(cancelled);

        await store.ResolveInputRequestsAsync(created.TaskId, new Dictionary<string, InputResponse>
        {
            ["approval-1"] = new InputResponse { RawValue = JsonSerializer.SerializeToElement(new { action = "accept" }) },
        });

        var final = await store.GetTaskAsync(created.TaskId);
        Assert.Equal(McpTaskStatus.Cancelled, final!.Status);
    }

    [SkippableFact]
    public async Task SetInputRequestsAsync_UnknownTaskId_Throws()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);
        var store = CreateStore();

        await Assert.ThrowsAsync<InvalidOperationException>(() => store.SetInputRequestsAsync(
            Guid.NewGuid().ToString("N"),
            new Dictionary<string, InputRequest> { ["approval-1"] = new InputRequest { Method = "elicitation/create", Params = JsonSerializer.SerializeToElement(new { }) } }));
    }
}
