using System.Runtime.CompilerServices;

// Exposes internal members (e.g. ServiceBusTaskWorker's cancellation-classification helper) to the test
// project so pure decision logic can be unit tested directly without needing a live Service Bus broker.
[assembly: InternalsVisibleTo("McpTasksApp.Server.Tests")]
