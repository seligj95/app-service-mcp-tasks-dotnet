using System.Text.Json;
using ModelContextProtocol.Client;
using ModelContextProtocol.Extensions.Tasks;
using ModelContextProtocol.Protocol;

// -----------------------------------------------------------------------------------------------
// Companion test/demo harness for the durable MCP Tasks sample. Demonstrates, against a running
// instance of McpTasksApp.Server:
//
//   1. Capability negotiation + synchronous fallback (a client that never opts into the Tasks
//      extension gets a normal, blocking tools/call response).
//   2. Durable dispatch + disconnect/reconnect: creates a task on one connection, disposes that
//      connection entirely (simulating a client crash/network drop), then polls tasks/get from a
//      brand-new connection - proving the task's state lives in Azure Table Storage, not client or
//      server process memory.
//   3. input_required approval, answered from the *reconnected* client, resolved via tasks/update.
//   4. tasks/cancel against an in-flight durable task.
//
// Usage: dotnet run --project src/McpTasksApp.Client -- <server-base-url>
// Defaults to http://localhost:5269 (the server's default local dev URL).
// -----------------------------------------------------------------------------------------------

const string ComplianceReportToolName = "generate_compliance_report";

var baseUrl = args.Length > 0 ? args[0] : "http://localhost:5269";
var endpoint = new Uri(new Uri(baseUrl), "/");

Console.WriteLine($"McpTasksApp durability harness targeting {endpoint}");
Console.WriteLine();

await RunSynchronousFallbackScenarioAsync();
Console.WriteLine();

await RunDisconnectReconnectApprovalScenarioAsync();
Console.WriteLine();

await RunCancelScenarioAsync();

Console.WriteLine();
Console.WriteLine("All scenarios completed.");

// -----------------------------------------------------------------------------------------------
// Scenario 1: synchronous fallback. A plain CallToolAsync (never opting into the Tasks extension)
// gets a normal, blocking tools/call response - the same call the compliance tool serves whether
// or not this sample's durable dispatch plumbing exists at all.
// -----------------------------------------------------------------------------------------------
async Task RunSynchronousFallbackScenarioAsync()
{
    Console.WriteLine("=== Scenario 1: synchronous fallback (no Tasks capability opt-in) ===");
    await using var client = await ConnectAsync("sync-fallback-client");

    var sw = System.Diagnostics.Stopwatch.StartNew();
    var result = await client.CallToolAsync(
        ComplianceReportToolName,
        new Dictionary<string, object?> { ["scopeName"] = "contoso-demo-rg", ["requireApproval"] = false });
    sw.Stop();

    Console.WriteLine($"Blocked for {sw.Elapsed.TotalSeconds:F1}s and received an immediate CallToolResult (no task handle).");
    Console.WriteLine(FirstTextBlock(result));
}

// -----------------------------------------------------------------------------------------------
// Scenario 2: the durability centerpiece. ClientA creates a durable task then is disposed
// entirely; ClientB (a fresh connection, standing in for a different App Service instance or a
// reconnect after a dropped connection) polls the same task to completion and answers the
// approval gate along the way.
// -----------------------------------------------------------------------------------------------
async Task RunDisconnectReconnectApprovalScenarioAsync()
{
    Console.WriteLine("=== Scenario 2: durable dispatch, disconnect/reconnect, and input_required approval ===");

    string taskId;
    await using (var clientA = await ConnectAsync("durable-client-a"))
    {
        var requestParams = new CallToolRequestParams
        {
            Name = ComplianceReportToolName,
            Arguments = new Dictionary<string, JsonElement>
            {
                ["scopeName"] = JsonSerializer.SerializeToElement("contoso-demo-rg"),
                ["requireApproval"] = JsonSerializer.SerializeToElement(true),
            },
        };

        var resultOrTask = await clientA.CallToolAsTaskAsync(requestParams);
        if (!resultOrTask.IsTask)
        {
            Console.WriteLine("Server returned an immediate result instead of a task; is the Tasks capability negotiated? Skipping the rest of this scenario.");
            return;
        }

        taskId = resultOrTask.TaskCreated!.TaskId;
        Console.WriteLine($"Created durable task '{taskId}' on connection A (status: {resultOrTask.TaskCreated.Status}).");
        Console.WriteLine("Disposing connection A now - simulating a client crash / dropped network connection.");
    }

    Console.WriteLine("Connection A disposed. Waiting briefly before reconnecting as a completely new client...");
    await Task.Delay(TimeSpan.FromSeconds(2));

    await using var clientB = await ConnectAsync("durable-client-b");
    Console.WriteLine("Connection B established. Polling tasks/get for the task created on connection A.");

    var resolvedApproval = false;
    while (true)
    {
        var taskResult = await clientB.GetTaskAsync(taskId);
        Console.WriteLine($"  [{DateTimeOffset.Now:T}] status={taskResult.Status} statusMessage=\"{taskResult.StatusMessage}\"");

        if (taskResult is InputRequiredTaskResult inputRequired && !resolvedApproval)
        {
            resolvedApproval = true;
            Console.WriteLine("  Task requires approval - resolving via connection B's ElicitationHandler and tasks/update.");
            var responses = await clientB.ResolveInputRequestsAsync(inputRequired.InputRequests ?? new Dictionary<string, InputRequest>(), CancellationToken.None);
            await clientB.UpdateTaskAsync(new UpdateTaskRequestParams { TaskId = taskId, InputResponses = responses });
            continue;
        }

        if (taskResult is CompletedTaskResult completed)
        {
            Console.WriteLine("  Task completed. Result:");
            Console.WriteLine("  " + completed.Result.GetRawText());
            break;
        }

        if (taskResult is FailedTaskResult failed)
        {
            Console.WriteLine("  Task failed: " + failed.Error.GetRawText());
            break;
        }

        if (taskResult is CancelledTaskResult)
        {
            Console.WriteLine("  Task was cancelled.");
            break;
        }

        await Task.Delay(TimeSpan.FromMilliseconds(taskResult.PollIntervalMs ?? 2000));
    }
}

