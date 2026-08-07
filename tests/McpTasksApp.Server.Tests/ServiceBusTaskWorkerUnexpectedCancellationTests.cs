using System.Text.Json;
using Azure.Data.Tables;
using Azure.Messaging.ServiceBus;
using McpTasksApp.Server.Tasks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using ModelContextProtocol.Extensions.Tasks;

namespace McpTasksApp.Server.Tests;

public sealed class ServiceBusTaskWorkerUnexpectedCancellationTests : IClassFixture<TableStorageFixture>
{
    private const string ServiceBusConnectionString =
        "Endpoint=sb://worker-tests.servicebus.windows.net/;SharedAccessKeyName=fake;SharedAccessKey=ZmFrZS1rZXktZm9yLXRlc3Rz";

    private readonly TableStorageFixture _fixture;

    public ServiceBusTaskWorkerUnexpectedCancellationTests(TableStorageFixture fixture)
    {
        _fixture = fixture;
    }

    [SkippableFact]
    public async Task ProcessMessageAsync_UnexpectedOperationCanceledException_PreservesExceptionMessage()
    {
        Skip.IfNot(_fixture.IsAvailable, TableStorageFixture.SkipReason);

        const string expectedMessage = "Cancellation lost the upstream lease.";
        var expectedException = new OperationCanceledException(expectedMessage);
        var tool = new ThrowingDurableTool(expectedException);
        var store = new AzureTableMcpTaskStore(
            _fixture.TableServiceClient,
            NullLogger<AzureTableMcpTaskStore>.Instance,
            $"TestUnexpectedOce{Guid.NewGuid():N}");
        var task = await store.CreateTaskAsync(tool.Name, "{}");
        var message = ServiceBusModelFactory.ServiceBusReceivedMessage(
            body: BinaryData.FromObjectAsJson(new TaskWorkItem(task.TaskId, tool.Name, "{}")),
            messageId: task.TaskId,
            deliveryCount: 5,
            lockedUntil: DateTimeOffset.UtcNow.AddMinutes(5));
        var args = new RecordingProcessMessageEventArgs(message);
        var logger = new RecordingLogger<ServiceBusTaskWorker>();

        await using var serviceBusClient = new ServiceBusClient(ServiceBusConnectionString);
        await using var serviceProvider = new ServiceCollection().BuildServiceProvider();
        var worker = new ServiceBusTaskWorker(
            serviceBusClient,
            Options.Create(new DurableTaskOptions()),
            serviceProvider.GetRequiredService<IServiceScopeFactory>(),
            store,
            [tool],
            logger);

        await worker.ProcessMessageAsync(args);

        Assert.False(args.Completed);
        Assert.False(args.Abandoned);
        Assert.Equal("MaxDeliveryCountExceeded", args.DeadLetterReason);
        Assert.Equal(expectedMessage, args.DeadLetterDescription);

        var failedTask = await store.GetTaskAsync(task.TaskId);
        Assert.NotNull(failedTask);
        Assert.Equal(McpTaskStatus.Failed, failedTask.Status);
        Assert.Equal(expectedMessage, failedTask.Error!.Value.GetProperty("message").GetString());

        var errorLog = Assert.Single(logger.Entries, entry => entry.Level == LogLevel.Error);
        Assert.Same(expectedException, errorLog.Exception);
    }

    private sealed class ThrowingDurableTool(OperationCanceledException exception) : IDurableTool
    {
        public string Name => "throw_unexpected_cancellation";

        public Task<JsonElement> ExecuteAsync(DurableToolExecutionContext context)
            => Task.FromException<JsonElement>(exception);
    }

    private sealed class RecordingProcessMessageEventArgs(ServiceBusReceivedMessage message)
        : ProcessMessageEventArgs(message, new TestServiceBusReceiver(), CancellationToken.None)
    {
        public bool Completed { get; private set; }

        public bool Abandoned { get; private set; }

        public string? DeadLetterReason { get; private set; }

        public string? DeadLetterDescription { get; private set; }

        public override Task CompleteMessageAsync(
            ServiceBusReceivedMessage message,
            CancellationToken cancellationToken = default)
        {
            Completed = true;
            return Task.CompletedTask;
        }

        public override Task AbandonMessageAsync(
            ServiceBusReceivedMessage message,
            IDictionary<string, object>? propertiesToModify = null,
            CancellationToken cancellationToken = default)
        {
            Abandoned = true;
            return Task.CompletedTask;
        }

        public override Task DeadLetterMessageAsync(
            ServiceBusReceivedMessage message,
            string deadLetterReason,
            string? deadLetterErrorDescription = null,
            CancellationToken cancellationToken = default)
        {
            DeadLetterReason = deadLetterReason;
            DeadLetterDescription = deadLetterErrorDescription;
            return Task.CompletedTask;
        }
    }

    private sealed class TestServiceBusReceiver : ServiceBusReceiver
    {
        public override string FullyQualifiedNamespace => "worker-tests.servicebus.windows.net";

        public override string EntityPath => "worker-tests";
    }

    private sealed class RecordingLogger<T> : ILogger<T>
    {
        public List<LogEntry> Entries { get; } = [];

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(
            LogLevel logLevel,
            EventId eventId,
            TState state,
            Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            Entries.Add(new LogEntry(logLevel, exception, formatter(state, exception)));
        }
    }

    private sealed record LogEntry(LogLevel Level, Exception? Exception, string Message);
}
