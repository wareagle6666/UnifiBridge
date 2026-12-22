using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using UnifiBridge.Unifi;

namespace UnifiBridge.Users;

public sealed class UserService(UnifiClient unifi, Lookup lookup)
{
    private readonly ConcurrentDictionary<string, string> idsByEmail = new(StringComparer.OrdinalIgnoreCase);

    public async Task<UserPage> List(string? search, bool? active, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 500);
        var users = (await unifi.GetAll(Target.Access, "users?expand[]=access_policy", ct)).Select(user => View(user));
        if (active is not null) users = users.Where(user => (user.Status == "ACTIVE") == active);
        if (!string.IsNullOrWhiteSpace(search))
            users = users.Where(user => new[] { user.Email, $"{user.FirstName} {user.LastName}", user.EmployeeNumber }
                .Concat(user.LicensePlates)
                .Any(value => value?.Contains(search, StringComparison.OrdinalIgnoreCase) == true));

        var found = users.ToList();
        return new UserPage(found.Count, page, pageSize, [.. found.Skip((page - 1) * pageSize).Take(pageSize)]);
    }

    public async Task<UserView> Get(string user, CancellationToken ct, List<string>? warnings = null)
    {
        var id = Lookup.Id(await Find(user, ct));
        var profile = await unifi.Get(Target.Access, $"users/{UnifiClient.Segment(id)}?expand[]=access_policy", ct);
        var groups = await GroupsOf(id, ct);
        ServicesView? services = null;
        var notes = warnings ?? [];
        try
        {
            services = await Services($"users/{UnifiClient.Segment(id)}", ct);
        }
        catch (UnifiException ex) when (ex.Kind == FailureKind.Rejected)
        {
            notes.Add($"WiFi, VPN and EV assignments could not be read: {ex.Message}");
        }

        return View(profile!) with { Groups = groups, Services = services, Warnings = notes.Count > 0 ? notes : null };
    }

    public async Task<UserView> Create(UserInput input, bool replay, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(input.Email) || string.IsNullOrWhiteSpace(input.FirstName) || string.IsNullOrWhiteSpace(input.LastName))
            throw UnifiException.Invalid("firstName, lastName and email are required.");

        var existing = await FindByEmail(input.Email, ct);
        if (existing is not null && !replay) throw UnifiException.Conflict($"A user with the email {input.Email} already exists.");
        return await Save(existing is null ? null : Lookup.Id(existing), input, ct);
    }

    public async Task<UserView> Update(string user, UserInput input, bool replay, CancellationToken ct)
    {
        JsonNode? current;
        try
        {
            current = await Find(user, ct);
        }
        catch (UnifiException ex) when (replay && ex.Status == 404 && input.Email is not null)
        {
            current = await Find(input.Email, ct);
        }

        var id = Lookup.Id(current);
        if (input.Email is not null && await FindByEmail(input.Email, ct) is { } owner && Lookup.Id(owner) != id)
            throw UnifiException.Conflict($"Another user already has the email {input.Email}.");
        return await Save(id, input, ct);
    }

    public async Task Delete(string user, CancellationToken ct)
    {
        var current = await Find(user, ct);
        var path = $"users/{UnifiClient.Segment(Lookup.Id(current))}";
        if (current.Text("status") != "DEACTIVATED")
            await unifi.Put(Target.Access, path, new JsonObject { ["status"] = "DEACTIVATED" }, ct);
        await unifi.Delete(Target.Access, path, ct);
        if (Email(current) is { } email) idsByEmail.TryRemove(email, out _);
    }

    public async Task<string> SetPin(string user, string? pin, CancellationToken ct)
    {
        CheckPin(pin);
        var id = Lookup.Id(await Find(user, ct));
        pin ??= await GeneratePin(ct);
        await unifi.Put(Target.Access, $"users/{UnifiClient.Segment(id)}/pin_codes", new JsonObject { ["pin_code"] = pin }, ct);
        return pin;
    }

    public async Task RemovePin(string user, CancellationToken ct) =>
        await unifi.Delete(Target.Access, $"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}/pin_codes", ct);

    public async Task SetNfc(string user, NfcInput input, CancellationToken ct) =>
        await unifi.Put(Target.Access, $"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}/nfc_cards",
            new JsonObject { ["token"] = input.Token, ["force_add"] = input.ReplaceOwner }, ct);

    public async Task RemoveNfc(string user, string token, CancellationToken ct) =>
        await unifi.Put(Target.Access, $"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}/nfc_cards/delete",
            new JsonObject { ["token"] = token }, ct);

    public async Task<List<string>> ReplacePlates(string user, IEnumerable<string> plates, CancellationToken ct) =>
        await Plates.Replace(unifi, $"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}", plates, ct);

    public async Task<List<string>> ChangePlate(string user, string plate, bool add, CancellationToken ct)
    {
        var path = $"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}";
        var target = Plates.Normalize(plate);
        var current = Plates.Read(await unifi.Get(Target.Access, path, ct)).Select(item => item.Number).ToList();
        var exists = current.Any(item => Plates.Normalize(item) == target);
        if (add == exists) return current;
        return await Plates.Replace(unifi, path, add ? current.Append(plate) : current.Where(item => Plates.Normalize(item) != target), ct);
    }

    public async Task<List<NamedItem>> ReplacePolicies(string user, IEnumerable<string> policies, CancellationToken ct)
    {
        var ids = await lookup.AccessIds("access_policies", policies, "access policy", ct);
        var path = $"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}/access_policies";
        await unifi.Put(Target.Access, path, new JsonObject { ["access_policy_ids"] = JsonTools.Strings(ids) }, ct);
        return await OwnPolicies(path, ct);
    }

    public async Task<List<NamedItem>> ChangePolicy(string user, string policy, bool add, CancellationToken ct)
    {
        var id = (await lookup.AccessIds("access_policies", [policy], "access policy", ct))[0];
        var path = $"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}/access_policies";
        var current = await OwnPolicies(path, ct);
        if (current.Any(item => item.Id == id) == add) return current;
        var next = add ? current.Select(item => item.Id).Append(id) : current.Where(item => item.Id != id).Select(item => item.Id);
        await unifi.Put(Target.Access, path, new JsonObject { ["access_policy_ids"] = JsonTools.Strings(next) }, ct);
        return await OwnPolicies(path, ct);
    }

    public async Task<List<NamedItem>> ReplaceGroups(string user, IEnumerable<string> groups, CancellationToken ct)
    {
        var wanted = await lookup.AccessIds("user_groups", groups, "group", ct, "name", "full_name");
        var id = Lookup.Id(await Find(user, ct));
        await ApplyGroups(id, wanted, ct);
        return await GroupsOf(id, ct);
    }

    public async Task<List<NamedItem>> ChangeGroup(string user, string group, bool add, CancellationToken ct)
    {
        var groupId = (await lookup.AccessIds("user_groups", [group], "group", ct, "name", "full_name"))[0];
        var id = Lookup.Id(await Find(user, ct));
        var current = await GroupsOf(id, ct);
        if (current.Any(item => item.Id == groupId) == add) return current;
        await MoveGroup(groupId, id, add, ct);
        return await GroupsOf(id, ct);
    }

    public async Task<ServicesView> GetServices(string user, CancellationToken ct) =>
        await Services($"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}", ct);

    public async Task<object> SetServices(string user, ServicesInput input, CancellationToken ct) =>
        await SetServicesAt($"users/{UnifiClient.Segment(Lookup.Id(await Find(user, ct)))}", input, ct);

    public async Task<object> SetServicesAt(string path, ServicesInput input, CancellationToken ct)
    {
        var warnings = await ApplyServices(path, await ResolveServices(input, ct), ct);
        return new { services = await Services(path, ct), warnings = warnings.Count > 0 ? warnings : null };
    }

    public async Task<ServicesView> ServiceOptions(CancellationToken ct) =>
        ServicesFrom(await unifi.Get(Target.Access, "users/identity/assignments", ct));

    public async Task<ServicesView> Services(string path, CancellationToken ct) =>
        ServicesFrom(await unifi.Get(Target.Access, $"{path}/identity/assignments", ct));

    public async Task Invite(string user, CancellationToken ct) => await SendInvitation(Lookup.Id(await Find(user, ct)), ct);

    public async Task<JsonNode> Find(string user, CancellationToken ct)
    {
        if (user.Contains('@'))
            return await FindByEmail(user, ct) ?? throw UnifiException.NotFound($"No user has the email {user}.");
        return await unifi.Get(Target.Access, $"users/{UnifiClient.Segment(user)}", ct) ?? throw UnifiException.NotFound($"No user has the id {user}.");
    }

    private async Task<JsonNode?> FindByEmail(string email, CancellationToken ct)
    {
        email = email.Trim();
        if (idsByEmail.TryGetValue(email, out var id))
        {
            try
            {
                var known = await unifi.Get(Target.Access, $"users/{UnifiClient.Segment(id)}", ct);
                if (HasEmail(known, email)) return known;
            }
            catch (UnifiException ex) when (ex.Kind == FailureKind.Rejected && ex.Status is 400 or 404)
            {
            }

            idsByEmail.TryRemove(email, out _);
        }

        var matches = (await unifi.GetAll(Target.Access, "users", ct)).Where(user => HasEmail(user, email)).ToList();
        if (matches.Count > 1) throw UnifiException.Conflict($"More than one UniFi user has the email {email}. Use the id instead.");
        if (matches.Count == 0) return null;
        idsByEmail[email] = Lookup.Id(matches[0]);
        return matches[0];
    }

    private async Task<UserView> Save(string? id, UserInput input, CancellationToken ct)
    {
        CheckPin(input.Pin);
        if (input.LicensePlates is not null) _ = Plates.Clean(input.LicensePlates);
        var policies = input.Policies is null ? null : await lookup.AccessIds("access_policies", input.Policies, "access policy", ct);
        var groups = input.Groups is null ? null : await lookup.AccessIds("user_groups", input.Groups, "group", ct, "name", "full_name");
        var services = input.Services is null ? null : await ResolveServices(input.Services, ct);

        var profile = new JsonObject();
        if (input.FirstName is not null) profile["first_name"] = input.FirstName.Trim();
        if (input.LastName is not null) profile["last_name"] = input.LastName.Trim();
        if (input.Email is not null) profile["user_email"] = input.Email.Trim();
        if (input.EmployeeNumber is not null) profile["employee_number"] = input.EmployeeNumber;
        if (input.OnboardDate is not null) profile["onboard_time"] = input.OnboardDate.Value.ToUnixTimeSeconds();

        var done = new List<string>();
        var warnings = new List<string>();

        async Task Step(string name, bool needed, Func<Task> action)
        {
            if (!needed) return;
            try
            {
                await action();
                done.Add(name);
            }
            catch (UnifiException ex)
            {
                ex.FailedStep = name;
                ex.CompletedSteps = done;
                throw;
            }
        }

        if (id is null)
        {
            await Step("profile", true, async () =>
                id = Lookup.Id(await unifi.Post(Target.Access, "users", profile, ct) ?? throw new UnifiException(FailureKind.Rejected, 502, "UniFi did not return the new user.")));
            if (input.Active == false) profile = new JsonObject { ["status"] = "DEACTIVATED" };
            else profile = [];
        }
        else if (input.Active is { } active)
        {
            profile["status"] = active ? "ACTIVE" : "DEACTIVATED";
        }

        var path = $"users/{UnifiClient.Segment(id!)}";
        await Step(done.Count == 0 ? "profile" : "status", profile.Count > 0, () => unifi.Put(Target.Access, path, profile, ct));
        await Step("pin", input.Pin is not null, () => unifi.Put(Target.Access, $"{path}/pin_codes", new JsonObject { ["pin_code"] = input.Pin }, ct));
        await Step("licensePlates", input.LicensePlates is not null, () => Plates.Replace(unifi, path, input.LicensePlates!, ct));
        await Step("policies", policies is not null, () => unifi.Put(Target.Access, $"{path}/access_policies", new JsonObject { ["access_policy_ids"] = JsonTools.Strings(policies!) }, ct));
        await Step("groups", groups is not null, () => ApplyGroups(id!, groups!, ct));
        await Step("services", services is not null, async () => warnings.AddRange(await ApplyServices(path, services!, ct)));
        await Step("invitation", input.SendInvitation == true, () => SendInvitation(id!, ct));
        return await Get(id!, ct, warnings);
    }

    private async Task SendInvitation(string id, CancellationToken ct)
    {
        var result = await unifi.Post(Target.Access, "users/identity/invitations", new JsonArray(new JsonObject { ["user_id"] = id }), ct);
        if (result.Items().FirstOrDefault() is { } failure)
            throw new UnifiException(FailureKind.Rejected, 400, failure.Text("error_msg") ?? "UniFi could not send the invitation.", failure.Text("error_code"));
    }

    private async Task<string> GeneratePin(CancellationToken ct)
    {
        var result = await unifi.Post(Target.Access, "credentials/pin_codes", null, ct);
        return result is JsonValue value
            ? value.ToString()
            : throw new UnifiException(FailureKind.Rejected, 502, "UniFi did not return a PIN.", "UNEXPECTED_RESPONSE");
    }

    private async Task<List<NamedItem>> OwnPolicies(string path, CancellationToken ct) =>
        Named(await unifi.Get(Target.Access, $"{path}?only_user_policies=true", ct));

    private async Task<List<NamedItem>> GroupsOf(string userId, CancellationToken ct)
    {
        var found = new List<NamedItem>();
        foreach (var group in (await unifi.Get(Target.Access, "user_groups", ct)).Items().ToList())
        {
            var members = await unifi.Get(Target.Access, $"user_groups/{UnifiClient.Segment(Lookup.Id(group))}/users", ct);
            if (members.Items().Any(member => member.Text("id") == userId)) found.Add(new NamedItem(Lookup.Id(group), group.Text("name")));
        }

        return found;
    }

    private async Task ApplyGroups(string userId, List<string> wanted, CancellationToken ct)
    {
        var current = (await GroupsOf(userId, ct)).Select(group => group.Id).ToList();
        foreach (var group in wanted.Except(current)) await MoveGroup(group, userId, true, ct);
        foreach (var group in current.Except(wanted)) await MoveGroup(group, userId, false, ct);
    }

    private Task MoveGroup(string groupId, string userId, bool add, CancellationToken ct) =>
        unifi.Post(Target.Access, $"user_groups/{UnifiClient.Segment(groupId)}/users{(add ? "" : "/delete")}", JsonTools.Strings([userId]), ct);

    private async Task<Dictionary<string, List<string>>> ResolveServices(ServicesInput input, CancellationToken ct)
    {
        var options = await ServiceOptions(ct);
        var result = new Dictionary<string, List<string>>();
        Add("wifi", input.Wifi, options.Wifi);
        Add("vpn", input.Vpn, options.Vpn);
        Add("ev_station", input.EvStations, options.EvStations);
        return result;

        void Add(string type, List<string>? wanted, List<NamedItem> available)
        {
            if (wanted is null) return;
            var nodes = available.Select(item => (JsonNode)new JsonObject { ["id"] = item.Id, ["name"] = item.Name }).ToList();
            result[type] = [.. wanted.Select(value => Lookup.Id(Lookup.Pick(nodes, value, $"{type} service", "name"))).Distinct()];
        }
    }

    private async Task<List<string>> ApplyServices(string path, Dictionary<string, List<string>> wanted, CancellationToken ct)
    {
        foreach (var (type, ids) in wanted)
            await unifi.Post(Target.Access, $"{path}/identity/assignments",
                new JsonObject { ["resource_type"] = type, ["resource_ids"] = JsonTools.Strings(ids) }, ct);

        var current = await Services(path, ct);
        var warnings = new List<string>();
        foreach (var (type, ids) in wanted)
        {
            var actual = type switch { "wifi" => current.Wifi, "vpn" => current.Vpn, _ => current.EvStations };
            var missing = ids.Except(actual.Select(item => item.Id)).ToList();
            var extra = actual.Where(item => !ids.Contains(item.Id)).Select(item => item.Name ?? item.Id).ToList();
            if (missing.Count > 0) warnings.Add($"UniFi did not assign every requested {type} service.");
            if (extra.Count > 0) warnings.Add($"Still assigned, possibly through a group: {type} {string.Join(", ", extra)}.");
        }

        return warnings;
    }

    private static void CheckPin(string? pin)
    {
        if (pin is not null && (pin.Length < 4 || !pin.All(char.IsAsciiDigit)))
            throw UnifiException.Invalid("A PIN must be at least 4 digits. Use DELETE to remove it.");
    }

    private static string? Email(JsonNode? user) => user.Text("user_email", "email");

    private static bool HasEmail(JsonNode? user, string email) =>
        string.Equals(user.Text("user_email"), email, StringComparison.OrdinalIgnoreCase)
        || string.Equals(user.Text("email"), email, StringComparison.OrdinalIgnoreCase);

    private static List<NamedItem> Named(JsonNode? items) =>
        [.. items.Items().Where(item => item.Text("deleted") != "true").Select(item => new NamedItem(Lookup.Id(item), item.Text("name", "short_name")))];

    private static ServicesView ServicesFrom(JsonNode? data) =>
        new(Named(data?["wifi"]), Named(data?["vpn"]), Named(data?["ev_station"] ?? data?["evstation"]));

    private static UserView View(JsonNode user) => new(
        Lookup.Id(user),
        Email(user),
        user.Text("first_name"),
        user.Text("last_name"),
        user.Text("employee_number"),
        user.Text("status"),
        user["pin_code"] is JsonObject pin ? pin.Count > 0 : user.Text("pin_code") is not null,
        [.. Plates.Read(user).Select(plate => plate.Number)],
        [.. user["nfc_cards"].Items().Select(card => card.Text("token")).OfType<string>()],
        Named(user["access_policies"]));
}