// -----------------------------------------------------------------------------------------------
// Scenario 3: tasks/cancel against an in-flight durable task, demonstrating cooperative
// cancellation observed by the Service Bus worker regardless of which instance is executing it.
// -----------------------------------------------------------------------------------------------
async Task RunCancelScenarioAsync()
{
    Console.WriteLine("=== Scenario 3: tasks/cancel ===");
    await using var client = await ConnectAsync("cancel-client");

    var requestParams = new CallToolRequestParams
    {
        Name = ComplianceReportToolName,
        Arguments = new Dictionary<string, JsonElement>
        {
            ["scopeName"] = JsonSerializer.SerializeToElement("contoso-demo-rg"),
            ["requireApproval"] = JsonSerializer.SerializeToElement(false),
        },
    };

    var resultOrTask = await client.CallToolAsTaskAsync(requestParams);
    if (!resultOrTask.IsTask)
    {
        Console.WriteLine("Server returned an immediate result instead of a task; skipping cancellation demo.");
        return;
    }

    var taskId = resultOrTask.TaskCreated!.TaskId;
    Console.WriteLine($"Created durable task '{taskId}'. Waiting a moment so the worker has picked it up, then cancelling...");
    await Task.Delay(TimeSpan.FromSeconds(3));

    await client.CancelTaskAsync(taskId);
    Console.WriteLine("tasks/cancel sent. Polling until the worker observes it and the task reaches a terminal state...");

    for (var i = 0; i < 30; i++)
    {
        var taskResult = await client.GetTaskAsync(taskId);
        Console.WriteLine($"  [{DateTimeOffset.Now:T}] status={taskResult.Status}");
        if (taskResult.Status is McpTaskStatus.Cancelled or McpTaskStatus.Completed or McpTaskStatus.Failed)
        {
            break;
        }

        await Task.Delay(TimeSpan.FromSeconds(2));
    }
}

async Task<McpClient> ConnectAsync(string clientName)
{
    var transport = new HttpClientTransport(new HttpClientTransportOptions
    {
        Endpoint = endpoint,
    });

    return await McpClient.CreateAsync(
        transport,
        new McpClientOptions
        {
            ClientInfo = new Implementation { Name = clientName, Version = "1.0.0" },
            Handlers = new McpClientHandlers
            {
                // Auto-approves the compliance tool's input_required approval gate for this demo.
                // A real client would surface this to a human (or a policy engine) instead.
                ElicitationHandler = (_, _) => ValueTask.FromResult(new ElicitResult
                {
                    Action = "accept",
                    Content = new Dictionary<string, JsonElement> { ["approved"] = JsonSerializer.SerializeToElement(true) },
                }),
            },
        });
}

static string FirstTextBlock(CallToolResult result)
    => result.Content.OfType<TextContentBlock>().FirstOrDefault()?.Text ?? "(no text content)";
