using System.Text.Json;
using System.Text.Json.Serialization;

namespace Nexus.Core.Providers;

// Bundled snapshot of models.dev (the registry OpenCode uses): every provider with a model
// that supports tool use, plus local servers. Ids match OpenCode's, so it resolves them itself.
public sealed record CatalogProvider(
    string Id, string Name, string Kind, string? Api, string? Npm, string[] Env, bool Featured, CatalogModel[] Models);

[JsonConverter(typeof(CatalogModelConverter))]
// Price: dollars per million output tokens at the model's maker, 0 = unknown. Released: yyyymm.
public sealed record CatalogModel(string Id, int Context, double Price = 0, int Released = 0);

public static class ProviderCatalog
{
    private static readonly Lazy<IReadOnlyList<CatalogProvider>> Lazy = new(() =>
    {
        using var s = typeof(ProviderCatalog).Assembly.GetManifestResourceStream("Nexus.Core.Providers.catalog.json")!;
        return JsonSerializer.Deserialize<CatalogProvider[]>(s, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
    });

    public static IReadOnlyList<CatalogProvider> All => Lazy.Value;
    public static CatalogProvider? Find(string id) => All.FirstOrDefault(p => p.Id == id);

    // Context window for the "context used" readout; 0 = unknown.
    public static int ContextOf(string? provider, string? model) =>
        model is null ? 0
        : (provider is null ? All : All.Where(p => p.Id == provider))
            .SelectMany(p => p.Models).FirstOrDefault(m => m.Id == model)?.Context ?? 0;
}

internal sealed class CatalogModelConverter : JsonConverter<CatalogModel>
{
    public override CatalogModel Read(ref Utf8JsonReader r, Type t, JsonSerializerOptions o)
    {
        r.Read(); var id = r.GetString()!;
        r.Read(); var ctx = (int)Math.Min(int.MaxValue, r.GetDouble());
        r.Read(); var price = r.GetDouble();
        r.Read(); var released = r.GetInt32();
        r.Read();
        return new(id, ctx, price, released);
    }

    public override void Write(Utf8JsonWriter w, CatalogModel m, JsonSerializerOptions o)
    {
        w.WriteStartArray(); w.WriteStringValue(m.Id); w.WriteNumberValue(m.Context); w.WriteNumberValue(m.Price); w.WriteNumberValue(m.Released); w.WriteEndArray();
    }
}
