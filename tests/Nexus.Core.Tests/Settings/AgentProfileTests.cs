using Nexus.Core.Settings;

namespace Nexus.Core.Tests.Settings;

public sealed class AgentProfileTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("nexus-profile-").FullName;
    public void Dispose() => Directory.Delete(_dir, recursive: true);

    private string Write(string yaml)
    {
        var path = AgentProfile.PathFor(_dir, "opencode");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, yaml);
        return path;
    }

    [Fact]
    public void Load_ValidProfile_OverridesSettingsAndSetsScopeLimit()
    {
        var path = Write("""
            source_type: cli
            model: m1
            fallback_models: [m2, m3]
            scope:
              owns: ["src/**"]
            """);

        var (profile, error) = AgentProfile.Load(path);
        var s = new NexusSettings { WorkerModel = "global", FallbackModels = ["g2"] }.WithProfile(profile);

        Assert.Null(error);
        Assert.Equal("m1", s.WorkerModel);
        Assert.Equal(["m2", "m3"], s.FallbackModels);
        Assert.Equal(["src/**"], s.ScopeLimit);
    }

    [Fact]
    public void Load_PartialProfile_KeepsGlobalValues()
    {
        var (profile, _) = AgentProfile.Load(Write("model: m1"));
        var s = new NexusSettings { WorkerModel = "global", FallbackModels = ["g2"] }.WithProfile(profile);

        Assert.Equal("m1", s.WorkerModel);
        Assert.Equal(["g2"], s.FallbackModels);
        Assert.Empty(s.ScopeLimit);
    }

    [Fact]
    public void Load_MissingFile_IsNotAnError() =>
        Assert.Equal((null, null), AgentProfile.Load(Path.Combine(_dir, "nope.yaml")));

    [Theory]
    [InlineData("source_type: api")]          // UC-11 not supported
    [InlineData("modle: typo")]               // unknown key must not be ignored
    [InlineData("model: [unclosed")]          // malformed YAML
    [InlineData("fallback_models: ['']")]
    public void Load_BadProfile_ReturnsError(string yaml)
    {
        var (profile, error) = AgentProfile.Load(Write(yaml));
        Assert.Null(profile);
        Assert.NotNull(error);
    }

    [Fact]
    public void SampleProfilesInRepo_AreValid()
    {
        var repo = AppContext.BaseDirectory;
        while (!Directory.Exists(Path.Combine(repo, "profiles"))) repo = Path.GetDirectoryName(repo)!;
        foreach (var f in Directory.GetFiles(Path.Combine(repo, "profiles"), "*.yaml"))
            Assert.Null(AgentProfile.Load(f).Error);
    }
}
