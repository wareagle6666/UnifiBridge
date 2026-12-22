using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.Extensions.Options;

namespace UnifiBridge.Unifi;

public enum Target
{
    Access,
    Network,
    NetworkClassic,
    Protect,
    ProtectPrivate,
    Console
}

public sealed record UnifiFile(byte[] Content, string ContentType);

public sealed class NotSentException(string message, Exception inner) : IOException(message, inner);

public sealed class UnifiClient : IDisposable
{
    private const int PageSize = 100;
    private readonly HttpClient http;
    private readonly UnifiOptions options;
    private readonly SemaphoreSlim loginLock = new(1, 1);
    private volatile Session? session;

    private sealed record Session(string Cookie, string? Csrf);

    public UnifiClient(IOptions<UnifiOptions> options)
    {
        this.options = options.Value;
        http = new HttpClient(CreateHandler(this.options)) { Timeout = TimeSpan.FromSeconds(this.options.TimeoutSeconds) };
    }

    public string DefaultSite => options.Site;

    public Task<JsonNode?> Get(Target target, string path, CancellationToken ct) => Send(HttpMethod.Get, target, path, null, ct);
    public Task<JsonNode?> Post(Target target, string path, JsonNode? body, CancellationToken ct) => Send(HttpMethod.Post, target, path, body, ct);
    public Task<JsonNode?> Put(Target target, string path, JsonNode? body, CancellationToken ct) => Send(HttpMethod.Put, target, path, body, ct);
    public Task<JsonNode?> Patch(Target target, string path, JsonNode? body, CancellationToken ct) => Send(HttpMethod.Patch, target, path, body, ct);
    public Task<JsonNode?> Delete(Target target, string path, CancellationToken ct) => Send(HttpMethod.Delete, target, path, null, ct);

    public async Task<JsonNode?> Send(HttpMethod method, Target target, string path, JsonNode? body, CancellationToken ct)
    {
        using var response = await SendCore(method, target, path, body, ct);
        var text = await ReadBody(response, ct);
        return Unwrap(target, response.StatusCode, text);
    }

    public async Task<UnifiFile> Download(Target target, string path, CancellationToken ct)
    {
        using var response = await SendCore(HttpMethod.Get, target, path, null, ct);
        if (!response.IsSuccessStatusCode) Unwrap(target, response.StatusCode, await ReadBody(response, ct));
        var content = await Guard(() => response.Content.ReadAsByteArrayAsync(ct), ct);
        return new UnifiFile(content, response.Content.Headers.ContentType?.ToString() ?? "application/octet-stream");
    }

    public async Task<List<JsonNode>> GetAll(Target target, string path, CancellationToken ct)
    {
        var items = new List<JsonNode>();
        var separator = path.Contains('?') ? '&' : '?';

        for (var page = 1; ; page++)
        {
            var query = target == Target.Access
                ? $"page_num={page}&page_size={PageSize}"
                : $"offset={items.Count}&limit={PageSize}";
            using var response = await SendCore(HttpMethod.Get, target, $"{path}{separator}{query}", null, ct);
            var text = await ReadBody(response, ct);
            var data = Unwrap(target, response.StatusCode, text);
            var batch = data.Items().ToList();
            items.AddRange(batch);

            var root = JsonNode.Parse(text);
            var total = target == Target.Access ? root?["pagination"]?["total"] : root?["totalCount"];
            if (batch.Count == 0 || total is null || items.Count >= total.GetValue<long>()) return items;
        }
    }

    public static string Segment(string value)
    {
        if (string.IsNullOrWhiteSpace(value) || value is "." or "..") throw UnifiException.Invalid("The identifier in the URL is not valid.");
        return Uri.EscapeDataString(value);
    }

    private async Task<HttpResponseMessage> SendCore(HttpMethod method, Target target, string path, JsonNode? body, CancellationToken ct)
    {
        var json = body?.ToJsonString();
        var useSession = options.Username.Length > 0 && target is (Target.NetworkClassic or Target.ProtectPrivate or Target.Console)
            && !(target == Target.Console && path.Contains("/integration/", StringComparison.Ordinal));
        var current = useSession ? session ?? await Login(null, ct) : null;
        var response = await Guard(() => http.SendAsync(Build(method, target, path, json, current), ct), ct);

        if (useSession && response.StatusCode == HttpStatusCode.Unauthorized)
        {
            response.Dispose();
            current = await Login(current, ct);
            response = await Guard(() => http.SendAsync(Build(method, target, path, json, current), ct), ct);
        }

        if (current is not null && Header(response, "X-Updated-CSRF-Token") is { } csrf)
            session = current with { Csrf = csrf };

        return response;
    }

