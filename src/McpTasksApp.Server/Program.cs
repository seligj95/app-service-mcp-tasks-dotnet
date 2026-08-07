using Azure.Data.Tables;
using Azure.Identity;
using Azure.Messaging.ServiceBus;
using Azure.Monitor.OpenTelemetry.AspNetCore;
using OpenTelemetry.Metrics;
using Microsoft.Extensions.Logging.Abstractions;
using McpTasksApp.Server.Tasks;
using McpTasksApp.Server.Tools;
using ModelContextProtocol.Extensions.Tasks;

var builder = WebApplication.CreateBuilder(args);

// ---------------------------------------------------------------------------------------------
// Durable task options: queue/table names, concurrency, TTL. Endpoints come from configuration
// (azd/App Service app settings in production; user-secrets or an Azurite connection string for
// local dev). See appsettings.json / README "Local development" for the exact keys.
// ---------------------------------------------------------------------------------------------
builder.Services.Configure<DurableTaskOptions>(builder.Configuration.GetSection(DurableTaskOptions.SectionName));
var durableOptions = builder.Configuration.GetSection(DurableTaskOptions.SectionName).Get<DurableTaskOptions>()
    ?? new DurableTaskOptions();

var storageConnectionString = builder.Configuration["DurableTasks:StorageConnectionString"];
var serviceBusConnectionString = builder.Configuration["DurableTasks:ServiceBusConnectionString"];

// Azure Table Storage client: managed identity in Azure, connection string (e.g. Azurite) locally.
TableServiceClient tableServiceClient = !string.IsNullOrEmpty(storageConnectionString)
    ? new TableServiceClient(storageConnectionString)
    : !string.IsNullOrEmpty(durableOptions.StorageTableEndpoint)
        ? new TableServiceClient(new Uri(durableOptions.StorageTableEndpoint), new DefaultAzureCredential())
        : throw new InvalidOperationException(
            "Configure either 'DurableTasks:StorageConnectionString' (local dev, e.g. Azurite) or " +
            "'DurableTasks:StorageTableEndpoint' (Azure, used with managed identity).");
builder.Services.AddSingleton(tableServiceClient);

// Azure Service Bus client: managed identity in Azure, connection string locally.
ServiceBusClient serviceBusClient = !string.IsNullOrEmpty(serviceBusConnectionString)
    ? new ServiceBusClient(serviceBusConnectionString)
    : !string.IsNullOrEmpty(durableOptions.ServiceBusNamespace)
        ? new ServiceBusClient(durableOptions.ServiceBusNamespace, new DefaultAzureCredential())
        : throw new InvalidOperationException(
            "Configure either 'DurableTasks:ServiceBusConnectionString' (local dev) or " +
            "'DurableTasks:ServiceBusNamespace' (Azure, used with managed identity).");
builder.Services.AddSingleton(serviceBusClient);

// The durable, DI-resolved task store instance: used by ServiceBusTaskWorker and the dispatch
// filter, with a fully DI-wired logger (Application Insights/OpenTelemetry export included once
// configured below).
builder.Services.AddSingleton(sp => new AzureTableMcpTaskStore(
    sp.GetRequiredService<TableServiceClient>(),
    sp.GetRequiredService<ILogger<AzureTableMcpTaskStore>>(),
    durableOptions.TableName));

builder.Services.AddSingleton<ServiceBusTaskDispatcher>();
builder.Services.AddHostedService<ServiceBusTaskWorker>();

// Durable tools available to both the synchronous fallback path ([McpServerTool] discovery below)
// and the Service Bus worker (resolved here as IDurableTool).
builder.Services.AddSingleton<ComplianceReportTool>();
builder.Services.AddSingleton<IDurableTool>(sp => sp.GetRequiredService<ComplianceReportTool>());

// ---------------------------------------------------------------------------------------------
// Observability: Application Insights via OpenTelemetry. UseAzureMonitor() throws
// InvalidOperationException as soon as anything is exported if no connection string is configured
// (it does NOT no-op), so it's only wired in when one is actually present - i.e. in Azure (App
// Service app setting, populated by azd/Bicep) or when a developer opts in locally via user-secrets
// / an environment variable. Runtime instrumentation (GC, thread pool, etc.) is still useful with
// just the OTLP/console exporters during local dev, so it's added unconditionally.
// ---------------------------------------------------------------------------------------------
var appInsightsConnectionString = builder.Configuration["APPLICATIONINSIGHTS_CONNECTION_STRING"];
var openTelemetryBuilder = builder.Services.AddOpenTelemetry()
    .WithMetrics(metrics => metrics.AddRuntimeInstrumentation());
if (!string.IsNullOrEmpty(appInsightsConnectionString))
{
    openTelemetryBuilder.UseAzureMonitor();
}

// ---------------------------------------------------------------------------------------------
// MCP server: HTTP transport (Stateless, matching clientAffinityEnabled=false), the durable
// dispatch filter (registered *before* WithTasks so it runs outermost and can short-circuit
// before WithTasks' own in-process Task.Run dispatch ever executes), WithTasks itself for
// capability advertisement plus durable tasks/get|update|cancel handlers, and tool discovery.
//
// .WithTasks(store, ...) requires a *live instance* up front (there is no DI-deferred overload -
// verified by decompiling ModelContextProtocol.Extensions.Tasks 2.1.0). Building the app's real
// AzureTableMcpTaskStore singleton this early would require resolving it from an incomplete
// service provider, so instead this constructs a second, functionally-equivalent instance backed
// by the exact same Azure Table (the store holds no in-memory state - every operation is a direct
// Table Storage read/write), using NullLogger so it doesn't duplicate log volume. All
// operationally interesting logging (dispatch, execution, completion, retries) instead flows
// through ServiceBusTaskWorker and DurableTaskCallToolFilter, which both use normal, fully
// DI-wired loggers that do reach Application Insights.
// ---------------------------------------------------------------------------------------------
var tasksHandlerStore = new AzureTableMcpTaskStore(
    tableServiceClient,
    NullLogger<AzureTableMcpTaskStore>.Instance,
    durableOptions.TableName);

builder.Services
    .AddMcpServer(options =>
    {
        options.ServerInfo = new() { Name = "mcp-tasks-app-service-sample", Version = "1.0.0" };
    })
    .WithHttpTransport(httpOptions => httpOptions.Stateless = true)
    .WithDurableTaskDispatch()
    .WithTasks(tasksHandlerStore, opts =>
    {
        // Neutralizes WithTasks()'s own in-process Task.Run dispatch: forcing Synchronous means
        // its call-tool filter always falls through to `next()`. Durable dispatch happens earlier
        // in the chain via WithDurableTaskDispatch(); WithTasks() is only relied on here for
        // capability negotiation and the tasks/get, tasks/update, and tasks/cancel handlers.
        opts.ExecutionModeSelector = _ => McpTaskExecutionMode.Synchronous;
    })
    .WithToolsFromAssembly(typeof(EchoTool).Assembly);

var app = builder.Build();

app.MapMcp();

app.Run();

// Exposes the top-level-statement-generated Program class for WebApplicationFactory<Program> in
// tests/McpTasksApp.Server.Tests (top-level statement Program classes are internal by default).
public partial class Program;

