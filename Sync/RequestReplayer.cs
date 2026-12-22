using System.Text;
using Microsoft.AspNetCore.Http.Features;
using UnifiBridge.Security;
using UnifiBridge.Unifi;

namespace UnifiBridge.Sync;

public sealed record ReplayResult(int Status, bool CanRetry, string? Error);

public sealed class RequestReplayer(IServiceScopeFactory scopes)
{
    private sealed class HasBody : IHttpRequestBodyDetectionFeature
    {
        public bool CanHaveBody => true;
    }

    public RequestDelegate? Pipeline { get; set; }

    public async Task<ReplayResult> Replay(ClaimedJob job, string body, CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        using var output = new MemoryStream();
        var split = job.Url.IndexOf('?');
        var context = new DefaultHttpContext { RequestServices = scope.ServiceProvider, RequestAborted = ct };
        context.MarkReplay();
        context.SetCaller(job.Caller);
        context.Request.Method = job.Method;
        context.Request.Scheme = "http";
        context.Request.Host = new HostString("localhost");
        context.Request.Path = split < 0 ? job.Url : job.Url[..split];
        context.Request.QueryString = split < 0 ? QueryString.Empty : new QueryString(job.Url[split..]);
        context.Response.Body = output;

        if (body.Length > 0)
        {
            var bytes = Encoding.UTF8.GetBytes(body);
            context.Request.Body = new MemoryStream(bytes);
            context.Request.ContentType = "application/json";
            context.Request.ContentLength = bytes.Length;
            context.Features.Set<IHttpRequestBodyDetectionFeature>(new HasBody());
        }

        await Pipeline!(context);
        await context.Response.CompleteAsync();
        ct.ThrowIfCancellationRequested();

        var status = context.Response.StatusCode;
        if (status < 400 || (status == 404 && HttpMethods.IsDelete(job.Method) && context.Failure() is not null)) return new ReplayResult(200, false, null);

        var failure = context.Failure();
        var text = failure?.Message ?? System.Text.Json.Nodes.JsonNode.Parse(output.Length > 0 ? Encoding.UTF8.GetString(output.ToArray()) : "{}").Text("error") ?? $"HTTP {status}";
        return new ReplayResult(status, failure is not null && RetryPolicy.CanRetry(RetryPolicy.For(context), failure), text);
    }
}
