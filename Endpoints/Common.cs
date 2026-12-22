using System.Text.Json.Nodes;
using UnifiBridge.Sync;
using UnifiBridge.Unifi;

namespace UnifiBridge.Endpoints;

public static class Common
{
    public static IResult Done(object? result = null) => Results.Ok(result ?? new { status = "done" });

    public static void MapAccessResource(this RouteGroupBuilder api, string route, string path, string label, params string[] nameFields)
    {
        api.MapGet(route, async (UnifiClient unifi, CancellationToken ct) =>
            Results.Ok((await unifi.Get(Target.Access, path, ct)).HideSecrets()));

        api.MapGet($"{route}/{{item}}", async (string item, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.Get(Target.Access, await ItemPath(item, lookup, ct), ct)).HideSecrets()));

        api.MapPost(route, async (JsonObject body, UnifiClient unifi, CancellationToken ct) =>
            Done(await unifi.Post(Target.Access, path, body, ct))).RetryWhenNotSent();

        api.MapPatch($"{route}/{{item}}", async (string item, JsonObject body, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done((await unifi.Put(Target.Access, await ItemPath(item, lookup, ct), body, ct)).HideSecrets()));

        api.MapDelete($"{route}/{{item}}", async (string item, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            await unifi.Delete(Target.Access, await ItemPath(item, lookup, ct), ct);
            return Done();
        });

        async Task<string> ItemPath(string item, Lookup lookup, CancellationToken ct) =>
            $"{path}/{UnifiClient.Segment(Lookup.Id(await lookup.Find(Target.Access, path, item, label, ct, nameFields)))}";
    }

    public static void MapNetworkResource(this RouteGroupBuilder api, string route, string path, string label)
    {
        api.MapGet(route, async (string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.GetAll(Target.Network, await lookup.Official(site, path, ct), ct)).ToJsonArray().HideSecrets()));

        api.MapGet($"{route}/{{item}}", async (string item, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.Get(Target.Network, await ItemPath(item, site, unifi, lookup, ct), ct)).HideSecrets()));

        api.MapPost(route, async (JsonObject body, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done((await unifi.Post(Target.Network, await lookup.Official(site, path, ct), body, ct)).HideSecrets())).RetryWhenNotSent();

        api.MapPatch($"{route}/{{item}}", async (string item, JsonObject body, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var itemPath = await ItemPath(item, site, unifi, lookup, ct);
            var current = await unifi.Get(Target.Network, itemPath, ct);
            return Done((await unifi.Put(Target.Network, itemPath, JsonTools.Merge(current, body, "id", "metadata"), ct)).HideSecrets());
        });

        api.MapDelete($"{route}/{{item}}", async (string item, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            await unifi.Delete(Target.Network, await ItemPath(item, site, unifi, lookup, ct), ct);
            return Done();
        });

        async Task<string> ItemPath(string item, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct)
        {
            var root = await lookup.Official(site, path, ct);
            var found = Lookup.Pick(await unifi.GetAll(Target.Network, root, ct), item, label, "name");
            return $"{root}/{UnifiClient.Segment(Lookup.Id(found))}";
        }
    }
}
