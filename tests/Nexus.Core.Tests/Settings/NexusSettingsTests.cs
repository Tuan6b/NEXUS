using Nexus.Core.Settings;

namespace Nexus.Core.Tests.Settings;

public sealed class NexusSettingsTests
{
    [Fact]
    public void Validate_RejectsOutOfRangeAndUnknownValues()
    {
        var errors = new NexusSettings { MaxConcurrent = 0, MaxRetries = 11, WorkerAdapter = "agy" }.Validate();
        Assert.Equal(3, errors.Count);
        Assert.Empty(new NexusSettings().Validate());
    }

    [Fact]
    public void CoordinatorModelWarning_OnlyBelowRecommendedTier()
    {
        Assert.Null(new NexusSettings().CoordinatorModelWarning());
        Assert.Null(new NexusSettings { CoordinatorModel = "claude-opus-5-5" }.CoordinatorModelWarning());
        Assert.NotNull(new NexusSettings { CoordinatorModel = "claude-haiku-5-5" }.CoordinatorModelWarning());
    }

    [Fact]
    public async Task SaveThenLoad_RoundTrips_CorruptFileFallsBackToDefaults()
    {
        var path = Path.Combine(Path.GetTempPath(), $"nexus-settings-{Guid.NewGuid():N}.json");
        try
        {
            var saved = new NexusSettings { MaxConcurrent = 2, FallbackModels = ["a", "b"] };
            await saved.SaveAsync(path);
            var loaded = NexusSettings.Load(path);
            Assert.Equal(2, loaded.MaxConcurrent);
            Assert.Equal(["a", "b"], loaded.FallbackModels);

            await File.WriteAllTextAsync(path, "{ not json");
            Assert.Equal(5, NexusSettings.Load(path).MaxConcurrent);
        }
        finally { File.Delete(path); }
    }
}
