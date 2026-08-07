using McpTasksApp.Server.Tasks;

namespace McpTasksApp.Server.Tests;

/// <summary>
/// Pure unit tests for the reimplemented Tasks-extension protocol-version gate (see
/// <see cref="TaskProtocolGate"/> for why this exists instead of using the SDK's internal helper).
/// </summary>
public class TaskProtocolGateTests
{
    [Theory]
    [InlineData("2026-07-28", true)]   // exact introduction version
    [InlineData("2026-08-15", true)]   // later date, same year
    [InlineData("2027-01-01", true)]   // later year
    [InlineData("2026-07-27", false)]  // one day before introduction
    [InlineData("2025-11-05", false)]  // pre-Tasks protocol version
    [InlineData("2024-11-05", false)]  // much older protocol version
    public void SupportsTasksExtension_ComparesOrdinally(string protocolVersion, bool expected)
    {
        Assert.Equal(expected, TaskProtocolGate.SupportsTasksExtension(protocolVersion));
    }

    [Fact]
    public void SupportsTasksExtension_NullVersion_ReturnsFalse()
    {
        Assert.False(TaskProtocolGate.SupportsTasksExtension(null));
    }
}
