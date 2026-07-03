using Nexus.Core.Adapters;

namespace Nexus.Core.Tests.Adapters;

public sealed class WorkerReportBridgeTests
{
    [Fact]
    public async Task WaitForReportAsync_CompletedByComplete_ReturnsResult()
    {
        var bridge = new WorkerReportBridge();
        var waitTask = bridge.WaitForReportAsync("auth", CancellationToken.None);

        var expected = new AgentRunResult("auth", true, null, "stdout", null);
        bridge.Complete("auth", expected);

        var result = await waitTask;
        Assert.Equal(expected, result);
    }

    [Fact]
    public async Task Complete_BeforeWait_StillDelivers()
    {
        var bridge = new WorkerReportBridge();
        var expected = new AgentRunResult("auth", false, null, "", "boom");

        bridge.Complete("auth", expected);
        var result = await bridge.WaitForReportAsync("auth", CancellationToken.None);

        Assert.Equal(expected, result);
    }

    [Fact]
    public void Register_ThenGetContext_ReturnsRegisteredContext()
    {
        var bridge = new WorkerReportBridge();
        var context = new TaskExecutionContext("auth", "/wt/auth", "abc123", ["src/auth/**"]);

        bridge.Register(context);

        Assert.Equal(context, bridge.GetContext("auth"));
    }

    [Fact]
    public void GetContext_Unregistered_ReturnsNull()
    {
        var bridge = new WorkerReportBridge();

        Assert.Null(bridge.GetContext("nonexistent"));
    }

    [Fact]
    public async Task Complete_RemovesContext()
    {
        var bridge = new WorkerReportBridge();
        bridge.Register(new TaskExecutionContext("auth", "/wt/auth", "abc123", ["src/auth/**"]));

        bridge.Complete("auth", new AgentRunResult("auth", true, null, "", null));
        await bridge.WaitForReportAsync("auth", CancellationToken.None);

        Assert.Null(bridge.GetContext("auth"));
    }

    [Fact]
    public async Task WaitForReportAsync_Cancelled_ThrowsOperationCanceled()
    {
        var bridge = new WorkerReportBridge();
        using var cts = new CancellationTokenSource();
        var waitTask = bridge.WaitForReportAsync("auth", cts.Token);

        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitTask);
    }
}
