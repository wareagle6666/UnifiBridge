using System.Data;
using Dapper;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace UnifiBridge.Sync;

public sealed class SyncJob
{
    public long Id { get; set; }
    public string Status { get; set; } = "";
    public string Method { get; set; } = "";
    public string Url { get; set; } = "";
    public string Caller { get; set; } = "";
    public int Attempts { get; set; }
    public string? LastError { get; set; }
    public DateTime CreatedAt { get; set; }
    public DateTime? NextAttemptAt { get; set; }
    public DateTime? FinishedAt { get; set; }
}

public sealed class ClaimedJob
{
    public long Id { get; set; }
    public string Method { get; set; } = "";
    public string Url { get; set; } = "";
    public string? Body { get; set; }
    public string Caller { get; set; } = "";
    public int Attempts { get; set; }
    public bool Repeatable { get; set; }
}

public sealed class JobStore(IOptions<SyncOptions> options, IDataProtectionProvider protection)
{
    private readonly IDataProtector protector = protection.CreateProtector("UnifiBridge.SyncJob");

    public bool Enabled => options.Value.Enabled;

    public Task<long> Enqueue(string resourceKey, string method, string url, string body, string caller, bool repeatable, string? error, DateTime dueAt) =>
        Run(db => db.QuerySingleAsync<long>(Procedure("dbo.UnifiJob_Enqueue", new
        {
            ResourceKey = resourceKey,
            Method = method,
            Url = url,
            Body = body.Length == 0 ? null : protector.Protect(body),
            Caller = caller,
            Repeatable = repeatable,
            LastError = error,
            NextAttemptAt = dueAt
        })));

    public Task<bool> HasPending(string resourceKey) =>
        Run(db => db.QuerySingleAsync<bool>(Procedure("dbo.UnifiJob_HasPending", new { ResourceKey = resourceKey })));

    public Task<ClaimedJob?> Claim() =>
        Run(db => db.QuerySingleOrDefaultAsync<ClaimedJob?>(Procedure("dbo.UnifiJob_Claim", new { LeaseSeconds = 600 })));

    public string Reveal(string? body) => body is null ? "" : protector.Unprotect(body);

    public Task Finish(long id, string status, string? error, DateTime? nextAttemptAt = null) =>
        Run(db => db.ExecuteAsync(Procedure("dbo.UnifiJob_Finish", new { Id = id, Status = status, LastError = error, NextAttemptAt = nextAttemptAt })));

    public Task<SyncJob?> Get(long id) =>
        Run(db => db.QuerySingleOrDefaultAsync<SyncJob?>(Procedure("dbo.UnifiJob_Get", new { Id = id })));

    public async Task<List<SyncJob>> List(string? status, int take) =>
        [.. await Run(db => db.QueryAsync<SyncJob>(Procedure("dbo.UnifiJob_List", new { Status = status, Take = Math.Clamp(take, 1, 500) })))];

    public Task<bool> Requeue(long id) =>
        Run(db => db.QuerySingleAsync<bool>(Procedure("dbo.UnifiJob_Requeue", new { Id = id })));

    public Task<bool> Cancel(long id) =>
        Run(db => db.QuerySingleAsync<bool>(Procedure("dbo.UnifiJob_Cancel", new { Id = id })));

    public Task Purge() =>
        Run(db => db.ExecuteAsync(Procedure("dbo.UnifiJob_Purge", new { options.Value.RetentionDays })));

    private static CommandDefinition Procedure(string name, object parameters) =>
        new(name, parameters, commandType: CommandType.StoredProcedure);

    private async Task<T> Run<T>(Func<IDbConnection, Task<T>> action)
    {
        await using var connection = new SqlConnection(options.Value.ConnectionString);
        await connection.OpenAsync();
        return await action(connection);
    }
}
