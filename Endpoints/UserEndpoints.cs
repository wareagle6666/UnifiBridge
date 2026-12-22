using System.Text.Json.Nodes;
using UnifiBridge.Security;
using UnifiBridge.Sync;
using UnifiBridge.Unifi;
using UnifiBridge.Users;
using static UnifiBridge.Endpoints.Common;

namespace UnifiBridge.Endpoints;

public static class UserEndpoints
{
    public static void MapUsers(this RouteGroupBuilder api)
    {
        var users = api.MapGroup("/users");

        users.MapGet("", async (string? search, bool? active, int? page, int? pageSize, UserService service, CancellationToken ct) =>
            Results.Ok(await service.List(search, active, page ?? 1, pageSize ?? 100, ct)));
        users.MapPost("", async (UserInput input, HttpContext context, UserService service, CancellationToken ct) =>
        {
            var user = await service.Create(input, context.IsReplay(), ct);
            return Results.Created($"/api/users/{user.Id}", user);
        }).AlwaysRetry();

        users.MapGet("/{user}", async (string user, UserService service, CancellationToken ct) => Results.Ok(await service.Get(user, ct)));
        users.MapPatch("/{user}", async (string user, UserInput input, HttpContext context, UserService service, CancellationToken ct) =>
            Results.Ok(await service.Update(user, input, context.IsReplay(), ct)));
        users.MapDelete("/{user}", async (string user, UserService service, CancellationToken ct) =>
        {
            await service.Delete(user, ct);
            return Done();
        });

        users.MapPut("/{user}/pin", async (string user, PinInput input, UserService service, CancellationToken ct) =>
            Results.Ok(new { pin = await service.SetPin(user, input.Pin, ct) }));
        users.MapPost("/{user}/pin/generate", async (string user, UserService service, CancellationToken ct) =>
            Results.Ok(new { pin = await service.SetPin(user, null, ct) }));
        users.MapDelete("/{user}/pin", async (string user, UserService service, CancellationToken ct) =>
        {
            await service.RemovePin(user, ct);
            return Done();
        });

        users.MapPut("/{user}/license-plates", async (string user, NameList plates, UserService service, CancellationToken ct) =>
            Results.Ok(new { licensePlates = await service.ReplacePlates(user, plates.Items, ct) }));
        users.MapPut("/{user}/license-plates/{plate}", async (string user, string plate, UserService service, CancellationToken ct) =>
            Results.Ok(new { licensePlates = await service.ChangePlate(user, plate, true, ct) }));
        users.MapDelete("/{user}/license-plates/{plate}", async (string user, string plate, UserService service, CancellationToken ct) =>
            Results.Ok(new { licensePlates = await service.ChangePlate(user, plate, false, ct) }));

        users.MapPut("/{user}/policies", async (string user, NameList policies, UserService service, CancellationToken ct) =>
            Results.Ok(new { policies = await service.ReplacePolicies(user, policies.Items, ct) }));
        users.MapPut("/{user}/policies/{policy}", async (string user, string policy, UserService service, CancellationToken ct) =>
            Results.Ok(new { policies = await service.ChangePolicy(user, policy, true, ct) }));
        users.MapDelete("/{user}/policies/{policy}", async (string user, string policy, UserService service, CancellationToken ct) =>
            Results.Ok(new { policies = await service.ChangePolicy(user, policy, false, ct) }));

        users.MapPut("/{user}/groups", async (string user, NameList groups, UserService service, CancellationToken ct) =>
            Results.Ok(new { groups = await service.ReplaceGroups(user, groups.Items, ct) }));
        users.MapPut("/{user}/groups/{group}", async (string user, string group, UserService service, CancellationToken ct) =>
            Results.Ok(new { groups = await service.ChangeGroup(user, group, true, ct) }));
        users.MapDelete("/{user}/groups/{group}", async (string user, string group, UserService service, CancellationToken ct) =>
            Results.Ok(new { groups = await service.ChangeGroup(user, group, false, ct) }));

        users.MapGet("/{user}/services", async (string user, UserService service, CancellationToken ct) => Results.Ok(await service.GetServices(user, ct)));
        users.MapPut("/{user}/services", async (string user, ServicesInput input, UserService service, CancellationToken ct) =>
            Results.Ok(await service.SetServices(user, input, ct)));

        users.MapPut("/{user}/nfc-cards", async (string user, NfcInput input, UserService service, CancellationToken ct) =>
        {
            await service.SetNfc(user, input, ct);
            return Done();
        });
        users.MapDelete("/{user}/nfc-cards/{token}", async (string user, string token, UserService service, CancellationToken ct) =>
        {
            await service.RemoveNfc(user, token, ct);
            return Done();
        });
        users.MapPost("/{user}/invitation", async (string user, UserService service, CancellationToken ct) =>
        {
            await service.Invite(user, ct);
            return Done();
        }).RetryWhenNotSent();

        api.MapGet("/services", async (UserService service, CancellationToken ct) => Results.Ok(await service.ServiceOptions(ct)));

        api.MapAccessResource("/groups", "user_groups", "group", "name", "full_name");
        api.MapGet("/groups/{group}/users", async (string group, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
            Results.Ok(await unifi.Get(Target.Access, $"{await GroupPath(group, lookup, ct)}/users", ct)));
        api.MapPut("/groups/{group}/policies", async (string group, NameList policies, UnifiClient unifi, Lookup lookup, CancellationToken ct) =>
        {
            var ids = await lookup.AccessIds("access_policies", policies.Items, "access policy", ct);
            var path = $"{await GroupPath(group, lookup, ct)}/access_policies";
            await unifi.Put(Target.Access, path, new JsonObject { ["access_policy_ids"] = JsonTools.Strings(ids) }, ct);
            return Results.Ok(await unifi.Get(Target.Access, path, ct));
        });
        api.MapPut("/groups/{group}/services", async (string group, ServicesInput input, UserService service, Lookup lookup, CancellationToken ct) =>
            Results.Ok(await service.SetServicesAt(await GroupPath(group, lookup, ct), input, ct)));

        static async Task<string> GroupPath(string group, Lookup lookup, CancellationToken ct) =>
            $"user_groups/{UnifiClient.Segment(Lookup.Id(await lookup.Find(Target.Access, "user_groups", group, "group", ct, "name", "full_name")))}";
    }
}
