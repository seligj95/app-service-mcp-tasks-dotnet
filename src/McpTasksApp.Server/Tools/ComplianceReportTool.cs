using System.ComponentModel;
using System.Text.Json;
using McpTasksApp.Server.Tasks;
using Microsoft.Extensions.Logging;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasksApp.Server.Tools;

/// <summary>
/// A realistic long-running tool (simulated cloud compliance/report generation, ~45-60s) used to
/// demonstrate durable MCP Tasks end to end: multi-step progress reporting, a conditional
/// <c>input_required</c> human-approval gate, cooperative cancellation, and a structured final result.
/// </summary>
/// <remarks>
/// This single class implements both the normal <c>[McpServerTool]</c> surface (used for tool
/// listing/schema and for the synchronous fallback path when a client hasn't declared the Tasks
/// capability) and <see cref="IDurableTool"/> (used by <see cref="ServiceBusTaskWorker"/> when the
/// tool call was durably dispatched). Both paths funnel into <see cref="RunAsync"/> so the tool logic
/// itself never has to know which mode it is running in aside from asking
/// <see cref="DurableToolExecutionContext.IsDurable"/> when it matters (e.g. for the approval gate's
/// documented synchronous-mode auto-approve behavior).
/// </remarks>
[McpServerToolType]
public sealed class ComplianceReportTool(ILogger<ComplianceReportTool> logger) : IDurableTool
{
    public const string ToolName = "generate_compliance_report";

    private static readonly string[] SimulatedFindings =
    [
        "Storage account 'demo-data' allows shared key access (should prefer Azure AD only).",
        "App Service 'demo-api' has clientAffinityEnabled=true (breaks stateless scale-out).",
        "Service Bus namespace has a queue without a dead-letter policy configured.",
    ];

    string IDurableTool.Name => ToolName;

    [McpServerTool(Name = ToolName), Description(
        "Generates a simulated cloud compliance report for a named scope. Long-running (~45-60s in this " +
        "demo): enumerates resources, evaluates policy rules, optionally requires human approval before " +
        "finalizing, then compiles a report. Task-capable clients receive a task handle immediately; " +
        "other clients block synchronously for the full duration.")]
    public async Task<CallToolResult> GenerateComplianceReportAsync(
        [Description("Display name of the scope to audit (demo placeholder only, e.g. 'contoso-demo-rg').")] string scopeName,
        [Description("Require human approval via tasks/update before finalizing if high-severity findings are simulated.")] bool requireApproval,
        CancellationToken cancellationToken)
    {
        var arguments = JsonSerializer.SerializeToElement(new { scopeName, requireApproval });
        var context = new DurableToolExecutionContext
        {
            Arguments = arguments,
            CancellationToken = cancellationToken,
            Logger = logger,
        };

        var resultElement = await RunAsync(context).ConfigureAwait(false);
        return new CallToolResult
        {
            Content = [new TextContentBlock { Text = resultElement.GetRawText() }],
            StructuredContent = resultElement,
        };
    }

    Task<JsonElement> IDurableTool.ExecuteAsync(DurableToolExecutionContext context) => RunAsync(context);

    private static async Task<JsonElement> RunAsync(DurableToolExecutionContext context)
    {
        var arguments = context.Arguments;
        var scopeName = arguments.TryGetProperty("scopeName", out var scopeProp) ? scopeProp.GetString() ?? "unspecified-scope" : "unspecified-scope";
        var requireApproval = arguments.TryGetProperty("requireApproval", out var approvalProp) && approvalProp.ValueKind is JsonValueKind.True or JsonValueKind.False && approvalProp.GetBoolean();

        await context.ReportProgressAsync($"Enumerating resources in scope '{scopeName}' (simulated)...").ConfigureAwait(false);
        await DelayRespectingCancellationAsync(context, TimeSpan.FromSeconds(12)).ConfigureAwait(false);

        await context.ReportProgressAsync("Evaluating policy compliance rules against inventory...").ConfigureAwait(false);
        await DelayRespectingCancellationAsync(context, TimeSpan.FromSeconds(15)).ConfigureAwait(false);

        var findings = SimulatedFindings;
        await context.ReportProgressAsync($"Identified {findings.Length} findings; classifying severity...").ConfigureAwait(false);
        await DelayRespectingCancellationAsync(context, TimeSpan.FromSeconds(10)).ConfigureAwait(false);

        var approved = true;
        if (requireApproval)
        {
            approved = await context.RequestApprovalAsync(
                $"{findings.Length} findings identified for '{scopeName}', including a high-severity item. Approve finalizing the report?")
                .ConfigureAwait(false);
        }

        if (approved)
        {
            await context.ReportProgressAsync("Compiling final compliance report...").ConfigureAwait(false);
            await DelayRespectingCancellationAsync(context, TimeSpan.FromSeconds(8)).ConfigureAwait(false);
        }

        var report = new
        {
            scopeName,
            generatedAt = DateTimeOffset.UtcNow,
            approved,
            findingCount = findings.Length,
            findings,
            summary = approved
                ? $"Compliance report for '{scopeName}' completed with {findings.Length} findings."
                : $"Compliance report for '{scopeName}' was not finalized: approval was declined.",
        };

        return JsonSerializer.SerializeToElement(report);
    }

    private static async Task DelayRespectingCancellationAsync(DurableToolExecutionContext context, TimeSpan delay)
    {
        if (await context.IsCancelledAsync().ConfigureAwait(false))
        {
            throw new OperationCanceledException("Task was cancelled.");
        }

        await Task.Delay(delay, context.CancellationToken).ConfigureAwait(false);
    }
}
