using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.DataProtection;
using UnifiBridge;
using UnifiBridge.Endpoints;
using UnifiBridge.Security;
using UnifiBridge.Sync;
using UnifiBridge.Unifi;
using UnifiBridge.Users;

var builder = WebApplication.CreateBuilder(args);

builder.WebHost.ConfigureKestrel(kestrel => kestrel.Limits.MaxRequestBodySize = 1_048_576);
builder.Services.Configure<UnifiOptions>(builder.Configuration.GetSection("Unifi"));
builder.Services.Configure<SyncOptions>(builder.Configuration.GetSection("Sync"));
builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
builder.Services.ConfigureHttpJsonOptions(options =>
{
    options.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    options.SerializerOptions.DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull;
    options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
});

var keyPath = Path.Combine(builder.Environment.ContentRootPath, builder.Configuration["Sync:KeyPath"] ?? "keys");
builder.Services.AddDataProtection().SetApplicationName("UnifiBridge").PersistKeysToFileSystem(new DirectoryInfo(keyPath));

builder.Services.AddSingleton<UnifiClient>();
builder.Services.AddSingleton<Lookup>();
builder.Services.AddSingleton<UserService>();
builder.Services.AddSingleton<JobStore>();
builder.Services.AddSingleton<RequestReplayer>();
builder.Services.AddHostedService<RetryWorker>();

var app = builder.Build();
var replayer = app.Services.GetRequiredService<RequestReplayer>();

((IApplicationBuilder)app).Use(next =>
{
    replayer.Pipeline = next;
    return next;
});
app.UseRouting();
app.UseMiddleware<ErrorMiddleware>();
app.UseMiddleware<ApiKeyMiddleware>();
app.UseMiddleware<RetryMiddleware>();

app.MapGet("/health", () => Results.Ok(new { status = "ok" }));

var api = app.MapGroup("/api");
api.MapUsers();
api.MapAccess();
api.MapNetwork();
api.MapHotspot();
api.MapProtect();
api.MapSystem();

app.Run();
