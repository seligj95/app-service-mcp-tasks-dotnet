namespace McpTasksApp.Server.Tasks;

/// <summary>
/// Reimplements the MCP Tasks extension's (SEP-2663) protocol-version gate. The SDK's own
/// <c>McpProtocolVersions.IsJuly2026OrLaterProtocolVersion</c> helper (used internally by
/// <c>WithTasks()</c>) is <see langword="internal" />, so this mirrors it via the same ordinal
/// string comparison against the "2026-07-28" protocol version that introduced the Tasks extension.
/// MCP protocol versions are ISO-8601 date strings, so ordinal string comparison is equivalent to
/// date comparison for same-length values.
/// </summary>
public static class TaskProtocolGate
{
    public const string TasksExtensionMinimumProtocolVersion = "2026-07-28";

    public static bool SupportsTasksExtension(string? protocolVersion)
        => protocolVersion is not null
           && string.CompareOrdinal(protocolVersion, TasksExtensionMinimumProtocolVersion) >= 0;
}
