using System.Text.Json.Nodes;
using UnifiBridge.Unifi;
using static UnifiBridge.Endpoints.Common;

namespace UnifiBridge.Endpoints;

public sealed record VoucherInput(
    string? Name = null,
    int? Minutes = null,
    int? Count = null,
    int? Guests = null,
    int? DataLimitMb = null,
    int? DownloadKbps = null,
    int? UploadKbps = null);

public sealed record GuestInput(int Minutes, int? DataLimitMb = null, int? DownloadKbps = null, int? UploadKbps = null);

public static class HotspotEndpoints
{
    public static void MapHotspot(this RouteGroupBuilder api)
    {
        var hotspot = api.MapGroup("/hotspot");
        var vouchers = hotspot.MapGroup("/vouchers");

        vouchers.MapGet("", async (string? name, bool? expired, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok(Filter(await All(site, unifi, lookup, ct), name, expired).ToJsonArray()));
        vouchers.MapGet("/{voucher}", async (string voucher, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok(Pick(await All(site, unifi, lookup, ct), voucher)));

        vouchers.MapPost("", async (VoucherInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name) || input.Minutes is null) throw UnifiException.Invalid("name and minutes are required.");
            return Done(Created(await unifi.Post(Target.Network, await Path(site, lookup, ct), Body(input), ct)));
        });

        vouchers.MapPost("/{voucher}/replace", async (string voucher, VoucherInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var current = Pick(await All(site, unifi, lookup, ct), voucher);
            var body = new JsonObject();
            foreach (var field in new[] { "name", "timeLimitMinutes", "authorizedGuestLimit", "dataUsageLimitMBytes", "rxRateLimitKbps", "txRateLimitKbps" })
                if (current[field] is { } value) body[field] = value.DeepClone();
            var path = await Path(site, lookup, ct);
            var created = Created(await unifi.Post(Target.Network, path, JsonTools.Merge(body, Body(input with { Count = 1 })), ct));
            try
            {
                await unifi.Delete(Target.Network, $"{path}/{UnifiClient.Segment(Lookup.Id(current))}", ct);
            }
            catch (UnifiException ex)
            {
                return Results.Ok(new { vouchers = created, warning = $"The new voucher is ready but the old one was not deleted: {ex.Message}" });
            }

            return Results.Ok(new { vouchers = created });
        });

        vouchers.MapDelete("/{voucher}", async (string voucher, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var current = Pick(await All(site, unifi, lookup, ct), voucher);
            await unifi.Delete(Target.Network, $"{await Path(site, lookup, ct)}/{UnifiClient.Segment(Lookup.Id(current))}", ct);
            return Done();
        });

        vouchers.MapDelete("", async (string? name, bool? expired, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(name) && expired is null) throw UnifiException.Invalid("Add ?name= or ?expired=true so that not every voucher is deleted.");
            var path = await Path(site, lookup, ct);
            var matches = Filter(await All(site, unifi, lookup, ct), name, expired).ToList();
            foreach (var match in matches) await unifi.Delete(Target.Network, $"{path}/{UnifiClient.Segment(Lookup.Id(match))}", ct);
            return Results.Ok(new { deleted = matches.Count });
        });

        var guests = hotspot.MapGroup("/guests");
        guests.MapGet("", async (int? hours, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) => Results.Ok((await Guests(hours ?? 24, site, unifi, lookup, ct)).ToJsonArray()));

        guests.MapPut("/{mac}", async (string mac, GuestInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            if (input.Minutes < 1) throw UnifiException.Invalid("minutes must be at least 1.");
            var body = new JsonObject { ["cmd"] = "authorize-guest", ["mac"] = Mac.Normalize(mac), ["minutes"] = input.Minutes };
            if (input.DataLimitMb is not null) body["bytes"] = input.DataLimitMb;
            if (input.DownloadKbps is not null) body["down"] = input.DownloadKbps;
            if (input.UploadKbps is not null) body["up"] = input.UploadKbps;
            await unifi.Post(Target.NetworkClassic, await lookup.Classic(site, "cmd/stamgr", ct), body, ct);
            return Done();
        });

        guests.MapDelete("/{mac}", async (string mac, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            await unifi.Post(Target.NetworkClassic, await lookup.Classic(site, "cmd/stamgr", ct), new JsonObject { ["cmd"] = "unauthorize-guest", ["mac"] = Mac.Normalize(mac) }, ct);
            return Done();
        });

        guests.MapPost("/{mac}/extend", async (string mac, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var address = Mac.Normalize(mac);
            var guest = (await Guests(8760, site, unifi, lookup, ct)).Where(item => item.Text("mac") == address).MaxBy(item => long.TryParse(item.Text("end"), out var end) ? end : 0)
                ?? throw UnifiException.NotFound($"No guest session was found for {address}.");
            await unifi.Post(Target.NetworkClassic, await lookup.Classic(site, "cmd/hotspot", ct), new JsonObject { ["cmd"] = "extend", ["_id"] = Lookup.Id(guest) }, ct);
            return Done();
        });

        hotspot.MapGet("/settings", async (string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await SiteSettings.Find("guest_access", site, unifi, lookup, ct)).HideSecrets()));
        hotspot.MapPatch("/settings", async (JsonObject body, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await SiteSettings.Change("guest_access", body, site, unifi, lookup, ct)));
    }

    private static Task<string> Path(string? site, Lookup lookup, CancellationToken ct) => lookup.Official(site, "hotspot/vouchers", ct);

    private static async Task<List<JsonNode>> All(string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        await unifi.GetAll(Target.Network, await Path(site, lookup, ct), ct);

    private static JsonNode Pick(List<JsonNode> items, string voucher) =>
        Lookup.Pick(items, items.Any(item => Lookup.Id(item) == voucher) ? voucher : voucher.Replace("-", ""), "voucher", "code");

    private static IEnumerable<JsonNode> Filter(IEnumerable<JsonNode> items, string? name, bool? expired) => items
        .Where(item => string.IsNullOrWhiteSpace(name) || string.Equals(item.Text("name"), name, StringComparison.OrdinalIgnoreCase))
        .Where(item => expired is null || (item.Text("expired") == "true") == expired);

    private static async Task<List<JsonNode>> Guests(int hours, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        [.. (await unifi.Post(Target.NetworkClassic, await lookup.Classic(site, "stat/guest", ct), new JsonObject { ["within"] = hours }, ct)).Items()];

    private static JsonNode? Created(JsonNode? result) => result?["vouchers"]?.DeepClone() ?? result;

    private static JsonObject Body(VoucherInput input)
    {
        var body = new JsonObject();
        if (input.Name is not null) body["name"] = input.Name;
        if (input.Count is not null) body["count"] = input.Count;
        if (input.Minutes is not null) body["timeLimitMinutes"] = input.Minutes;
        if (input.Guests is not null) body["authorizedGuestLimit"] = input.Guests;
        if (input.DataLimitMb is not null) body["dataUsageLimitMBytes"] = input.DataLimitMb;
        if (input.DownloadKbps is not null) body["rxRateLimitKbps"] = input.DownloadKbps;
        if (input.UploadKbps is not null) body["txRateLimitKbps"] = input.UploadKbps;
        return body;
    }
}
