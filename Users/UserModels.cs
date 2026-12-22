using System.Text.Json.Nodes;

namespace UnifiBridge.Users;

public sealed record UserInput(
    string? FirstName = null,
    string? LastName = null,
    string? Email = null,
    string? EmployeeNumber = null,
    DateTimeOffset? OnboardDate = null,
    bool? Active = null,
    string? Pin = null,
    List<string>? LicensePlates = null,
    List<string>? Policies = null,
    List<string>? Groups = null,
    ServicesInput? Services = null,
    bool? SendInvitation = null);

public sealed record ServicesInput(List<string>? Wifi = null, List<string>? Vpn = null, List<string>? EvStations = null);

public sealed record PinInput(string? Pin = null);

public sealed record NfcInput(string Token, bool ReplaceOwner = false);

public sealed record NameList(List<string> Items);

public sealed record NamedItem(string Id, string? Name);

public sealed record ServicesView(List<NamedItem> Wifi, List<NamedItem> Vpn, List<NamedItem> EvStations);

public sealed record UserView(
    string Id,
    string? Email,
    string? FirstName,
    string? LastName,
    string? EmployeeNumber,
    string? Status,
    bool HasPin,
    List<string> LicensePlates,
    List<string> NfcCards,
    List<NamedItem> Policies,
    List<NamedItem>? Groups = null,
    ServicesView? Services = null,
    List<string>? Warnings = null);

public sealed record UserPage(int Total, int Page, int PageSize, List<UserView> Items);
