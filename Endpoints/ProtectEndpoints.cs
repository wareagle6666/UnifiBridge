using System.Text.Json.Nodes;
using UnifiBridge.Sync;
using UnifiBridge.Unifi;
using static UnifiBridge.Endpoints.Common;

namespace UnifiBridge.Endpoints;

public sealed record RecordingInput(string Mode);

public static class ProtectEndpoints
{
    private static readonly string[] Families =
        ["cameras", "lights", "sensors", "chimes", "viewers", "liveviews", "sirens", "speakers", "fobs", "relays", "bridges", "link-stations", "alarm-hubs", "arm-profiles"];

    private static readonly string[] RecordingModes = ["always", "adaptive", "detections", "schedule", "never"];

    public static void MapProtect(this RouteGroupBuilder api)
    {
        var protect = api.MapGroup("/protect");
        foreach (var family in Families) MapFamily(protect, family);
        MapCreate(protect, "liveviews");
        MapCreate(protect, "arm-profiles");

        protect.MapDelete("/arm-profiles/{item}", async (string item, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            await unifi.Delete(Target.Protect, await ItemPath("arm-profiles", item, lookup, ct), ct);
            return Done();
        });
        protect.MapPost("/arm", async (UnifiClient unifi, CancellationToken ct) => Done(await unifi.Post(Target.Protect, "arm-profiles/enable", null, ct)));
        protect.MapPost("/disarm", async (UnifiClient unifi, CancellationToken ct) => Done(await unifi.Post(Target.Protect, "arm-profiles/disable", null, ct)));
        protect.MapPost("/alarms/{trigger}", async (string trigger, UnifiClient unifi, CancellationToken ct) =>
            Done(await unifi.Post(Target.Protect, $"alarm-manager/webhook/{UnifiClient.Segment(trigger)}", null, ct)));
        protect.MapGet("/users", async (UnifiClient unifi, CancellationToken ct) => Results.Ok(await unifi.Get(Target.Protect, "users", ct)));

        protect.MapGet("/cameras/{camera}/snapshot", async (string camera, bool? highQuality, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var file = await unifi.Download(Target.Protect, $"{await ItemPath("cameras", camera, lookup, ct)}/snapshot?highQuality={(highQuality == true ? "true" : "false")}", ct);
            return Results.File(file.Content, file.ContentType);
        });
        protect.MapGet("/cameras/{camera}/streams", async (string camera, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok(await unifi.Get(Target.Protect, $"{await ItemPath("cameras", camera, lookup, ct)}/rtsps-stream", ct)));
        protect.MapPost("/cameras/{camera}/streams", async (string camera, JsonObject body, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await unifi.Post(Target.Protect, $"{await ItemPath("cameras", camera, lookup, ct)}/rtsps-stream", body, ct)));
        protect.MapPost("/cameras/{camera}/ptz/{slot:int}", async (string camera, int slot, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await unifi.Post(Target.Protect, $"{await ItemPath("cameras", camera, lookup, ct)}/ptz/goto/{slot}", null, ct)));

        protect.MapPut("/cameras/{camera}/recording", async (string camera, RecordingInput input, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var mode = input.Mode.ToLowerInvariant();
            if (!RecordingModes.Contains(mode)) throw UnifiException.Invalid($"mode must be one of: {string.Join(", ", RecordingModes)}.");
            await unifi.Patch(Target.ProtectPrivate, await ItemPath("cameras", camera, lookup, ct), new JsonObject { ["recordingSettings"] = new JsonObject { ["mode"] = mode } }, ct);
            return Results.Ok(new { mode });
        });
        protect.MapPost("/cameras/{camera}/reboot", async (string camera, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await unifi.Post(Target.ProtectPrivate, $"{await ItemPath("cameras", camera, lookup, ct)}/reboot", null, ct)));
        protect.MapGet("/nvr", async (UnifiClient unifi, CancellationToken ct) => Results.Ok((await unifi.Get(Target.ProtectPrivate, "nvr", ct)).HideSecrets()));
        protect.MapPatch("/nvr", async (JsonObject body, UnifiClient unifi, CancellationToken ct) => Done((await unifi.Patch(Target.ProtectPrivate, "nvr", body, ct)).HideSecrets()));
    }

    private static void MapFamily(RouteGroupBuilder protect, string family)
    {
        protect.MapGet($"/{family}", async (UnifiClient unifi, CancellationToken ct) => Results.Ok(await unifi.Get(Target.Protect, family, ct)));
        protect.MapGet($"/{family}/{{item}}", async (string item, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok(await lookup.Find(Target.Protect, family, item, family, ct)));
        protect.MapPatch($"/{family}/{{item}}", async (string item, JsonObject body, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await unifi.Patch(Target.Protect, await ItemPath(family, item, lookup, ct), body, ct)));
    }

    private static void MapCreate(RouteGroupBuilder protect, string family) =>
        protect.MapPost($"/{family}", async (JsonObject body, UnifiClient unifi, CancellationToken ct) => Done(await unifi.Post(Target.Protect, family, body, ct))).RetryWhenNotSent();

    private static async Task<string> ItemPath(string family, string item, Lookup lookup, CancellationToken ct) =>
        $"{family}/{UnifiClient.Segment(Lookup.Id(await lookup.Find(Target.Protect, family, item, family, ct)))}";
}
