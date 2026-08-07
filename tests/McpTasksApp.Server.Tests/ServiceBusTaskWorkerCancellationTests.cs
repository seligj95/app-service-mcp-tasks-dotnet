using McpTasksApp.Server.Tasks;
using ModelContextProtocol.Extensions.Tasks;

namespace McpTasksApp.Server.Tests;

/// <summary>
/// Regression tests for <see cref="ServiceBusTaskWorker.ClassifyOperationCanceled"/> - the pure decision
/// logic that determines how <c>ServiceBusTaskWorker.ProcessMessageAsync</c> reacts to an
/// <see cref="OperationCanceledException"/> thrown by a durable tool.
/// </summary>
/// <remarks>
/// <para>
/// This directly targets a real bug: <see cref="ComplianceReportTool"/> observes a client-requested
/// <c>tasks/cancel</c> cooperatively by polling the task store (see
/// <see cref="DurableToolExecutionContext.IsCancelledAsync"/>) and throws
/// <see cref="OperationCanceledException"/> on its own initiative - this does <b>not</b> cancel the
/// Service Bus <c>ProcessMessageEventArgs.CancellationToken</c>, which is only ever cancelled by the SDK
/// itself on host shutdown or message-lock loss. The original implementation's catch filter,
/// <c>catch (OperationCanceledException) when (args.CancellationToken.IsCancellationRequested)</c>, missed
/// this case entirely (the token is never cancelled), so a clean client cancellation fell through to the
/// generic failure handler: logged as an error, abandoned, and needlessly redelivered.
/// </para>
/// <para>
/// A full end-to-end reproduction would require driving a real <c>ServiceBusProcessor</c> against a live
/// (or emulated) broker - <c>ProcessMessageEventArgs</c> requires a real <c>ServiceBusReceiver</c>, and
/// <c>CompleteMessageAsync</c>/<c>AbandonMessageAsync</c>/<c>DeadLetterMessageAsync</c> make real service
/// calls, which Azurite does not emulate (Service Bus is not one of the emulated services) and no broker
/// emulator is available in this sample's own CI/dev sandbox (see README "Testing"). Extracting the
/// classification as a pure function keeps the exact fix under fast, dependency-free regression coverage;
/// the client harness run against a live deployed Service Bus (see README) is what validates the full
/// complete/abandon/dead-letter behavior end to end.
/// </para>
/// </remarks>
public class ServiceBusTaskWorkerCancellationTests
{
    [Fact]
    public void ClassifyOperationCanceled_TaskAlreadyCancelledInStore_TokenNotCancelled_IsClientRequested()
    {
        // The exact regression scenario: the durable tool observed McpTaskStatus.Cancelled (already set by
        // a prior tasks/cancel call) and threw OperationCanceledException on its own initiative, while
        // args.CancellationToken itself was never cancelled. This must be classified as a clean client
        // cancellation - not a failure - so ProcessMessageAsync completes the message with no
        // logging-as-error, no abandon, and no dead-letter/retry.
        var cause = ServiceBusTaskWorker.ClassifyOperationCanceled(McpTaskStatus.Cancelled, tokenCancellationRequested: false);

        Assert.Equal(ServiceBusTaskWorker.CancellationCause.ClientRequested, cause);
    }

    [Fact]
    public void ClassifyOperationCanceled_TaskCancelledInStore_TokenAlsoCancelled_StillClientRequested()
    {
        // Even if a host shutdown happens to race a client cancellation, the store's terminal Cancelled
        // state takes precedence: there's no reason to abandon-for-retry a task the client explicitly
        // asked to stop.
        var cause = ServiceBusTaskWorker.ClassifyOperationCanceled(McpTaskStatus.Cancelled, tokenCancellationRequested: true);

        Assert.Equal(ServiceBusTaskWorker.CancellationCause.ClientRequested, cause);
    }

    [Fact]
    public void ClassifyOperationCanceled_TaskStillWorking_TokenCancelled_IsHostShutdownOrLockLoss()
    {
        // A genuine Service Bus SDK-driven cancellation (host shutdown / lock renewal failure) while the
        // task is still Working must still abandon the message for redelivery, preserving prior behavior.
        var cause = ServiceBusTaskWorker.ClassifyOperationCanceled(McpTaskStatus.Working, tokenCancellationRequested: true);

        Assert.Equal(ServiceBusTaskWorker.CancellationCause.HostShutdownOrLockLoss, cause);
    }

    [Fact]
    public void ClassifyOperationCanceled_TaskStillWorking_TokenNotCancelled_IsUnexpected()
    {
        // Neither a recognized client cancellation nor an SDK-driven cancellation: falls back to the
        // generic failure/retry path rather than silently completing the message.
        var cause = ServiceBusTaskWorker.ClassifyOperationCanceled(McpTaskStatus.Working, tokenCancellationRequested: false);

        Assert.Equal(ServiceBusTaskWorker.CancellationCause.Unexpected, cause);
    }

    [Theory]
    [InlineData(McpTaskStatus.Completed)]
    [InlineData(McpTaskStatus.Failed)]
    public void ClassifyOperationCanceled_OtherTerminalStatuses_TokenNotCancelled_IsUnexpected(McpTaskStatus status)
    {
        // Only a Cancelled status should be treated as a client-requested cancellation. A stray
        // OperationCanceledException after the task already completed/failed by some other path is not a
        // recognized cause and should fall back to the generic failure/retry handling.
        var cause = ServiceBusTaskWorker.ClassifyOperationCanceled(status, tokenCancellationRequested: false);

        Assert.Equal(ServiceBusTaskWorker.CancellationCause.Unexpected, cause);
    }

    [Fact]
    public void ClassifyOperationCanceled_NoTaskFound_TokenCancelled_IsHostShutdownOrLockLoss()
    {
        var cause = ServiceBusTaskWorker.ClassifyOperationCanceled(currentTaskStatus: null, tokenCancellationRequested: true);

        Assert.Equal(ServiceBusTaskWorker.CancellationCause.HostShutdownOrLockLoss, cause);
    }
}
