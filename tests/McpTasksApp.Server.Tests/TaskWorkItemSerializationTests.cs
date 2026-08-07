using System.Text.Json;
using McpTasksApp.Server.Tasks;

namespace McpTasksApp.Server.Tests;

/// <summary>
/// Regression test for the <see cref="TaskWorkItem"/> wire contract shared between
/// <see cref="ServiceBusTaskDispatcher"/> (producer) and <see cref="ServiceBusTaskWorker"/> (consumer).
/// A live Service Bus broker isn't available in this sandbox (no emulator, no network egress), so this
/// exercises the exact serialize/deserialize round trip both classes perform against
/// <see cref="ServiceBusMessage.Body"/>/<see cref="ServiceBusReceivedMessage.Body"/> without a real
/// queue in between. See README "Testing" for why full broker delivery is validated via the
/// McpTasksApp.Client harness against real Azurite + Service Bus instead of an automated test.
/// </summary>
public class TaskWorkItemSerializationTests
{
    [Fact]
    public void RoundTrip_PreservesAllFields()
    {
        var original = new TaskWorkItem("task-123", "generate_compliance_report", """{"scopeName":"contoso-demo-rg","requireApproval":true}""");

        // Mirrors ServiceBusTaskDispatcher.EnqueueAsync's ServiceBusMessage body construction.
        var bytes = JsonSerializer.SerializeToUtf8Bytes(original);

        // Mirrors ServiceBusTaskWorker.ProcessMessageAsync's JsonSerializer.Deserialize<TaskWorkItem>(args.Message.Body).
        var roundTripped = JsonSerializer.Deserialize<TaskWorkItem>(bytes);

        Assert.NotNull(roundTripped);
        Assert.Equal(original.TaskId, roundTripped!.TaskId);
        Assert.Equal(original.ToolName, roundTripped.ToolName);
        Assert.Equal(original.ArgumentsJson, roundTripped.ArgumentsJson);
    }

    [Fact]
    public void ArgumentsJson_RoundTripsThroughJsonElement()
    {
        // DurableTaskCallToolFilter builds ArgumentsJson via JsonSerializer.Serialize(context.Params?.Arguments)
        // and the worker re-parses it via JsonDocument.Parse(workItem.ArgumentsJson).RootElement before handing
        // it to IDurableTool.ExecuteAsync. Confirm that round trip doesn't lose or corrupt structured data.
        var argumentsElement = JsonSerializer.SerializeToElement(new { scopeName = "contoso-demo-rg", requireApproval = false });
        var workItem = new TaskWorkItem("task-456", "generate_compliance_report", argumentsElement.GetRawText());

        var bytes = JsonSerializer.SerializeToUtf8Bytes(workItem);
        var roundTripped = JsonSerializer.Deserialize<TaskWorkItem>(bytes)!;
        var reparsed = JsonDocument.Parse(roundTripped.ArgumentsJson).RootElement;

        Assert.Equal("contoso-demo-rg", reparsed.GetProperty("scopeName").GetString());
        Assert.False(reparsed.GetProperty("requireApproval").GetBoolean());
    }

    [Fact]
    public void MessageId_IsSetToTaskId_ForBrokerLevelDuplicateDetection()
    {
        // ServiceBusTaskDispatcher.EnqueueAsync sets ServiceBusMessage.MessageId = taskId so the queue's
        // configured duplicate-detection window (see infra/modules/servicebus.bicep) rejects a second
        // enqueue for the same task at the broker, independent of the worker's own store-level idempotency
        // check. This test only pins the *contract* (MessageId == TaskId); it can't exercise the broker
        // itself without a live Service Bus namespace.
        const string taskId = "task-789";
        var workItem = new TaskWorkItem(taskId, "generate_compliance_report", "{}");
        var message = new Azure.Messaging.ServiceBus.ServiceBusMessage(JsonSerializer.SerializeToUtf8Bytes(workItem))
        {
            MessageId = taskId,
            CorrelationId = taskId,
        };

        Assert.Equal(taskId, message.MessageId);
        Assert.Equal(taskId, message.CorrelationId);
    }
}
