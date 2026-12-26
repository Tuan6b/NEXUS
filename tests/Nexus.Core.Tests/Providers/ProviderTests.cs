using Nexus.Core.Providers;

namespace Nexus.Core.Tests.Providers;

public class ProviderTests
{
    [Fact]
    public void Catalogue_loads_with_unique_ids_and_a_way_to_connect_each()
    {
        var all = ProviderCatalog.All;
        Assert.True(all.Count > 300);
        Assert.Equal(all.Count, all.Select(p => p.Id).Distinct().Count());
        Assert.All(all, p => Assert.True(p.Models.Length > 0 || p.Api is not null, p.Id));
        Assert.Contains(all, p => p.Id == "ollama" && p.Env.Length == 0);
    }

    [Fact]
    public void Auto_picks_the_strongest_model_that_can_be_used()
    {
        static ConnectedProvider P(string id, params string[] models) => new() { Id = id, Models = models };
        Assert.Equal(("claude", "opus"), BestModel.Pick(true, []));
        Assert.Equal(("claude", "opus"), BestModel.Pick(true, [P("deepseek", "deepseek-flash"), P("groq", "openai/gpt-oss-20b")]));
        Assert.Equal(("api:openai", "gpt-6.3-astra"), BestModel.Pick(true, [P("openai", "gpt-6-luna", "gpt-6.3-astra", "gpt-6.3-astra-healthcare")]));
        // Not the faster version at twice the price, nor the older one
        Assert.Equal(("api:moonshotai", "kimi-k3.1-pro"), BestModel.Pick(false, [P("moonshotai", "kimi-k2.6", "kimi-k3.1-pro-highspeed", "kimi-k3.1-pro")]));
        // A server of the user's own, with its own spelling
        Assert.Equal(("api:mine", "Anthropic/Claude-Opus-5.6:free"), BestModel.Pick(false, [P("mine", "my-model", "claude-haiku-5-5", "Anthropic/Claude-Opus-5.6:free")]));
        Assert.Null(BestModel.Pick(false, [P("mine", "my-model")]));
        Assert.Null(BestModel.Pick(false, []));
    }

    [Fact]
    public void Known_provider_only_needs_its_key_and_custom_one_is_described_fully()
    {
        var known = new ConnectedProvider { Id = "deepseek", Env = ["DEEPSEEK_API_KEY"] }.ToOpenCode();
        Assert.Null(known["npm"]);
        var custom = new ConnectedProvider { Id = "x", Name = "X", Custom = true, BaseUrl = "http://h/v1", Models = ["a", "b"] }.ToOpenCode();
        Assert.Equal("http://h/v1", (string?)custom["options"]!["baseURL"]);
        Assert.Equal(2, custom["models"]!.AsObject().Count);
    }

    [Fact]
    public void Keys_round_trip_through_windows_credential_manager()
    {
        if (!OperatingSystem.IsWindows()) return;
        var store = new WindowsCredentialStore("NEXUS-test-" + Guid.NewGuid().ToString("N"));
        Assert.Null(store.Get("p", "K"));
        try
        {
            store.Set("p", "K", "sk-ключ-1");
            Assert.Equal("sk-ключ-1", store.Get("p", "K"));
        }
        finally { store.Delete("p", "K"); }
        Assert.Null(store.Get("p", "K"));
    }
}
