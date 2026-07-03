using System.Text.Json;
using Nexus.Core.History;

namespace Nexus.Core.Tests.History;

public sealed class RunHistoryExporterTests : IDisposable
{
    private readonly string _nexusDir;

    public RunHistoryExporterTests()
    {
        _nexusDir = Path.Combine(Path.GetTempPath(), $"nexus-history-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_nexusDir);
    }

    [Fact]
    public async Task WriteAsync_CreatesHistoryDirAndFile()
    {
        var record = MakeRecord("run1");

        await RunHistoryExporter.WriteAsync(_nexusDir, record, CancellationToken.None);

        var historyDir = Path.Combine(_nexusDir, "history");
        Assert.True(Directory.Exists(historyDir));
        Assert.Single(Directory.GetFiles(historyDir, "*.json"));
    }

    [Fact]
    public async Task WriteAsync_FileNameContainsRunIdPrefix()
    {
        var record = MakeRecord("aabbccdd1122334455667788aabbccdd");

        await RunHistoryExporter.WriteAsync(_nexusDir, record, CancellationToken.None);

        var files = Directory.GetFiles(Path.Combine(_nexusDir, "history"), "*.json");
        Assert.Single(files);
        Assert.Contains("aabbccdd", Path.GetFileName(files[0]));
    }

    [Fact]
    public async Task WriteAsync_JsonContainsExpectedFields()
    {
        var record = new RunHistoryRecord(
            RunId: "abc123def456",
            Instruction: "build auth module",
            Modules: ["auth", "booking"],
            StartedAt: new DateTimeOffset(2026, 1, 1, 12, 0, 0, TimeSpan.Zero),
            CompletedAt: new DateTimeOffset(2026, 1, 1, 12, 5, 0, TimeSpan.Zero),
            BaseCommitHash: "deadbeef",
            TaskStatuses: new Dictionary<string, string> { ["auth"] = "Done", ["booking"] = "Failed" });

        await RunHistoryExporter.WriteAsync(_nexusDir, record, CancellationToken.None);

        var file = Directory.GetFiles(Path.Combine(_nexusDir, "history"), "*.json").Single();
        var json = await File.ReadAllTextAsync(file);
        var doc = JsonDocument.Parse(json);

        Assert.Equal("abc123def456", doc.RootElement.GetProperty("run_id").GetString());
        Assert.Equal("build auth module", doc.RootElement.GetProperty("instruction").GetString());
        Assert.Equal(2, doc.RootElement.GetProperty("modules").GetArrayLength());
        Assert.Equal("deadbeef", doc.RootElement.GetProperty("base_commit_hash").GetString());
        Assert.Equal("Done", doc.RootElement.GetProperty("task_statuses").GetProperty("auth").GetString());
        Assert.Equal("Failed", doc.RootElement.GetProperty("task_statuses").GetProperty("booking").GetString());
    }

    [Fact]
    public async Task WriteAsync_NullBaseCommitHash_OmittedFromJson()
    {
        var record = MakeRecord("run1") with { BaseCommitHash = null };

        await RunHistoryExporter.WriteAsync(_nexusDir, record, CancellationToken.None);

        var file = Directory.GetFiles(Path.Combine(_nexusDir, "history"), "*.json").Single();
        var json = await File.ReadAllTextAsync(file);
        var doc = JsonDocument.Parse(json);

        Assert.False(doc.RootElement.TryGetProperty("base_commit_hash", out _));
    }

    [Fact]
    public async Task WriteAsync_TwoRuns_CreatesTwoFiles()
    {
        await RunHistoryExporter.WriteAsync(_nexusDir, MakeRecord("run-" + Guid.NewGuid().ToString("N")), CancellationToken.None);
        await Task.Delay(10); // ensure different timestamp in filename
        await RunHistoryExporter.WriteAsync(_nexusDir, MakeRecord("run-" + Guid.NewGuid().ToString("N")), CancellationToken.None);

        var files = Directory.GetFiles(Path.Combine(_nexusDir, "history"), "*.json");
        Assert.Equal(2, files.Length);
    }

    private static RunHistoryRecord MakeRecord(string runId) => new(
        RunId: runId,
        Instruction: "test instruction",
        Modules: ["auth"],
        StartedAt: DateTimeOffset.UtcNow.AddMinutes(-5),
        CompletedAt: DateTimeOffset.UtcNow,
        BaseCommitHash: "abc123",
        TaskStatuses: new Dictionary<string, string> { ["auth"] = "Done" });

    public void Dispose()
    {
        try { Directory.Delete(_nexusDir, recursive: true); } catch { }
    }
}
