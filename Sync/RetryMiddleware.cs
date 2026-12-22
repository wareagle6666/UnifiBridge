using System.Data.Common;
using System.Text.Json;
using System.Text.Json.Nodes;
using UnifiBridge.Security;
using UnifiBridge.Unifi;

namespace UnifiBridge.Sync;

public sealed class RetryMiddleware(RequestDelegate next, JobStore jobs, ILogger<RetryMiddleware> logger)
{
    public async Task Invoke(HttpContext context)
    {
        var mode = RetryPolicy.For(context);
        if (!jobs.Enabled || mode == RetryMode.Never || context.IsReplay())
        {
            await next(context);
            return;
        }

        context.Request.EnableBuffering();
        using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
        var body = await reader.ReadToEndAsync(context.RequestAborted);
        context.Request.Body.Position = 0;
        var key = ResourceKey(context.Request, body);

        if (await HasPending(key))
        {
            var id = await Enqueue(context, key, body, mode, "Waiting for an earlier change to the same item.", DateTime.UtcNow);
            if (id is not null)
            {
                await Accepted(context, id.Value, "An earlier change to the same item is still waiting, so this one was queued behind it.");
                return;
            }
        }

        try
        {
            await next(context);
        }
        catch (UnifiException ex) when (RetryPolicy.CanRetry(mode, ex))
        {
            var id = await Enqueue(context, key, body, mode, ex.Message, DateTime.UtcNow.Add(Backoff(1)));
            if (id is null) throw;
            await Accepted(context, id.Value, ex.Message);
        }
    }

    public static TimeSpan Backoff(int attempt) => TimeSpan.FromSeconds(Math.Min(3600, 15 * Math.Pow(2, Math.Min(attempt, 10))));

    public static string ResourceKey(HttpRequest request, string body)
    {
        var parts = request.Path.Value!.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Length == 2 && HttpMethods.IsPost(request.Method) && parts[1].Equals("users", StringComparison.OrdinalIgnoreCase) && EmailIn(body) is { } email)
            return $"api/users/{email}".ToLowerInvariant();
        var depth = parts.Length > 1 && parts[1].ToLowerInvariant() is "users" or "groups" ? 3 : 4;
        return string.Join('/', parts.Take(depth)).ToLowerInvariant();
    }

    private static string? EmailIn(string body)
    {
        try
        {
            return (JsonNode.Parse(body, new JsonNodeOptions { PropertyNameCaseInsensitive = true }) as JsonObject).Text("email")?.Trim();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<bool> HasPending(string key)
    {
        try
        {
            return await jobs.HasPending(key);
        }
        catch (DbException ex)
        {
            logger.LogError(ex, "The retry database is not reachable. Changes are sent without a retry safety net.");
            return false;
        }
    }

    private async Task<long?> Enqueue(HttpContext context, string key, string body, RetryMode mode, string reason, DateTime dueAt)
    {
        try
        {
            var url = context.Request.Path.Value + context.Request.QueryString.Value;
            if (url.Length > 2000) return null;
            return await jobs.Enqueue(key, context.Request.Method, url, body, context.Caller(), mode == RetryMode.Always, reason, dueAt);
        }
        catch (DbException ex)
        {
            logger.LogError(ex, "The change could not be queued.");
            return null;
        }
    }

    private static Task Accepted(HttpContext context, long id, string reason)
    {
        context.Response.StatusCode = 202;
        context.Response.Headers.Location = $"/api/sync/{id}";
        return context.Response.WriteAsJsonAsync(new { status = "queued", syncId = id, reason, check = $"/api/sync/{id}" });
    }
}
