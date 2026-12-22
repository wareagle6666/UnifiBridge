using System.Collections.Concurrent;
using System.Text.Json.Nodes;

namespace UnifiBridge.Unifi;

public sealed class Lookup(UnifiClient unifi)
{
    private readonly ConcurrentDictionary<string, (string Id, string Name)> sites = new(StringComparer.OrdinalIgnoreCase);

    public static JsonNode Pick(IEnumerable<JsonNode> items, string value, string label, params string[] nameFields)
    {
        var list = items.ToList();
        var byId = list.FirstOrDefault(item => item.Text("id", "_id") == value);
        if (byId is not null) return byId;

        var matches = list.Where(item => nameFields.Any(field => string.Equals(item.Text(field), value, StringComparison.OrdinalIgnoreCase))).ToList();
        return matches.Count switch
        {
            1 => matches[0],
            0 => throw UnifiException.NotFound($"No {label} matches '{value}'."),
            _ => throw UnifiException.Conflict($"More than one {label} is called '{value}'. Use the id instead.")
        };
    }

    public static string Id(JsonNode item) =>
        item.Text("id", "_id") ?? throw new UnifiException(FailureKind.Rejected, 502, "UniFi returned an item without an id.", "UNEXPECTED_RESPONSE");

    public async Task<JsonNode> Find(Target target, string path, string value, string label, CancellationToken ct, params string[] nameFields) =>
        Pick((await unifi.Get(target, path, ct)).Items(), value, label, nameFields.Length == 0 ? ["name"] : nameFields);

    public async Task<List<string>> AccessIds(string path, IEnumerable<string> values, string label, CancellationToken ct, params string[] nameFields)
    {
        var wanted = values.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (wanted.Count == 0) return [];
        var items = (await unifi.Get(Target.Access, path, ct)).Items().ToList();
        return [.. wanted.Select(value => Id(Pick(items, value, label, nameFields.Length == 0 ? ["name"] : nameFields))).Distinct()];
    }

    public async Task<(string Id, string Name)> Site(string? site, CancellationToken ct)
    {
        var wanted = string.IsNullOrWhiteSpace(site) ? unifi.DefaultSite : site;
        if (sites.TryGetValue(wanted, out var known)) return known;
        var item = Pick(await unifi.GetAll(Target.Network, "sites", ct), wanted, "site", "internalReference", "name");
        var found = (Id(item), item.Text("internalReference") ?? wanted);
        sites[wanted] = found;
        return found;
    }

    public async Task<string> Classic(string? site, string path, CancellationToken ct) =>
        $"api/s/{UnifiClient.Segment((await Site(site, ct)).Name)}/{path}";

    public async Task<string> ClassicV2(string? site, string path, CancellationToken ct) =>
        $"v2/api/site/{UnifiClient.Segment((await Site(site, ct)).Name)}/{path}";

    public async Task<string> Official(string? site, string path, CancellationToken ct) =>
        $"sites/{UnifiClient.Segment((await Site(site, ct)).Id)}/{path}";
}
