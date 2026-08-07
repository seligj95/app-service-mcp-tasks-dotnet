using Azure.Data.Tables;

namespace McpTasksApp.Server.Tests;

/// <summary>
/// Shared Azure Table Storage connectivity for <see cref="AzureTableMcpTaskStoreTests"/>. Points at
/// Azurite by default (matching <c>appsettings.Development.json</c>'s
/// <c>DurableTasks:StorageConnectionString</c>); override via the <c>AZURITE_CONNECTION_STRING</c>
/// environment variable to point at a different Table endpoint (e.g. a real dev storage account).
/// </summary>
/// <remarks>
/// Rather than failing the whole test run when no Table endpoint is reachable (e.g. a fresh clone
/// without Azurite installed/running), <see cref="IsAvailable"/> lets each test <c>Skip.IfNot</c> so
/// `dotnet test` still succeeds - a connectivity probe, not a mock, since exercising the real Azure Data
/// Tables SDK against a real emulator is the point of these tests. Start Azurite locally with:
/// <c>azurite --silent --location /tmp/azurite-data</c> (see README "Local development").
/// </remarks>
public sealed class TableStorageFixture
{
    public const string SkipReason = "Azurite (or another Table Storage endpoint) is not reachable. " +
        "Start it with 'azurite --silent --location /tmp/azurite-data' or set AZURITE_CONNECTION_STRING, then re-run.";

    public TableServiceClient TableServiceClient { get; }

    public bool IsAvailable { get; }

    public TableStorageFixture()
    {
        var connectionString = Environment.GetEnvironmentVariable("AZURITE_CONNECTION_STRING")
            ?? "UseDevelopmentStorage=true";

        TableServiceClient = new TableServiceClient(connectionString);
        IsAvailable = ProbeConnectivity();
    }

    private bool ProbeConnectivity()
    {
        try
        {
            // A cheap call that requires an actual round trip to the table endpoint (listing tables),
            // without requiring any particular table to already exist.
            _ = TableServiceClient.Query(maxPerPage: 1).FirstOrDefault();
            return true;
        }
        catch
        {
            return false;
        }
    }
}
