using UnifiBridge.Unifi;

namespace UnifiBridge.Security;

public static class ContextItems
{
    private static readonly object ReplayKey = new();
    private static readonly object CallerKey = new();
    private static readonly object FailureKey = new();

    public static bool IsReplay(this HttpContext context) => context.Items.ContainsKey(ReplayKey);
    public static void MarkReplay(this HttpContext context) => context.Items[ReplayKey] = true;
    public static string Caller(this HttpContext context) => context.Items[CallerKey] as string ?? "";
    public static void SetCaller(this HttpContext context, string name) => context.Items[CallerKey] = name;
    public static UnifiException? Failure(this HttpContext context) => context.Items[FailureKey] as UnifiException;
    public static void SetFailure(this HttpContext context, UnifiException failure) => context.Items[FailureKey] = failure;
}