    private HttpRequestMessage Build(HttpMethod method, Target target, string path, string? json, Session? current)
    {
        var request = new HttpRequestMessage(method, BaseUrl(target) + path);
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
        request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("*/*", 0.5));
        if (json is not null) request.Content = new StringContent(json, Encoding.UTF8, "application/json");

        if (target == Target.Access)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.AccessToken);
        }
        else if (current is not null)
        {
            request.Headers.TryAddWithoutValidation("Cookie", current.Cookie);
            if (current.Csrf is not null) request.Headers.TryAddWithoutValidation("X-CSRF-Token", current.Csrf);
        }
        else
        {
            request.Headers.TryAddWithoutValidation("X-API-KEY", options.ConsoleApiKey);
        }

        return request;
    }

    private string BaseUrl(Target target)
    {
        var console = options.ConsoleUrl.TrimEnd('/');
        return target switch
        {
            Target.Access => options.AccessUrl.TrimEnd('/') + "/api/v1/developer/",
            Target.Network => console + "/proxy/network/integration/v1/",
            Target.NetworkClassic => console + "/proxy/network/",
            Target.Protect => console + "/proxy/protect/integration/v1/",
            Target.ProtectPrivate => console + "/proxy/protect/api/",
            _ => console + "/"
        };
    }

    private async Task<Session> Login(Session? expired, CancellationToken ct)
    {
        await loginLock.WaitAsync(ct);
        try
        {
            if (session is { } existing && !ReferenceEquals(existing, expired) && existing.Cookie != expired?.Cookie) return existing;

            var body = new JsonObject { ["username"] = options.Username, ["password"] = options.Password, ["rememberMe"] = true };
            using var request = new HttpRequestMessage(HttpMethod.Post, options.ConsoleUrl.TrimEnd('/') + "/api/auth/login")
            {
                Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json")
            };

            HttpResponseMessage response;
            try
            {
                response = await Guard(() => http.SendAsync(request, ct), ct);
            }
            catch (UnifiException ex) when (ex.Kind == FailureKind.Unknown)
            {
                throw new UnifiException(FailureKind.NotSent, 503, ex.Message, ex.Code, ex);
            }

            using (response)
            {
                if (response.StatusCode == HttpStatusCode.TooManyRequests || (int)response.StatusCode >= 500)
                    throw new UnifiException(FailureKind.NotSent, 503, "The UniFi console is not accepting logins right now.", "LOGIN_UNAVAILABLE");
                if (!response.IsSuccessStatusCode || !response.Headers.TryGetValues("Set-Cookie", out var cookies))
                    throw new UnifiException(FailureKind.Rejected, 502, "UniFi refused the configured Username and Password. Use a local admin account without two-factor sign-in.", "LOGIN_REFUSED");

                var cookie = string.Join("; ", cookies.Select(value => value.Split(';', 2)[0]));
                var created = new Session(cookie, Header(response, "X-Updated-CSRF-Token") ?? Header(response, "X-CSRF-Token"));
                session = created;
                return created;
            }
        }
        finally
        {
            loginLock.Release();
        }
    }

    private static string? Header(HttpResponseMessage response, string name) =>
        response.Headers.TryGetValues(name, out var values) ? values.FirstOrDefault() : null;

    private static Task<string> ReadBody(HttpResponseMessage response, CancellationToken ct) =>
        Guard(() => response.Content.ReadAsStringAsync(ct), ct);

    private static async Task<T> Guard<T>(Func<Task<T>> action, CancellationToken ct)
    {
        try
        {
            return await action();
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new UnifiException(FailureKind.Unknown, 504, "UniFi did not answer in time.", "TIMEOUT", ex);
        }
        catch (HttpRequestException ex)
        {
            for (Exception? cause = ex; cause is not null; cause = cause.InnerException)
                if (cause is NotSentException)
                    throw new UnifiException(FailureKind.NotSent, 503, "UniFi could not be reached.", "UNREACHABLE", ex);

            if (ex.HttpRequestError == HttpRequestError.SecureConnectionError)
                throw new UnifiException(FailureKind.Rejected, 502, "The UniFi certificate is not trusted. Set Unifi:CertificateSha256 or Unifi:AllowSelfSigned.", "CERTIFICATE", ex);

            throw new UnifiException(FailureKind.Unknown, 502, "The connection to UniFi was lost.", "CONNECTION_LOST", ex);
        }
    }

    private static JsonNode? Unwrap(Target target, HttpStatusCode status, string text)
    {
        JsonNode? root = null;
        if (text.Length > 0)
        {
            try
            {
                root = JsonNode.Parse(text);
            }
            catch (JsonException)
            {
                if ((int)status is >= 200 and < 300)
                    throw new UnifiException(FailureKind.Rejected, 502, "UniFi returned something that is not JSON. Check the configured URLs.", "UNEXPECTED_RESPONSE");
            }
        }

        var envelope = root as JsonObject;
        var code = target == Target.Access ? envelope.Text("code") : (envelope?["meta"]).Text("msg") ?? envelope.Text("code", "name");
        var message = envelope.Text("msg", "message", "error") ?? (envelope?["meta"]).Text("msg");
        var http = (int)status;

        if (http is 429 or 503)
            throw new UnifiException(FailureKind.NotSent, 503, message ?? "UniFi is busy or restarting.", code);
        if (http is 502 or 504)
            throw new UnifiException(FailureKind.Unknown, 502, message ?? "The UniFi application is not responding.", code);

        var failed = http is < 200 or >= 300
            || (target == Target.Access && code is not null && code != "SUCCESS")
            || (envelope?["meta"]).Text("rc") is "error";

        if (failed) throw new UnifiException(FailureKind.Rejected, MapStatus(http, code), message ?? $"UniFi answered with HTTP {http}.", code);

        if (target == Target.Access && envelope is not null) return envelope["data"]?.DeepClone();
        if (envelope?["meta"] is JsonObject meta && meta["rc"] is not null) return envelope["data"]?.DeepClone();
        return root;
    }

    private static int MapStatus(int http, string? code)
    {
        if (http is 401 or 403) return 502;
        if (code is not null)
        {
            if (code.Contains("AUTH_FAILED") || code.Contains("TOKEN") || code.Contains("LoginRequired") || code.Contains("NoPermission")) return 502;
            if (code.Contains("NOT_FOUND") || code.Contains("NOT_EXIST") || code.Contains("IdInvalid")) return 404;
            if (code.Contains("ALREADY") || code.Contains("DUPLICATE") || code.Contains("Duplicate")) return 409;
        }

        if (http >= 500) return 502;
        return http is 404 or 409 or 422 ? http : 400;
    }

    private static SocketsHttpHandler CreateHandler(UnifiOptions options)
    {
        var pins = options.CertificateSha256
            .Select(pin => pin.Replace(":", "").Replace(" ", "").ToUpperInvariant())
            .Where(pin => pin.Length > 0)
            .ToHashSet();

        return new SocketsHttpHandler
        {
            UseCookies = false,
            UseProxy = false,
            AllowAutoRedirect = false,
            PooledConnectionLifetime = TimeSpan.FromMinutes(5),
            ConnectCallback = Connect,
            SslOptions = new SslClientAuthenticationOptions
            {
                RemoteCertificateValidationCallback = (_, certificate, _, errors) =>
                {
                    if (certificate is null) return false;
                    if (pins.Count > 0) return pins.Contains(Convert.ToHexString(SHA256.HashData(certificate.GetRawCertData())));
                    return errors == SslPolicyErrors.None || options.AllowSelfSigned;
                }
            }
        };
    }

    private static async ValueTask<Stream> Connect(SocketsHttpConnectionContext context, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        try
        {
            await socket.ConnectAsync(context.DnsEndPoint, limit.Token);
            return new NetworkStream(socket, true);
        }
        catch (Exception ex) when (ex is SocketException || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            socket.Dispose();
            throw new NotSentException("Connection failed.", ex);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        http.Dispose();
        loginLock.Dispose();
    }
}
