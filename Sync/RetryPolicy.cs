using UnifiBridge.Unifi;

namespace UnifiBridge.Sync;

public enum RetryMode
{
    Never,
    WhenNotSent,
    Always
}

public sealed record RetryPolicy(RetryMode Mode)
{
    public static RetryMode For(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        var method = context.Request.Method;
        if (endpoint is null || HttpMethods.IsGet(method) || HttpMethods.IsHead(method)) return RetryMode.Never;
        return endpoint.Metadata.GetMetadata<RetryPolicy>()?.Mode ?? (HttpMethods.IsPost(method) ? RetryMode.Never : RetryMode.Always);
    }

    public static bool CanRetry(RetryMode mode, UnifiException failure) =>
        failure.Kind == FailureKind.NotSent && mode != RetryMode.Never
        || failure.Kind == FailureKind.Unknown && mode == RetryMode.Always;
}

public static class RetryExtensions
{
    public static RouteHandlerBuilder NeverRetry(this RouteHandlerBuilder builder) => builder.WithMetadata(new RetryPolicy(RetryMode.Never));
    public static RouteHandlerBuilder RetryWhenNotSent(this RouteHandlerBuilder builder) => builder.WithMetadata(new RetryPolicy(RetryMode.WhenNotSent));
    public static RouteHandlerBuilder AlwaysRetry(this RouteHandlerBuilder builder) => builder.WithMetadata(new RetryPolicy(RetryMode.Always));
}
