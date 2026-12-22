using System.Security.Cryptography;
using System.Text;

namespace UnifiBridge.Security;

public enum Role
{
    Read,
    Write,
    Admin
}

public sealed record RequiresRole(Role Role);

public sealed class ApiKeyMiddleware
{
    private const int MinimumLength = 32;
    private readonly RequestDelegate next;
    private readonly List<(byte[] Hash, string Name, Role Role)> keys;

    public ApiKeyMiddleware(RequestDelegate next, IConfiguration configuration)
    {
        this.next = next;
        var configured = configuration.GetSection("ApiKeys").Get<ApiKeyOptions[]>() ?? [];
        if (configured.Length == 0 || configured.Any(key => key.Key.Length < MinimumLength))
            throw new InvalidOperationException($"Every entry in ApiKeys needs a Key of at least {MinimumLength} characters.");
        keys = [.. configured.Select(key => (Hash(key.Key), key.Name, Enum.Parse<Role>(key.Role, true)))];
    }

    public Task Invoke(HttpContext context)
    {
        if (context.IsReplay() || !context.Request.Path.StartsWithSegments("/api")) return next(context);

        var hash = Hash(context.Request.Headers["X-Api-Key"].ToString());
        var match = keys.FirstOrDefault(key => CryptographicOperations.FixedTimeEquals(key.Hash, hash));
        if (match.Name is null) return Refuse(context, 401, "Send a valid key in the X-Api-Key header.");

        var needed = context.GetEndpoint()?.Metadata.GetMetadata<RequiresRole>()?.Role
            ?? (HttpMethods.IsGet(context.Request.Method) || HttpMethods.IsHead(context.Request.Method) ? Role.Read : Role.Write);
        if (match.Role < needed) return Refuse(context, 403, $"This call needs a key with the {needed.ToString().ToLowerInvariant()} role.");

        context.SetCaller(match.Name);
        return next(context);
    }

    private static byte[] Hash(string value) => SHA256.HashData(Encoding.UTF8.GetBytes(value));

    private static Task Refuse(HttpContext context, int status, string message)
    {
        context.Response.StatusCode = status;
        return context.Response.WriteAsJsonAsync(new { error = message });
    }
}
