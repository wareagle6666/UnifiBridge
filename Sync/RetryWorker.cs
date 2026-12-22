using System.Security.Cryptography;
using Microsoft.Extensions.Options;

namespace UnifiBridge.Sync;

public sealed class RetryWorker(JobStore jobs, RequestReplayer replayer, IOptions<SyncOptions> options, ILogger<RetryWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (!jobs.Enabled)
        {
            logger.LogWarning("Sync:ConnectionString is empty, so failed changes are not retried.");
            return;
        }

        var nextPurge = DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (replayer.Pipeline is not null)
                {
                    while (!ct.IsCancellationRequested && await jobs.Claim() is { } job) await Process(job, ct);
                    if (DateTime.UtcNow >= nextPurge)
                    {
                        await jobs.Purge();
                        nextPurge = DateTime.UtcNow.AddHours(6);
                    }
                }
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogError(ex, "The retry worker hit a problem and will try again.");
            }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(Math.Max(1, options.Value.PollSeconds)), ct);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task Process(ClaimedJob job, CancellationToken ct)
    {
        string body;
        try
        {
            body = jobs.Reveal(job.Body);
        }
        catch (CryptographicException)
        {
            await jobs.Finish(job.Id, "Failed", "The saved request cannot be decrypted. The folder in Sync:KeyPath was lost or changed.");
            return;
        }

        ReplayResult result;
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromMinutes(5));
        try
        {
            result = await replayer.Replay(job, body, limit.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            result = new ReplayResult(504, job.Repeatable, "The change took too long.");
        }

        if (result.Status < 400)
        {
            await jobs.Finish(job.Id, "Synced", null);
            logger.LogInformation("Sync job {Id} finished after {Attempts} attempts", job.Id, job.Attempts);
        }
        else if (result.CanRetry && job.Attempts < options.Value.MaxAttempts)
        {
            await jobs.Finish(job.Id, "Pending", result.Error, DateTime.UtcNow.Add(RetryMiddleware.Backoff(job.Attempts + 1)));
        }
        else
        {
            await jobs.Finish(job.Id, "Failed", result.Error);
            logger.LogWarning("Sync job {Id} failed: {Error}", job.Id, result.Error);
        }
    }
}
