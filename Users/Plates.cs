using System.Text.Json.Nodes;
using UnifiBridge.Unifi;

namespace UnifiBridge.Users;

public static class Plates
{
    public static string Normalize(string plate) => new([.. plate.Where(char.IsLetterOrDigit).Select(char.ToUpperInvariant)]);

    public static List<string> Clean(IEnumerable<string> plates)
    {
        var result = plates.Select(Normalize).Distinct().ToList();
        return result.Contains("") ? throw UnifiException.Invalid("A license plate must contain letters or digits.") : result;
    }

    public static List<(string Id, string Number)> Read(JsonNode? owner) =>
        [.. (owner?["license_plates"]).Items().Select(item => (item.Text("id") ?? "", item.Text("credential") ?? "")).Where(item => item.Item2.Length > 0)];

    public static async Task<List<string>> Replace(UnifiClient unifi, string path, IEnumerable<string> plates, CancellationToken ct)
    {
        var wanted = Clean(plates);
        var current = Read(await unifi.Get(Target.Access, path, ct));
        foreach (var item in current.Where(item => !wanted.Contains(Normalize(item.Number))))
            await unifi.Delete(Target.Access, $"{path}/license_plates/{UnifiClient.Segment(item.Id)}", ct);

        if (wanted.Except(current.Select(item => Normalize(item.Number))).Any())
        {
            await unifi.Put(Target.Access, $"{path}/license_plates", JsonTools.Strings(wanted), ct);
            current = Read(await unifi.Get(Target.Access, path, ct));
            var missing = wanted.Except(current.Select(item => Normalize(item.Number))).ToList();
            if (missing.Count > 0)
                throw new UnifiException(FailureKind.Rejected, 502, $"UniFi did not save these license plates: {string.Join(", ", missing)}.", "NOT_APPLIED");
        }

        return [.. current.Where(item => wanted.Contains(Normalize(item.Number))).Select(item => item.Number)];
    }
}
