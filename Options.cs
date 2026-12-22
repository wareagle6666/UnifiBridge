namespace UnifiBridge;

public sealed class UnifiOptions
{
    public string ConsoleUrl { get; set; } = "";
    public string AccessUrl { get; set; } = "";
    public string ConsoleApiKey { get; set; } = "";
    public string AccessToken { get; set; } = "";
    public string Username { get; set; } = "";
    public string Password { get; set; } = "";
    public string Site { get; set; } = "default";
    public int TimeoutSeconds { get; set; } = 20;
    public bool AllowSelfSigned { get; set; }
    public string[] CertificateSha256 { get; set; } = [];
}

public sealed class SyncOptions
{
    public string ConnectionString { get; set; } = "";
    public string KeyPath { get; set; } = "keys";
    public int MaxAttempts { get; set; } = 12;
    public int PollSeconds { get; set; } = 10;
    public int RetentionDays { get; set; } = 14;
    public bool Enabled => !string.IsNullOrWhiteSpace(ConnectionString);
}

public sealed class ApiKeyOptions
{
    public string Name { get; set; } = "";
    public string Role { get; set; } = "read";
    public string Key { get; set; } = "";
}
