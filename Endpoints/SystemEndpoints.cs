using System.Text.Json;
using System.Text.Json.Nodes;
using UnifiBridge.Security;
using UnifiBridge.Sync;
using UnifiBridge.Unifi;
using static UnifiBridge.Endpoints.Common;

namespace UnifiBridge.Endpoints;

public static class SystemEndpoints
{
    private static readonly string[] Statuses = ["Pending", "Running", "Synced", "Failed", "Cancelled"];

    public static void MapSystem(this RouteGroupBuilder api)
    {
        api.MapGet("/status", async (UnifiClient unifi, JobStore jobs, CancellationToken ct) =>
        {
            var checks = await Task.WhenAll(
                Check("access", () => unifi.Get(Target.Access, "users?page_num=1&page_size=1", ct)),
                Check("network", () => unifi.Get(Target.Network, "info", ct)),
                Check("networkClassic", () => unifi.Get(Target.NetworkClassic, "api/self/sites", ct)),
                Check("protect", () => unifi.Get(Target.Protect, "meta/info", ct)),
                Check("protectPrivate", () => unifi.Get(Target.ProtectPrivate, "nvr", ct)),
                Check("retryDatabase", async () => jobs.Enabled ? await jobs.List(null, 1) : throw UnifiException.Invalid("Sync:ConnectionString is empty.")));
            return Results.Ok(checks.ToDictionary(check => check.Name, check => check.Result));
        });

        var sync = api.MapGroup("/sync").AddEndpointFilter(async (context, next) =>
            context.HttpContext.RequestServices.GetRequiredService<JobStore>().Enabled
                ? await next(context)
                : Results.Json(new { error = "Retries are off because Sync:ConnectionString is empty." }, statusCode: 409));

        sync.MapGet("", async (string? status, int? take, JobStore jobs) =>
        {
            if (status is not null && !Statuses.Contains(status, StringComparer.OrdinalIgnoreCase)) throw UnifiException.Invalid($"status must be one of: {string.Join(", ", Statuses)}.");
            return Results.Ok(await jobs.List(status, take ?? 50));
        });
        sync.MapGet("/{id:long}", async (long id, JobStore jobs) =>
            await jobs.Get(id) is { } job ? Results.Ok(job) : throw UnifiException.NotFound($"Sync job {id} does not exist."));
        sync.MapPost("/{id:long}/retry", async (long id, JobStore jobs) =>
            await jobs.Requeue(id) ? Done() : throw UnifiException.Conflict("Only pending or failed jobs can be retried."));
        sync.MapDelete("/{id:long}", async (long id, JobStore jobs) =>
            await jobs.Cancel(id) ? Done() : throw UnifiException.Conflict("Only pending or failed jobs can be cancelled.")).NeverRetry();

        api.MapMethods("/raw/{app}/{**path}", ["GET", "POST", "PUT", "PATCH", "DELETE"], async (string app, string path, HttpContext context, UnifiClient unifi, CancellationToken ct) =>
        {
            var target = app.ToLowerInvariant() switch
            {
                "access" => Target.Access,
                "console" => Target.Console,
                _ => throw UnifiException.NotFound("Use /api/raw/access/... or /api/raw/console/...")
            };
            using var reader = new StreamReader(context.Request.Body);
            var text = await reader.ReadToEndAsync(ct);
            JsonNode? body;
            try
            {
                body = text.Length == 0 ? null : JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                throw UnifiException.Invalid("The body is not valid JSON.");
            }

            var escaped = string.Join('/', path.Split('/').Select(UnifiClient.Segment));
            return Done(await unifi.Send(new HttpMethod(context.Request.Method), target, escaped + context.Request.QueryString, body, ct));
        }).WithMetadata(new RequiresRole(Role.Admin)).NeverRetry();
    }

    private static async Task<(string Name, string Result)> Check<T>(string name, Func<Task<T>> action)
    {
        try
        {
            await action();
            return (name, "ok");
        }
        catch (UnifiException ex)
        {
            return (name, ex.Message);
        }
        catch (System.Data.Common.DbException ex)
        {
            return (name, $"Database error {ex.ErrorCode}. The log has the details.");
        }
    }
}
