using System.Text.Json.Nodes;

namespace UnifiBridge.Unifi;

public static class JsonTools
{
    private static readonly HashSet<string> SecretNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "passphrase", "password", "secret", "presharedKey", "preshared_key", "privateKey", "private_key", "token"
    };

    public static string? Text(this JsonNode? node, params string[] names)
    {
        if (node is not JsonObject source) return null;
        foreach (var name in names)
            if (source[name] is JsonValue value && value.ToString() is { Length: > 0 } text)
                return text;
        return null;
    }

    public static IEnumerable<JsonNode> Items(this JsonNode? node) => node switch
    {
        JsonArray array => array.OfType<JsonNode>(),
        JsonObject source when source["data"] is JsonArray data => data.OfType<JsonNode>(),
        _ => []
    };

    public static JsonArray ToJsonArray(this IEnumerable<JsonNode> nodes) =>
        new([.. nodes.Select(node => (JsonNode?)node.DeepClone())]);

    public static JsonArray Strings(IEnumerable<string> values) =>
        new([.. values.Select(value => (JsonNode?)JsonValue.Create(value))]);

    public static JsonObject Merge(JsonNode? current, JsonObject changes, params string[] drop)
    {
        var result = current is JsonObject source ? (JsonObject)source.DeepClone() : [];
        foreach (var name in drop) result.Remove(name);
        foreach (var (name, value) in changes)
            result[name] = value is JsonObject child && result[name] is JsonObject existing
                ? Merge(existing, child)
                : value?.DeepClone();
        return result;
    }

    public static JsonNode? HideSecrets(this JsonNode? node)
    {
        if (node is null) return null;
        var copy = node.DeepClone();
        Strip(copy);
        return copy;
    }

    private static void Strip(JsonNode? node)
    {
        if (node is JsonArray array)
        {
            foreach (var item in array) Strip(item);
            return;
        }

        if (node is not JsonObject source) return;
        foreach (var name in source.Select(pair => pair.Key).ToList())
        {
            if (name.StartsWith("x_", StringComparison.OrdinalIgnoreCase) || SecretNames.Contains(name)) source.Remove(name);
            else Strip(source[name]);
        }
    }
}
