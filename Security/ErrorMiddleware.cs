using UnifiBridge.Unifi;

namespace UnifiBridge.Security;

public sealed class ErrorMiddleware(RequestDelegate next, ILogger<ErrorMiddleware> logger)
{
    public async Task Invoke(HttpContext context)
    {
        try
        {
            await next(context);
        }
        catch (UnifiException ex)
        {
            context.SetFailure(ex);
            await Write(context, ex.Status, new
            {
                error = ex.Message,
                code = ex.Code,
                outcomeUnknown = ex.Kind == FailureKind.Unknown && !HttpMethods.IsGet(context.Request.Method) ? true : (bool?)null,
                failedStep = ex.FailedStep,
                completedSteps = ex.CompletedSteps
            });
        }
        catch (BadHttpRequestException ex)
        {
            await Write(context, ex.StatusCode, new { error = ex.InnerException?.Message ?? ex.Message, code = "INVALID" });
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Unhandled error on {Method} {Endpoint}", context.Request.Method, context.GetEndpoint()?.DisplayName);
            await Write(context, 500, new { error = "Something went wrong inside the API. The log has the details." });
        }
    }

    private static Task Write(HttpContext context, int status, object body)
    {
        if (context.Response.HasStarted) return Task.CompletedTask;
        context.Response.Clear();
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(body);
    }
}
