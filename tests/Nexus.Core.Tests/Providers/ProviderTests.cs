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
        static string[] Share(int count, int limit, params (string, string?)[] taken) =>
            BestModel.Share(BestModel.Ranked(true, []), taken, count, limit).Select(m => m.Model).ToArray();
        Assert.Equal(["opus", "opus", "sonnet", "haiku", "sonnet"], Share(5, 2)); // nothing but Claude Code: over the limit, but spread
        Assert.Equal(["opus", "sonnet", "haiku", "opus", "sonnet"], Share(5, 1)); // more roles than models
        Assert.Equal(["sonnet", "haiku"], Share(2, 1, ("claude", null))); // chosen by hand, or by Claude Code itself
        Assert.Empty(BestModel.Share([], [], 3, 2));

        // All of Claude Code is one account: over the limit the others go first, whichever Claude models are in use
        var mixed = BestModel.Ranked(true, [P("moonshotai", "kimi-k3.1-pro"), P("deepseek", "deepseek-flash")]);
        string[] Agents(int count, int limit, params (string, string?)[] taken) => BestModel.Share(mixed, taken, count, limit).Select(m => m.Agent).ToArray();
        Assert.Equal(2, Agents(5, 2).Count(a => a == "claude"));
        Assert.Equal(1, Agents(3, 1).Count(a => a == "claude"));
        Assert.DoesNotContain("claude", Agents(3, 2, ("claude", "haiku"), ("claude", "sonnet")));

        // One model from two places, and its faster edition, is still one model
        var ranked = BestModel.Ranked(true, [P("mine", "Anthropic/Claude-Opus-5.6:free"), P("moonshotai", "kimi-k3.1-pro-highspeed", "kimi-k3.1-pro")]);
        Assert.Equal(4, ranked.Count);
        Assert.Contains(ranked, m => m.Model == "kimi-k3.1-pro");
    }

    [Theory]
    [InlineData("ollama", null, true)]
    [InlineData("mine", "http://192.168.1.20:8000/v1", true)]
    [InlineData("mine", "http://[::1]:8000/v1", true)]
    [InlineData("mine", "http://gpu-box:8000/v1", true)]
    [InlineData("mine", "http://gpu.lan:8000/v1", true)]
    [InlineData("mine", "https://home.example/v1", true)] // a public name for a machine at home
    [InlineData("mine", "https://gone.example/v1", null)] // can't tell
    [InlineData("mine", "https://both.example/v1", null)]
    [InlineData("mine", "not an address", null)]
    [InlineData("mine", "https://api.example.com/v1", false)]
    [InlineData("deepseek", null, false)]
    public void A_model_on_the_users_own_computer_is_known_as_such(string id, string? url, bool? local)
    {
        foreach (var unknown in new[] { true, false })
            Assert.Equal(local ?? unknown, (P(id) with { BaseUrl = url }).IsLocal(unknown, host => host switch
        {
            "home.example" => [System.Net.IPAddress.Parse("192.168.1.9")],
            "gone.example" => [],
            "both.example" => [System.Net.IPAddress.Parse("192.168.1.9"), System.Net.IPAddress.Parse("93.184.215.14")],
            _ => [System.Net.IPAddress.Parse("93.184.215.14")],
        }));
    }

    [Fact]
    public void A_silent_model_is_followed_by_the_next_one_and_then_by_another_provider()
    {
        var ranked = BestModel.Ranked(true, [P("moonshotai", "kimi-k3.1-pro"), P("deepseek", "deepseek-flash")]);
        var next = BestModel.Next(ranked, "claude", "haiku");
        Assert.Equal(3, next.Count);
        Assert.NotEqual("claude", next[0].Agent); // the account may be used up, not just the model
        Assert.Contains(next, m => m.Agent == "api:deepseek");
        Assert.Contains(next, m => m.Agent == "api:moonshotai");
        Assert.DoesNotContain(BestModel.Next(ranked, "claude", null), m => m.Model == "opus"); // what Claude Code uses without a choice
        Assert.Equal("sonnet", BestModel.Next(BestModel.Ranked(true, []), "claude", "opus")[0].Model);
        Assert.Equal("haiku", BestModel.Next(BestModel.Ranked(true, []), "claude", "sonnet")[0].Model); // weaker before stronger
        // Claude Code only when nobody else is left, however strong it is
        Assert.Equal([false, true], BestModel.Next(ranked, "api:moonshotai", "kimi-k3.1-pro").Select(m => m.Agent == "claude"));
    }

    [Theory]
    [InlineData("opencode", "1.19.6\n", true)]
    [InlineData("opencode", "opencode v2.6.7", false)]
    [InlineData("claude", "2.1.0 (Claude Code)", true)]
    public void Only_an_OpenCode_that_NEXUS_can_drive_counts_as_installed(string id, string says, bool usable) =>
        Assert.Equal(usable, Nexus.Core.Adapters.AgentCatalog.WrongVersion(Nexus.Core.Adapters.AgentCatalog.Get(id), says) is null);

    [Theory]
    [InlineData("odd.shaped.key.1", "")]
    [InlineData("sk-" + "abcdefghijklmnopqrstuvwxyz.the-rest", "")] // only its start has a usual shape
    [InlineData("odd.shaped.key.1.longer", "odd.shaped.key.1")]
    public void A_key_that_a_provider_quotes_is_not_passed_on(string key, string other) =>
        Assert.Equal("401: [key removed] is wrong", Nexus.Core.Adapters.CliWorkerRunner.WithoutKeys($"401: {key} is wrong", [other, key]));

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
