using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using System.Globalization;
using TruthGate_Web.Security;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Services;

public sealed class RateLimiterFlushWorker : BackgroundService
{
    private readonly RateLimiterService _service;
    public RateLimiterFlushWorker(IRateLimiterService service) => _service = (RateLimiterService)service;

    public override async Task StartAsync(CancellationToken cancellationToken)
    {
        // Program migrates the database before hosted services start. Do not accept
        // traffic with empty policy state when initialization fails.
        await _service.InitializeAsync(cancellationToken);
        await base.StartAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                await _service.FlushAsync(stoppingToken);
                await Task.Delay(TimeSpan.FromSeconds(7), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await _service.FlushAsync(cancellationToken);
    }
}

public sealed class RateLimiterPurgeWorker(IDbContextFactory<RateLimiterDbContext> database,
    IOptions<RateLimiterOptions> options, ILogger<RateLimiterPurgeWorker> logger, TimeProvider? clock = null) : BackgroundService
{
    private readonly TimeProvider _clock = clock ?? TimeProvider.System;

    internal async Task PurgeOnceAsync(CancellationToken cancellationToken = default)
    {
        await using var db = await database.CreateDbContextAsync(cancellationToken);
        var now = _clock.GetUtcNow();
        var older = TimeUtils.MinuteBucketUtc(now.AddDays(-Math.Max(0, options.Value.Retention.PurgeOlderThanDays)));
        var expiredBansOlder = now.AddDays(-Math.Max(0, options.Value.Retention.PurgeExpiredBanAfterDays));
        await using var tx = await db.Database.BeginTransactionAsync(cancellationToken);
        await db.IpMinuteCounters.Where(x => x.MinuteBucket.CompareTo(older) < 0).ExecuteDeleteAsync(cancellationToken);
        await db.GlobalMinuteCounters.Where(x => x.MinuteBucket.CompareTo(older) < 0).ExecuteDeleteAsync(cancellationToken);
        // EF applies the Unix-millisecond value converters. Never compare these INTEGER
        // columns to an ISO timestamp string: SQLite orders the storage classes differently.
        await db.Bans.Where(x => x.ExpiresUtc < expiredBansOlder).ExecuteDeleteAsync(cancellationToken);
        await db.Whitelists.Where(x => x.ExpiresUtc != null && x.ExpiresUtc < now).ExecuteDeleteAsync(cancellationToken);
        // GracePairs keeps its legacy TEXT representation. julianday handles offsets and
        // the historical SQLite timestamp format without changing the persisted schema.
        var isoNow = now.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        await db.Database.ExecuteSqlInterpolatedAsync(
            $"DELETE FROM GracePairs WHERE julianday(ExpiresUtc) < julianday({isoNow})", cancellationToken);
        await tx.CommitAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                try { await PurgeOnceAsync(stoppingToken); }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { break; }
                catch (Exception ex) { logger.LogError(ex, "RateLimiter purge loop error"); }
                await Task.Delay(TimeSpan.FromHours(24), stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { }
    }
}
