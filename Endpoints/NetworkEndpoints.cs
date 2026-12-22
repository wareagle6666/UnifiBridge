using System.Text.Json.Nodes;
using UnifiBridge.Sync;
using UnifiBridge.Unifi;
using static UnifiBridge.Endpoints.Common;

namespace UnifiBridge.Endpoints;

public sealed record WifiInput(
    string? Name = null,
    string? Password = null,
    bool? Enabled = null,
    bool? Hidden = null,
    bool? ClientIsolation = null,
    bool? Guest = null,
    string? Network = null,
    JsonObject? Settings = null);

public sealed record NetworkInput(string? Name = null, bool? Enabled = null, JsonObject? Settings = null);

public sealed record VpnUserInput(string? Name = null, string? Password = null, int? Vlan = null, JsonObject? Settings = null);

public sealed record PeerInput(string? Name = null, string? PublicKey = null, string? Ip = null, List<string>? AllowedIps = null, string? PresharedKey = null, JsonObject? Settings = null);

public static class NetworkEndpoints
{
    private static readonly string[] VpnPurposes = ["remote-user-vpn", "vpn-client", "site-vpn"];

    public static void MapNetwork(this RouteGroupBuilder api)
    {
        var network = api.MapGroup("/network");
        network.MapGet("/sites", async (UnifiClient unifi, CancellationToken ct) => Results.Ok((await unifi.GetAll(Target.Network, "sites", ct)).ToJsonArray()));

        MapWifi(network.MapGroup("/wifi"));
        MapNetworks(network.MapGroup("/networks"), "network", item => !IsVpn(item));
        MapNetworks(network.MapGroup("/vpn"), "VPN", IsVpn);
        MapPeers(network.MapGroup("/vpn/{server}/peers"));
        MapVpnUsers(network.MapGroup("/vpn-users"));
        MapClients(network.MapGroup("/clients"));
        MapDevices(network.MapGroup("/devices"));
        MapSettings(network.MapGroup("/settings"));

        network.MapNetworkResource("/firewall-policies", "firewall/policies", "firewall policy");
        network.MapNetworkResource("/firewall-zones", "firewall/zones", "firewall zone");
        network.MapNetworkResource("/acl-rules", "acl-rules", "ACL rule");
        network.MapNetworkResource("/dns-policies", "dns/policies", "DNS policy");
        network.MapNetworkResource("/traffic-lists", "traffic-matching-lists", "traffic matching list");
    }

    private static bool IsVpn(JsonNode item) => VpnPurposes.Contains(item.Text("purpose"));

    private static async Task<(string Path, JsonNode Item)> Classic(string collection, string value, string label, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct, Func<JsonNode, bool>? only = null)
    {
        var root = await lookup.Classic(site, collection, ct);
        var items = (await unifi.Get(Target.NetworkClassic, root, ct)).Items().Where(item => only is null || only(item));
        var found = Lookup.Pick(items, value, label, "name");
        return ($"{root}/{UnifiClient.Segment(Lookup.Id(found))}", found);
    }

