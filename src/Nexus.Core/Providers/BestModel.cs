using System.Text.RegularExpressions;
using Nexus.Core.Workspace;

namespace Nexus.Core.Providers;

// Name: the same for one model, wherever it comes from.
public sealed record RankedModel(string Agent, string Model, string Name, double Rank);

// "Auto": the strongest model among those the user can use now. There is no neutral measure of
// strength, so this goes by what the maker charges for it (makers price their strongest highest)
// and by how new it is. A model the catalog doesn't know is never picked.
public static class BestModel
{
    // What the message box offers for Claude Code; it turns each into the newest of its kind that it knows.
    public static readonly string[] Claude = ["opus", "sonnet", "haiku"];

    // All its models draw on one account, so for the limit they count as one.
    public static bool IsClaudeCode(string agent) => agent == "claude";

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

    private static CatalogModel? Newest(string kind) => ProviderCatalog.Find("anthropic")?.Models
        .Where(m => m.Id.StartsWith($"claude-{kind}-", StringComparison.Ordinal)).MaxBy(Rank);

    // Without a model Claude Code decides by itself, usually for Opus.
    public static string NameOf(string agent, string? model)
    {
        if (agent == "claude" && Claude.Contains(model ?? "opus")) model = Newest(model ?? "opus")?.Id ?? model;
        return Regex.Replace(Plain(model ?? agent), $"-({Faster})$", "", Rx);
    }

    // The strongest first, each model once. Empty = none of them is known.
    public static IReadOnlyList<RankedModel> Ranked(bool claude, IEnumerable<ConnectedProvider> providers)
    {
        var cli = Claude.Where(_ => claude).Select(kind => (Agent: "claude", Model: kind, Rank: Newest(kind) is { } m ? Rank(m) : null));
        var api = providers.SelectMany(p => p.Models.Select(m => (Agent: AgentRef.ApiPrefix + p.Id, Model: m, Rank: Rank(p.Id, m))));
        return cli.Concat(api).Where(c => c.Rank is not null).OrderByDescending(c => c.Rank)
            .Select(c => new RankedModel(c.Agent, c.Model, NameOf(c.Agent, c.Model), c.Rank!.Value)).DistinctBy(c => c.Name).ToList();
    }

    // The strongest model for the first ones, the next for those after, so that no model gets more
    // than limit of them, and Claude Code no more than that in all. When all are full the least used
    // goes on. taken: what is already in use.
    public static IReadOnlyList<RankedModel> Share(IReadOnlyList<RankedModel> ranked, IEnumerable<(string Agent, string? Model)> taken, int count, int limit)
    {
        if (ranked.Count == 0) return [];
        var inUse = taken.Select(t => (t.Agent, Name: NameOf(t.Agent, t.Model))).ToList();
        int Same(RankedModel r) => inUse.Count(u => u.Name == r.Name);
        int Load(RankedModel r) => IsClaudeCode(r.Agent) ? Math.Max(Same(r), inUse.Count(u => IsClaudeCode(u.Agent))) : Same(r);
        return Enumerable.Range(0, count).Select(_ =>
        {
            var pick = ranked.FirstOrDefault(r => Load(r) < limit) ?? ranked.OrderBy(Load).ThenBy(Same).First();
            inUse.Add((pick.Agent, pick.Name));
            return pick;
        }).ToList();
    }

    // Who takes over from a model that doesn't respond: the next weaker one, then one of each other
    // provider, because a whole provider may be down. Stronger ones come later. Claude Code is always
    // the very last: all its models share one account, which the others are there to spare.
    public static IReadOnlyList<RankedModel> Next(IReadOnlyList<RankedModel> ranked, string agent, string? model, int count = 3)
    {
        var name = NameOf(agent, model);
        var rank = ranked.FirstOrDefault(r => r.Name == name)?.Rank ?? (model is null ? null : Rank(AgentRef.ProviderOf(agent) ?? "", model));
        var rest = ranked.Where(r => r.Name != name)
            .OrderBy(r => rank is not null && r.Rank > rank).ToLookup(r => IsClaudeCode(r.Agent));
        return rest[false].Take(1).Concat(rest[false].Where(r => r.Agent != agent).DistinctBy(r => r.Agent)).Concat(rest[false]).Distinct().Take(count)
            .Concat(rest[true].Take(1)).ToList();
    }
}
