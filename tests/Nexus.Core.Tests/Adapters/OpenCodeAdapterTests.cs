using System.Text.Json.Nodes;
using Nexus.Core.Adapters;

namespace Nexus.Core.Tests.Adapters;

public sealed class OpenCodeAdapterTests : IDisposable
{
    private readonly string _worktree;

    public OpenCodeAdapterTests()
    {
        _worktree = Path.Combine(Path.GetTempPath(), $"nexus-opencode-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_worktree);
    }

    [Fact]
    public async Task WriteMcpConfigAsync_NoExistingFile_CreatesEntry()
    {
        await OpenCodeAdapter.WriteMcpConfigAsync(_worktree, 4096, CancellationToken.None);

        var json = await File.ReadAllTextAsync(Path.Combine(_worktree, "opencode.json"));
        var root = JsonNode.Parse(json)!.AsObject();

        Assert.Equal("remote", root["mcp"]!["nexus"]!["type"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:4096", root["mcp"]!["nexus"]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task WriteMcpConfigAsync_ExistingUnrelatedConfig_PreservesOtherKeys()
    {
        var configPath = Path.Combine(_worktree, "opencode.json");
        await File.WriteAllTextAsync(configPath, """{"theme": "dark", "mcp": {"other-server": {"type": "remote", "url": "http://example.com"}}}""");

        await OpenCodeAdapter.WriteMcpConfigAsync(_worktree, 5000, CancellationToken.None);

        var json = await File.ReadAllTextAsync(configPath);
        var root = JsonNode.Parse(json)!.AsObject();

        Assert.Equal("dark", root["theme"]!.GetValue<string>());
        Assert.Equal("http://example.com", root["mcp"]!["other-server"]!["url"]!.GetValue<string>());
        Assert.Equal("http://127.0.0.1:5000", root["mcp"]!["nexus"]!["url"]!.GetValue<string>());
    }

    [Fact]
    public async Task WriteMcpConfigAsync_CalledTwice_UpdatesPortIdempotently()
    {
        await OpenCodeAdapter.WriteMcpConfigAsync(_worktree, 4096, CancellationToken.None);
        await OpenCodeAdapter.WriteMcpConfigAsync(_worktree, 7000, CancellationToken.None);

        var json = await File.ReadAllTextAsync(Path.Combine(_worktree, "opencode.json"));
        var root = JsonNode.Parse(json)!.AsObject();

        Assert.Equal("http://127.0.0.1:7000", root["mcp"]!["nexus"]!["url"]!.GetValue<string>());
    }

    public void Dispose()
    {
        try { Directory.Delete(_worktree, recursive: true); } catch { }
    }
}