    private static void MapWifi(RouteGroupBuilder wifi)
    {
        const string collection = "rest/wlanconf";

        wifi.MapGet("", async (string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.Get(Target.NetworkClassic, await lookup.Classic(site, collection, ct), ct)).HideSecrets()));
        wifi.MapGet("/{name}", async (string name, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await Classic(collection, name, "WiFi", site, unifi, lookup, ct)).Item.HideSecrets()));

        wifi.MapPost("", async (WifiInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name)) throw UnifiException.Invalid("name is required.");
            var groups = (await unifi.Get(Target.NetworkClassic, await lookup.Classic(site, "rest/usergroup", ct), ct)).Items().ToList();
            var accessPoints = (await unifi.Get(Target.NetworkClassic, await lookup.ClassicV2(site, "apgroups", ct), ct)).Items().ToList();
            var defaults = new JsonObject
            {
                ["enabled"] = true,
                ["security"] = input.Password is null ? "open" : "wpapsk",
                ["wpa_mode"] = "wpa2",
                ["wpa_enc"] = "ccmp",
                ["wlan_bands"] = JsonTools.Strings(["2g", "5g"]),
                ["ap_group_mode"] = "all",
                ["ap_group_ids"] = JsonTools.Strings(accessPoints.Select(Lookup.Id))
            };
            var group = groups.FirstOrDefault(item => item.Text("name") == "Default") ?? groups.FirstOrDefault();
            if (group is not null) defaults["usergroup_id"] = Lookup.Id(group);
            var chosen = input with { Network = input.Network ?? await DefaultNetwork(site, unifi, lookup, ct) };
            var body = JsonTools.Merge(defaults, await Changes(chosen, site, unifi, lookup, ct));
            return Done((await unifi.Post(Target.NetworkClassic, await lookup.Classic(site, collection, ct), body, ct)).HideSecrets());
        }).RetryWhenNotSent();

        wifi.MapPatch("/{name}", async (string name, WifiInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var (path, _) = await Classic(collection, name, "WiFi", site, unifi, lookup, ct);
            return Done((await unifi.Put(Target.NetworkClassic, path, await Changes(input, site, unifi, lookup, ct), ct)).HideSecrets());
        });

        wifi.MapDelete("/{name}", async (string name, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            await unifi.Delete(Target.NetworkClassic, (await Classic(collection, name, "WiFi", site, unifi, lookup, ct)).Path, ct);
            return Done();
        });

        static async Task<string?> DefaultNetwork(string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct)
        {
            var networks = (await unifi.Get(Target.NetworkClassic, await lookup.Classic(site, "rest/networkconf", ct), ct)).Items().Where(item => item.Text("purpose") == "corporate").ToList();
            var chosen = networks.FirstOrDefault(item => item.Text("attr_no_delete") == "true") ?? networks.FirstOrDefault();
            return chosen is null ? null : Lookup.Id(chosen);
        }

        static async Task<JsonObject> Changes(WifiInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct)
        {
            if (input.Password is { Length: < 8 or > 63 }) throw UnifiException.Invalid("A WiFi password must have 8 to 63 characters.");
            var body = new JsonObject();
            if (input.Name is not null) body["name"] = input.Name;
            if (input.Password is not null) body["x_passphrase"] = input.Password;
            if (input.Enabled is not null) body["enabled"] = input.Enabled;
            if (input.Hidden is not null) body["hide_ssid"] = input.Hidden;
            if (input.ClientIsolation is not null) body["l2_isolation"] = input.ClientIsolation;
            if (input.Guest is not null) body["is_guest"] = input.Guest;
            if (input.Network is not null) body["networkconf_id"] = Lookup.Id((await Classic("rest/networkconf", input.Network, "network", site, unifi, lookup, ct)).Item);
            return input.Settings is null ? body : JsonTools.Merge(input.Settings, body);
        }
    }

    private static void MapNetworks(RouteGroupBuilder networks, string label, Func<JsonNode, bool> only)
    {
        const string collection = "rest/networkconf";

        networks.MapGet("", async (string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.Get(Target.NetworkClassic, await lookup.Classic(site, collection, ct), ct)).Items().Where(only).ToJsonArray().HideSecrets()));
        networks.MapGet("/{name}", async (string name, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await Classic(collection, name, label, site, unifi, lookup, ct, only)).Item.HideSecrets()));

        networks.MapPost("", async (JsonObject body, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            if (!only(body)) throw UnifiException.Invalid($"The purpose field does not describe a {label}.");
            return Done((await unifi.Post(Target.NetworkClassic, await lookup.Classic(site, collection, ct), body, ct)).HideSecrets());
        }).RetryWhenNotSent();

        networks.MapPatch("/{name}", async (string name, NetworkInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var (path, current) = await Classic(collection, name, label, site, unifi, lookup, ct, only);
            var changes = input.Settings is null ? [] : (JsonObject)input.Settings.DeepClone();
            if (input.Name is not null) changes["name"] = input.Name;
            if (input.Enabled is not null) changes["enabled"] = input.Enabled;
            return Done((await unifi.Put(Target.NetworkClassic, path, JsonTools.Merge(current, changes), ct)).HideSecrets());
        });

        networks.MapDelete("/{name}", async (string name, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            await unifi.Delete(Target.NetworkClassic, (await Classic(collection, name, label, site, unifi, lookup, ct, only)).Path, ct);
            return Done();
        });
    }

    private static void MapPeers(RouteGroupBuilder peers)
    {
        peers.MapGet("", async (string server, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.Get(Target.NetworkClassic, await PeerPath(server, site, unifi, lookup, ct), ct)).HideSecrets()));

        peers.MapPost("", async (string server, PeerInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name) || string.IsNullOrWhiteSpace(input.PublicKey) || string.IsNullOrWhiteSpace(input.Ip))
                throw UnifiException.Invalid("name, publicKey and ip are required.");
            var body = JsonTools.Merge(new JsonObject { ["allowed_ips"] = new JsonArray(), ["preshared_key"] = "" }, Changes(input));
            var path = await PeerPath(server, site, unifi, lookup, ct);
            return Done((await unifi.Post(Target.NetworkClassic, $"{path}/batch", new JsonArray(body), ct)).HideSecrets());
        }).RetryWhenNotSent();

        peers.MapPatch("/{peer}", async (string server, string peer, PeerInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var path = await PeerPath(server, site, unifi, lookup, ct);
            var current = Lookup.Pick((await unifi.Get(Target.NetworkClassic, path, ct)).Items(), peer, "WireGuard peer", "name");
            return Done((await unifi.Put(Target.NetworkClassic, $"{path}/batch", new JsonArray(JsonTools.Merge(current, Changes(input))), ct)).HideSecrets());
        });

        peers.MapDelete("/{peer}", async (string server, string peer, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var path = await PeerPath(server, site, unifi, lookup, ct);
            var current = Lookup.Pick((await unifi.Get(Target.NetworkClassic, path, ct)).Items(), peer, "WireGuard peer", "name");
            await unifi.Post(Target.NetworkClassic, $"{path}/batch_delete", JsonTools.Strings([Lookup.Id(current)]), ct);
            return Done();
        });

        static async Task<string> PeerPath(string server, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct)
        {
            var (_, vpn) = await Classic("rest/networkconf", server, "VPN", site, unifi, lookup, ct, IsVpn);
            return await lookup.ClassicV2(site, $"wireguard/{UnifiClient.Segment(Lookup.Id(vpn))}/users", ct);
        }

        static JsonObject Changes(PeerInput input)
        {
            var body = input.Settings is null ? [] : (JsonObject)input.Settings.DeepClone();
            if (input.Name is not null) body["name"] = input.Name;
            if (input.PublicKey is not null) body["public_key"] = input.PublicKey;
            if (input.Ip is not null) body["interface_ip"] = input.Ip;
            if (input.AllowedIps is not null) body["allowed_ips"] = JsonTools.Strings(input.AllowedIps);
            if (input.PresharedKey is not null) body["preshared_key"] = input.PresharedKey;
            return body;
        }
    }

    private static void MapVpnUsers(RouteGroupBuilder users)
    {
        const string collection = "rest/account";

        users.MapGet("", async (string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.Get(Target.NetworkClassic, await lookup.Classic(site, collection, ct), ct)).HideSecrets()));

        users.MapPost("", async (VpnUserInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.Name) || string.IsNullOrEmpty(input.Password)) throw UnifiException.Invalid("name and password are required.");
            var defaults = input.Vlan is null
                ? new JsonObject { ["tunnel_type"] = 3, ["tunnel_medium_type"] = 1 }
                : new JsonObject { ["tunnel_type"] = 13, ["tunnel_medium_type"] = 6 };
            return Done((await unifi.Post(Target.NetworkClassic, await lookup.Classic(site, collection, ct), JsonTools.Merge(defaults, Changes(input)), ct)).HideSecrets());
        }).RetryWhenNotSent();

        users.MapPatch("/{name}", async (string name, VpnUserInput input, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var (path, current) = await Classic(collection, name, "VPN user", site, unifi, lookup, ct);
            return Done((await unifi.Put(Target.NetworkClassic, path, JsonTools.Merge(current, Changes(input)), ct)).HideSecrets());
        });

        users.MapDelete("/{name}", async (string name, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            await unifi.Delete(Target.NetworkClassic, (await Classic(collection, name, "VPN user", site, unifi, lookup, ct)).Path, ct);
            return Done();
        });

        static JsonObject Changes(VpnUserInput input)
        {
            var body = input.Settings is null ? [] : (JsonObject)input.Settings.DeepClone();
            if (input.Name is not null) body["name"] = input.Name;
            if (input.Password is not null) body["x_password"] = input.Password;
            if (input.Vlan is not null) body["vlan"] = input.Vlan;
            return body;
        }
    }

    private static void MapClients(RouteGroupBuilder clients)
    {
        clients.MapGet("", async (string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.GetAll(Target.Network, await lookup.Official(site, "clients", ct), ct)).ToJsonArray()));
        clients.MapPut("/{mac}/block", (string mac, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) => Command("block-sta", mac, site, unifi, lookup, ct));
        clients.MapDelete("/{mac}/block", (string mac, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) => Command("unblock-sta", mac, site, unifi, lookup, ct));
        clients.MapPost("/{mac}/reconnect", (string mac, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) => Command("kick-sta", mac, site, unifi, lookup, ct));

        static async Task<IResult> Command(string command, string mac, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct)
        {
            await unifi.Post(Target.NetworkClassic, await lookup.Classic(site, "cmd/stamgr", ct), new JsonObject { ["cmd"] = command, ["mac"] = Mac.Normalize(mac) }, ct);
            return Done();
        }
    }

    private static void MapDevices(RouteGroupBuilder devices)
    {
        devices.MapGet("", async (string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.GetAll(Target.Network, await lookup.Official(site, "devices", ct), ct)).ToJsonArray()));
        devices.MapPost("/{device}/restart", async (string device, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await unifi.Post(Target.Network, $"{await DevicePath(device, site, unifi, lookup, ct)}/actions", new JsonObject { ["action"] = "RESTART" }, ct)));
        devices.MapPost("/{device}/ports/{port:int}/power-cycle", async (string device, int port, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await unifi.Post(Target.Network, $"{await DevicePath(device, site, unifi, lookup, ct)}/interfaces/ports/{port}/actions", new JsonObject { ["action"] = "POWER_CYCLE" }, ct)));

        static async Task<string> DevicePath(string device, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct)
        {
            var root = await lookup.Official(site, "devices", ct);
            return $"{root}/{UnifiClient.Segment(Lookup.Id(Lookup.Pick(await unifi.GetAll(Target.Network, root, ct), device, "device", "name", "macAddress")))}";
        }
    }

    private static void MapSettings(RouteGroupBuilder settings)
    {
        settings.MapGet("", async (string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await unifi.Get(Target.NetworkClassic, await lookup.Classic(site, "get/setting", ct), ct)).HideSecrets()));
        settings.MapGet("/{section}", async (string section, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok((await SiteSettings.Find(section, site, unifi, lookup, ct)).HideSecrets()));
        settings.MapPatch("/{section}", async (string section, JsonObject body, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await SiteSettings.Change(section, body, site, unifi, lookup, ct)));
    }
}

public static class SiteSettings
{
    public static async Task<JsonNode> Find(string section, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        Lookup.Pick((await unifi.Get(Target.NetworkClassic, await lookup.Classic(site, "get/setting", ct), ct)).Items(), section, "settings section", "key");

    public static async Task<JsonNode?> Change(string section, JsonObject changes, string? site, UnifiClient unifi, Lookup lookup, CancellationToken ct)
    {
        var current = await Find(section, site, unifi, lookup, ct);
        var path = await lookup.Classic(site, $"rest/setting/{UnifiClient.Segment(current.Text("key")!)}/{UnifiClient.Segment(Lookup.Id(current))}", ct);
        return (await unifi.Put(Target.NetworkClassic, path, JsonTools.Merge(current, changes), ct)).HideSecrets();
    }
}

public static class Mac
{
    public static string Normalize(string value)
    {
        var digits = new string([.. value.Where(char.IsAsciiHexDigit)]).ToLowerInvariant();
        return digits.Length == 12
            ? string.Join(':', digits.Chunk(2).Select(pair => new string(pair)))
            : throw UnifiException.Invalid($"'{value}' is not a MAC address.");
    }
}
