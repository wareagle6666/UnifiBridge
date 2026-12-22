using System.Text.Json.Nodes;
using UnifiBridge.Sync;
using UnifiBridge.Unifi;
using UnifiBridge.Users;
using static UnifiBridge.Endpoints.Common;

namespace UnifiBridge.Endpoints;

public sealed record LockRuleInput(string Type, int? Minutes = null);

public sealed record EmergencyInput(bool Lockdown = false, bool Evacuation = false);

public sealed record VisitorInput(
    string? FirstName = null,
    string? LastName = null,
    string? Email = null,
    string? Phone = null,
    string? Company = null,
    string? Reason = null,
    string? Remarks = null,
    DateTimeOffset? From = null,
    DateTimeOffset? Until = null,
    List<string>? Doors = null,
    string? Pin = null,
    List<string>? LicensePlates = null,
    bool? QrCode = null);

public static class AccessEndpoints
{
    public static void MapAccess(this RouteGroupBuilder api)
    {
        var access = api.MapGroup("/access");

        access.MapAccessResource("/policies", "access_policies", "access policy");
        access.MapAccessResource("/schedules", "access_policies/schedules", "schedule");
        access.MapAccessResource("/holiday-groups", "access_policies/holiday_groups", "holiday group");
        access.MapAccessResource("/door-groups", "door_groups", "door group", "name", "group_name");
        access.MapAccessResource("/webhooks", "webhooks/endpoints", "webhook");

        access.MapGet("/devices", async (UnifiClient unifi, CancellationToken ct) => Results.Ok(await unifi.Get(Target.Access, "devices", ct)));
        access.MapPost("/logs", async (JsonObject body, int? page, int? pageSize, UnifiClient unifi, CancellationToken ct) =>
            Results.Ok(await unifi.Post(Target.Access, $"system/logs?page_num={page ?? 1}&page_size={pageSize ?? 25}", body, ct)))
            .WithMetadata(new Security.RequiresRole(Security.Role.Read)).NeverRetry();

        access.MapGet("/doors", async (UnifiClient unifi, CancellationToken ct) => Results.Ok(await unifi.Get(Target.Access, "doors", ct)));
        access.MapPost("/doors/{door}/unlock", async (string door, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Done(await unifi.Put(Target.Access, $"{await DoorPath(door, lookup, ct)}/unlock", null, ct))).NeverRetry();
        access.MapGet("/doors/{door}/lock-rule", async (string door, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok(await unifi.Get(Target.Access, $"{await DoorPath(door, lookup, ct)}/lock_rule", ct)));
        access.MapPut("/doors/{door}/lock-rule", async (string door, LockRuleInput input, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var body = new JsonObject { ["type"] = input.Type };
            if (input.Minutes is not null) body["interval"] = input.Minutes;
            return Done(await unifi.Put(Target.Access, $"{await DoorPath(door, lookup, ct)}/lock_rule", body, ct));
        }).NeverRetry();

        access.MapGet("/emergency", async (UnifiClient unifi, CancellationToken ct) => Results.Ok(await unifi.Get(Target.Access, "doors/settings/emergency", ct)));
        access.MapPut("/emergency", async (EmergencyInput input, UnifiClient unifi, CancellationToken ct) =>
            Done(await unifi.Put(Target.Access, "doors/settings/emergency", new JsonObject { ["lockdown"] = input.Lockdown, ["evacuation"] = input.Evacuation }, ct))).NeverRetry();

        MapVisitors(access.MapGroup("/visitors"));

        static async Task<string> DoorPath(string door, Lookup lookup, CancellationToken ct) =>
            $"doors/{UnifiClient.Segment(Lookup.Id(await lookup.Find(Target.Access, "doors", door, "door", ct, "name", "full_name")))}";
    }

    private static void MapVisitors(RouteGroupBuilder visitors)
    {
        visitors.MapGet("", async (UnifiClient unifi, CancellationToken ct) => Results.Ok((await unifi.GetAll(Target.Access, "visitors", ct)).ToJsonArray()));
        visitors.MapGet("/{visitor}", async (string visitor, UnifiClient unifi, CancellationToken ct) => Results.Ok(await unifi.Get(Target.Access, await Path(visitor, unifi, ct), ct)));

        visitors.MapPost("", async (VisitorInput input, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(input.FirstName) || string.IsNullOrWhiteSpace(input.LastName) || input.From is null || input.Until is null)
                throw UnifiException.Invalid("firstName, lastName, from and until are required.");
            if (input.LicensePlates is not null) _ = Plates.Clean(input.LicensePlates);
            var body = await Body(input with { Reason = input.Reason ?? "Others" }, unifi, lookup, ct);
            var created = await unifi.Post(Target.Access, "visitors", body, ct) ?? throw new UnifiException(FailureKind.Rejected, 502, "UniFi did not return the new visitor.");
            var path = $"visitors/{UnifiClient.Segment(Lookup.Id(created))}";
            await Credentials(path, input, unifi, ct);
            return Results.Created($"/api/access/{path}", await unifi.Get(Target.Access, path, ct));
        });

        visitors.MapPatch("/{visitor}", async (string visitor, VisitorInput input, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var path = await Path(visitor, unifi, ct);
            var body = await Body(input, unifi, lookup, ct);
            if (body.Count > 0) await unifi.Put(Target.Access, path, body, ct);
            await Credentials(path, input, unifi, ct);
            return Results.Ok(await unifi.Get(Target.Access, path, ct));
        });

        visitors.MapDelete("/{visitor}", async (string visitor, bool? permanent, UnifiClient unifi, CancellationToken ct) =>
        {
            await unifi.Delete(Target.Access, $"{await Path(visitor, unifi, ct)}{(permanent == true ? "?is_force=true" : "")}", ct);
            return Done();
        });

        visitors.MapDelete("/{visitor}/pin", async (string visitor, UnifiClient unifi, CancellationToken ct) =>
        {
            await unifi.Delete(Target.Access, $"{await Path(visitor, unifi, ct)}/pin_codes", ct);
            return Done();
        });

        static async Task<string> Path(string visitor, UnifiClient unifi, CancellationToken ct)
        {
            if (!visitor.Contains('@')) return $"visitors/{UnifiClient.Segment(visitor)}";
            var found = Lookup.Pick(await unifi.GetAll(Target.Access, "visitors", ct), visitor, "visitor", "email");
            return $"visitors/{UnifiClient.Segment(Lookup.Id(found))}";
        }

        static async Task<JsonObject> Body(VisitorInput input, UnifiClient unifi, Lookup lookup, CancellationToken ct)
        {
            var body = new JsonObject();
            Set("first_name", input.FirstName);
            Set("last_name", input.LastName);
            Set("email", input.Email);
            Set("mobile_phone", input.Phone);
            Set("visitor_company", input.Company);
            Set("visit_reason", input.Reason);
            Set("remarks", input.Remarks);
            if (input.From is { } from) body["start_time"] = from.ToUnixTimeSeconds();
            if (input.Until is { } until) body["end_time"] = until.ToUnixTimeSeconds();
            if (input.Doors is not null)
            {
                var doors = (await unifi.Get(Target.Access, "doors", ct)).Items().ToList();
                var groups = (await unifi.Get(Target.Access, "door_groups", ct)).Items().ToList();
                var resources = new JsonArray();
                foreach (var name in input.Doors)
                {
                    var item = Lookup.Pick(doors.Concat(groups), name, "door or door group", "name", "full_name");
                    resources.Add((JsonNode)new JsonObject { ["id"] = Lookup.Id(item), ["type"] = doors.Contains(item) ? "door" : "door_group" });
                }

                body["resources"] = resources;
            }

            return body;

            void Set(string name, string? value)
            {
                if (value is not null) body[name] = value;
            }
        }

        static async Task Credentials(string path, VisitorInput input, UnifiClient unifi, CancellationToken ct)
        {
            if (input.Pin is not null) await unifi.Put(Target.Access, $"{path}/pin_codes", new JsonObject { ["pin_code"] = input.Pin }, ct);
            if (input.LicensePlates is not null) await Plates.Replace(unifi, path, input.LicensePlates, ct);
            if (input.QrCode == true) await unifi.Put(Target.Access, $"{path}/qr_codes", null, ct);
            if (input.QrCode == false) await unifi.Delete(Target.Access, $"{path}/qr_codes", ct);
        }
    }
}
