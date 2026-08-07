using System.ComponentModel;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;

namespace McpTasksApp.Server.Tools;

/// <summary>
/// Trivial synchronous baseline tool. Never dispatched durably — useful for smoke-testing the MCP
/// endpoint and demonstrating that ordinary, fast tools are unaffected by the Tasks/durability plumbing.
/// </summary>
[McpServerToolType]
public static class EchoTool
{
    [McpServerTool(Name = "echo"), Description("Echoes back the provided message. A fast, synchronous tool unrelated to the Tasks extension.")]
    public static string Echo([Description("The message to echo back.")] string message)
        => $"echo: {message}";
}
