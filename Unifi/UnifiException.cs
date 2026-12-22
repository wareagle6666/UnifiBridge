namespace UnifiBridge.Unifi;

public enum FailureKind
{
    Rejected,
    NotSent,
    Unknown
}

public sealed class UnifiException(FailureKind kind, int status, string message, string? code = null, Exception? inner = null)
    : Exception(message, inner)
{
    public FailureKind Kind { get; } = kind;
    public int Status { get; } = status;
    public string? Code { get; } = code;
    public string? FailedStep { get; set; }
    public IReadOnlyList<string>? CompletedSteps { get; set; }

    public static UnifiException NotFound(string message) => new(FailureKind.Rejected, 404, message, "NOT_FOUND");
    public static UnifiException Conflict(string message) => new(FailureKind.Rejected, 409, message, "CONFLICT");
    public static UnifiException Invalid(string message) => new(FailureKind.Rejected, 400, message, "INVALID");
}
