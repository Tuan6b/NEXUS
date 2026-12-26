using System.Text.RegularExpressions;
using Nexus.Core.Workspace;

namespace Nexus.Core.Providers;

// "Auto": the strongest model among those the user can use now. There is no neutral measure of
// strength, so this goes by what the maker charges for it (makers price their strongest highest)
// and by how new it is. A model the catalog doesn't know is never picked.
public static class BestModel
{
    // What the message box offers for Claude Code; it turns each into the newest of its kind that it knows.
    public static readonly string[] Claude = ["opus", "sonnet", "haiku"];

    private const RegexOptions Rx = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly Regex Faster = new("highspeed|fast|turbo|priority", Rx); // the same model at a higher price
    private static readonly Regex Special = new("healthcare|legal|guard|vision|image|audio|live|translate|research|search|robotics|computer-use|tts|ocr", Rx);

    private static readonly Lazy<Dictionary<string, double>> ByName = new(() => ProviderCatalog.All.SelectMany(p => p.Models)
        .Select(m => (Name: Plain(m.Id), Rank: Rank(m))).Where(m => m.Rank is not null)
        .GroupBy(m => m.Name).ToDictionary(g => g.Key, g => g.Max(m => m.Rank!.Value)));

    // "anthropic/claude-opus-5.6:free" → "claude-opus-5-6": resellers and local servers spell it their way.
    private static string Plain(string id) => id[(id.LastIndexOf('/') + 1)..].Split(':')[0].Replace('.', '-').ToLowerInvariant();

    // Twice the price is worth as much as four months. Above $50 a price buys patience, not a better model.
    internal static double? Rank(CatalogModel m) => m.Price <= 0 || m.Released <= 0 ? null
        : Math.Log2(Math.Min(m.Price, 50)) + (m.Released / 100 * 12 + m.Released % 100) / 4.0
            - (Faster.IsMatch(m.Id) ? 1.5 : 0) - (Special.IsMatch(m.Id) ? 3 : 0);

    public static double? Rank(string provider, string model) =>
        ProviderCatalog.Find(provider)?.Models.FirstOrDefault(m => m.Id == model) is { } known && Rank(known) is { } rank ? rank
        : ByName.Value.TryGetValue(Plain(model), out var r) ? r : null;

    // null = none of them is known.
    public static (string Agent, string Model)? Pick(bool claude, IEnumerable<ConnectedProvider> providers)
    {
        var cli = Claude.Where(_ => claude).Select(kind => (Agent: "claude", Model: kind, Rank: ProviderCatalog.Find("anthropic")?.Models
            .Where(m => m.Id.StartsWith($"claude-{kind}-", StringComparison.Ordinal)).Max(Rank)));
        var api = providers.SelectMany(p => p.Models.Select(m => (Agent: AgentRef.ApiPrefix + p.Id, Model: m, Rank: Rank(p.Id, m))));
        return cli.Concat(api).Where(c => c.Rank is not null).OrderByDescending(c => c.Rank).Select(c => ((string, string)?)(c.Agent, c.Model)).FirstOrDefault();
    }
}
