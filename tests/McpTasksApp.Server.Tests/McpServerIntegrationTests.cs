using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

namespace McpTasksApp.Server.Tests;

/// <summary>
/// End-to-end integration tests that spin up the real MCP server pipeline (Program.cs, unmodified)
/// in-process via <see cref="WebApplicationFactory{TEntryPoint}"/> and drive it with a real
/// <see cref="McpClient"/> over its TestServer <see cref="HttpClient"/>. This validates capability
/// negotiation, tool discovery, and the synchronous baseline path through the actual ASP.NET Core
/// request pipeline (routing, DI, the WithTasks()/WithDurableTaskDispatch() filter chain) rather than
/// unit-testing any single class in isolation.
/// </summary>
/// <remarks>
/// <para>
/// Requires Azurite (see <see cref="TableStorageFixture"/>) since Program.cs constructs a real
/// <c>TableServiceClient</c> at startup. It does <b>not</b> require a real Service Bus: a syntactically
/// valid but unreachable connection string is supplied so <c>ServiceBusClient</c>/<c>ServiceBusSender</c>
/// construction succeeds (those are lazy - no network I/O happens until a send/receive is attempted), and
/// <c>ServiceBusTaskWorker</c>'s background connection attempt fails asynchronously without blocking
/// startup (<c>BackgroundService.StartAsync</c> does not await <c>ExecuteAsync</c> to completion).
/// </para>
/// <para>
/// Deliberately does NOT exercise <c>generate_compliance_report</c>'s full ~45-60s execution (fixed
/// simulated delays - see <c>ComplianceReportTool</c>) or actual Service Bus dispatch/completion: those
/// are validated by running the real server against real Azurite + Service Bus and driving it with the
/// <c>McpTasksApp.Client</c> harness (see README "Testing" and "Local development"), which is the
/// appropriate tool for a true end-to-end durability demonstration and doesn't fit a fast, hermetic
/// automated test.
/// </para>
/// </remarks>
public class McpServerIntegrationTests : IClassFixture<TableStorageFixture>, IDisposable
{
    private readonly TableStorageFixture _tableFixture;
    private readonly WebApplicationFactory<Program>? _factory;
    private readonly bool _skip;

    public McpServerIntegrationTests(TableStorageFixture tableFixture)
    {
        _tableFixture = tableFixture;
        _skip = !_tableFixture.IsAvailable;
        if (_skip)
        {
            return;
        }

        // Program.cs reads these values as plain builder.Configuration[...] lookups on local variables
        // *before* calling builder.Build() - i.e. before WebApplicationFactory's ConfigureAppConfiguration
        // hook (which only affects providers added at Build() time) would take effect. The environment
        // variable configuration provider, by contrast, is already wired up by the time
        // WebApplication.CreateBuilder(args) returns, so setting env vars here (before the factory
        // triggers Program.cs's execution) is what Program.cs's early reads will actually observe.
        Environment.SetEnvironmentVariable(
            "DurableTasks__ServiceBusConnectionString",
            "Endpoint=sb://mcp-tasks-tests.servicebus.windows.net/;SharedAccessKeyName=fake;SharedAccessKey=ZmFrZS1rZXktZm9yLXRlc3Rz");
        Environment.SetEnvironmentVariable("DurableTasks__TableName", $"TestIntegration{Guid.NewGuid():N}");

        _factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
        });
    }

    private McpClient CreatedClient { get; set; } = null!;

    private async Task<McpClient> ConnectAsync(string clientName)
    {
        var httpClient = _factory!.CreateClient();
        var transport = new HttpClientTransport(
            new HttpClientTransportOptions { Endpoint = new Uri(httpClient.BaseAddress!, "/") },
            httpClient);

        return await McpClient.CreateAsync(
            transport,
            new McpClientOptions { ClientInfo = new Implementation { Name = clientName, Version = "1.0.0" } });
    }

    [SkippableFact]
    public async Task Initialize_NegotiatesTasksExtensionCapability()
    {
        Skip.IfNot(_tableFixture.IsAvailable, TableStorageFixture.SkipReason);
        await using var client = await ConnectAsync("capability-negotiation-test");

        // A successful McpClient.CreateAsync means the initialize handshake completed. The server's
        // negotiated protocol version drives whether WithTasks()/DurableTaskCallToolFilter treat this
        // client as task-capable; confirm the SDK's own IsJuly2026OrLaterProtocol gate (mirrored locally
        // as TaskProtocolGate) agrees the negotiated version supports the Tasks extension.
        Assert.True(McpTasksApp.Server.Tasks.TaskProtocolGate.SupportsTasksExtension(client.NegotiatedProtocolVersion));
    }

    [SkippableFact]
    public async Task ListTools_ExposesEchoAndComplianceReportTools()
    {
        Skip.IfNot(_tableFixture.IsAvailable, TableStorageFixture.SkipReason);
        await using var client = await ConnectAsync("list-tools-test");

        var tools = await client.ListToolsAsync();

        Assert.Contains(tools, t => t.Name == "echo");
        Assert.Contains(tools, t => t.Name == "generate_compliance_report");
    }

    [SkippableFact]
    public async Task CallTool_Echo_ExecutesSynchronously_UnaffectedByDurabilityPlumbing()
    {
        Skip.IfNot(_tableFixture.IsAvailable, TableStorageFixture.SkipReason);
        await using var client = await ConnectAsync("echo-test");

        var result = await client.CallToolAsync("echo", new Dictionary<string, object?> { ["message"] = "hello" });

        var text = result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text;
        Assert.Equal("echo: hello", text);
    }

    [SkippableFact]
    public async Task GetTask_UnknownTaskId_ThrowsOrReturnsNotFound()
    {
        // Confirms tasks/get is actually wired up and reachable end-to-end (not just the store in
        // isolation): an unknown task id must not silently succeed.
        Skip.IfNot(_tableFixture.IsAvailable, TableStorageFixture.SkipReason);
        await using var client = await ConnectAsync("tasks-get-test");

        await Assert.ThrowsAnyAsync<Exception>(async () => await client.GetTaskAsync(Guid.NewGuid().ToString("N")));
    }

    public void Dispose()
    {
        _factory?.Dispose();
    }
}
