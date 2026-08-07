using System.Text.Json;

namespace McpTasksApp.Server.Tasks;

/// <summary>
/// A tool implementation that can run either synchronously (fallback for clients without the MCP Tasks
/// capability) or as a durably-dispatched background execution driven by <see cref="ServiceBusTaskWorker"/>.
/// </summary>
public interface IDurableTool
{
    /// <summary>The MCP tool name, matching the <c>[McpServerTool]</c>-attributed method's tool name.</summary>
    string Name { get; }

    /// <summary>
    /// Runs the tool body. When invoked by <see cref="ServiceBusTaskWorker"/>, <paramref name="context"/>
    /// exposes durable progress/approval helpers backed by Azure Table Storage instead of a live MCP
    /// session, since the worker may run on a different App Service instance (or after a restart) than
    /// the one that originally received the tool call.
    /// </summary>
    Task<JsonElement> ExecuteAsync(DurableToolExecutionContext context);
}
