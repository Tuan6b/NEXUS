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

    private static ConnectedProvider P(string id, params string[] models) => new() { Id = id, Models = models };

    [Fact]
    public void Roles_share_the_models_and_nobody_gets_more_than_the_limit()
    {
        static string[] Share(int count, int limit, params string[] taken) =>
            BestModel.Share(BestModel.Ranked(true, []), taken, count, limit).Select(m => m.Model).ToArray();
        Assert.Equal(["opus", "opus", "sonnet", "sonnet", "haiku"], Share(5, 2));
        Assert.Equal(["opus", "sonnet", "haiku", "opus", "sonnet"], Share(5, 1)); // more roles than models
        Assert.Equal(["sonnet", "haiku"], Share(2, 1, BestModel.NameOf("claude", null))); // chosen by hand, or by Claude Code itself
        Assert.Empty(BestModel.Share([], [], 3, 2));

        // One model from two places, and its faster edition, is still one model
        var ranked = BestModel.Ranked(true, [P("mine", "Anthropic/Claude-Opus-5.6:free"), P("moonshotai", "kimi-k3.1-pro-highspeed", "kimi-k3.1-pro")]);
        Assert.Equal(4, ranked.Count);
        Assert.Contains(ranked, m => m.Model == "kimi-k3.1-pro");
    }

    [Fact]
    public void A_silent_model_is_followed_by_the_next_one_and_then_by_another_provider()
    {
        var ranked = BestModel.Ranked(true, [P("moonshotai", "kimi-k3.1-pro"), P("deepseek", "deepseek-flash")]);
        var next = BestModel.Next(ranked, "claude", "haiku");
        Assert.Equal(3, next.Count);
        Assert.Contains(next, m => m.Agent == "api:deepseek");
        Assert.Contains(next, m => m.Agent == "api:moonshotai");
        Assert.DoesNotContain(BestModel.Next(ranked, "claude", null), m => m.Model == "opus"); // what Claude Code uses without a choice
        Assert.Equal("sonnet", BestModel.Next(BestModel.Ranked(true, []), "claude", "opus")[0].Model);
        Assert.Equal(["haiku", "opus"], BestModel.Next(BestModel.Ranked(true, []), "claude", "sonnet").Select(m => m.Model)); // weaker before stronger
    }

    [Fact]
    public void Auto_picks_the_strongest_model_that_can_be_used()
    {
        static (string, string)? Pick(bool claude, IEnumerable<ConnectedProvider> from) => BestModel.Ranked(claude, from) is [var m, ..] ? (m.Agent, m.Model) : null;
        Assert.Equal(("claude", "opus"), Pick(true, []));
        Assert.Equal(("claude", "opus"), Pick(true, [P("deepseek", "deepseek-flash"), P("groq", "openai/gpt-oss-20b")]));
        Assert.Equal(("api:openai", "gpt-6.3-astra"), Pick(true, [P("openai", "gpt-6-luna", "gpt-6.3-astra", "gpt-6.3-astra-healthcare")]));
        // Not the faster version at twice the price, nor the older one
        Assert.Equal(("api:moonshotai", "kimi-k3.1-pro"), Pick(false, [P("moonshotai", "kimi-k2.6", "kimi-k3.1-pro-highspeed", "kimi-k3.1-pro")]));
        // A server of the user's own, with its own spelling
        Assert.Equal(("api:mine", "Anthropic/Claude-Opus-5.6:free"), Pick(false, [P("mine", "my-model", "claude-haiku-5-5", "Anthropic/Claude-Opus-5.6:free")]));
        Assert.Null(Pick(false, [P("mine", "my-model")]));
        Assert.Null(Pick(false, []));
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
