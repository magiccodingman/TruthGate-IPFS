using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using System.Net;
using TruthGate_Web.Security;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;

namespace Test.TruthGate.Tests;

public sealed class RateLimiterLifecycleTests
{
    [Fact]
    public async Task Successful_flush_preserves_live_windows_and_does_not_persist_twice()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        for (var i = 0; i < 12; i++) Assert.True(limiter.TryAcquireGateway("192.0.2.10", store.Clock.GetUtcNow(), 10, 2));
        Assert.Equal((12, 2), limiter.GetGatewayUsage("192.0.2.10", store.Clock.GetUtcNow(), 10));
        await limiter.FlushAsync();
        await limiter.FlushAsync();
        Assert.Equal((12, 2), limiter.GetGatewayUsage("192.0.2.10", store.Clock.GetUtcNow(), 10));
        Assert.Equal(12, limiter.GetGlobalLastHourTotal(store.Clock.GetUtcNow()));
        Assert.False(limiter.TryAcquireGateway("192.0.2.10", store.Clock.GetUtcNow(), 10, 2));
        await using var db = store.Factory.CreateDbContext();
        var row = await db.IpMinuteCounters.SingleAsync();
        Assert.Equal(12, row.GatewayCalls);
        Assert.Equal(2, row.GatewayOverageUsed);
        Assert.Equal(12, (await db.GlobalMinuteCounters.SingleAsync()).TotalCalls);

        var restarted = await store.NewServiceAsync();
        Assert.Equal((12, 2), restarted.GetGatewayUsage("::ffff:192.0.2.10", store.Clock.GetUtcNow(), 10));
        Assert.False(restarted.TryAcquireGateway("192.0.2.10", store.Clock.GetUtcNow(), 10, 2));
    }

    [Fact]
    public async Task Failed_flush_keeps_pending_usage_until_recovery()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        for (var i = 0; i < 3; i++) await limiter.RecordFailureAsync(Request("192.0.2.11"));
        store.Interceptor.FailNext = true;
        await limiter.FlushAsync();
        Assert.Equal(3, limiter.GetGlobalLastHourTotal(store.Clock.GetUtcNow()));
        await using (var db = store.Factory.CreateDbContext()) Assert.Empty(await db.IpMinuteCounters.ToListAsync());
        await limiter.FlushAsync();
        await limiter.FlushAsync();
        await using (var db = store.Factory.CreateDbContext()) Assert.Equal(3, (await db.IpMinuteCounters.SingleAsync()).PublicCalls);
        for (var i = 0; i < 3; i++) Assert.True(limiter.TryAcquirePublic("192.0.2.11", store.Clock.GetUtcNow()));
        Assert.False(limiter.TryAcquirePublic("192.0.2.11", store.Clock.GetUtcNow()));
    }

    [Fact]
    public async Task Concurrent_increments_during_a_flush_are_neither_lost_nor_duplicated()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        for (var i = 0; i < 4; i++) Assert.True(limiter.TryAcquireGateway("192.0.2.12", store.Clock.GetUtcNow(), 100, 100));
        store.Interceptor.PauseNext = true;
        var firstFlush = limiter.FlushAsync();
        await store.Interceptor.Entered.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Parallel.For(0, 24, _ => Assert.True(limiter.TryAcquireGateway("192.0.2.12", store.Clock.GetUtcNow(), 100, 100)));
        store.Interceptor.Release.TrySetResult();
        await firstFlush;
        await Task.WhenAll(limiter.FlushAsync(), limiter.FlushAsync());
        Assert.Equal((28, 0), limiter.GetGatewayUsage("192.0.2.12", store.Clock.GetUtcNow(), 100));
        await using var db = store.Factory.CreateDbContext();
        Assert.Equal(28, (await db.IpMinuteCounters.SingleAsync()).GatewayCalls);
        Assert.Equal(28, (await db.GlobalMinuteCounters.SingleAsync()).TotalCalls);
    }

    [Fact]
    public async Task Concurrent_admission_respects_the_exact_gateway_and_public_allowances()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        var gatewayAllowed = 0;
        Parallel.For(0, 32, _ =>
        {
            if (limiter.TryAcquireGateway("192.0.2.13", store.Clock.GetUtcNow(), 4, 8)) Interlocked.Increment(ref gatewayAllowed);
        });
        Assert.Equal(12, gatewayAllowed);
        Assert.Equal((12, 8), limiter.GetGatewayUsage("192.0.2.13", store.Clock.GetUtcNow(), 4));
        var publicAllowed = 0;
        Parallel.For(0, 24, _ =>
        {
            if (limiter.TryAcquirePublic("192.0.2.14", store.Clock.GetUtcNow())) Interlocked.Increment(ref publicAllowed);
        });
        Assert.Equal(6, publicAllowed);
        await limiter.FlushAsync();
        Assert.False(limiter.TryAcquireGateway("192.0.2.13", store.Clock.GetUtcNow(), 4, 8));
        Assert.False(limiter.TryAcquirePublic("192.0.2.14", store.Clock.GetUtcNow()));
    }

    [Fact]
    public async Task Overage_is_consumed_once_and_expires_after_the_rolling_hour()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        for (var i = 0; i < 5; i++) Assert.True(limiter.TryAcquireGateway("192.0.2.15", store.Clock.GetUtcNow(), 2, 3));
        Assert.False(limiter.TryAcquireGateway("192.0.2.15", store.Clock.GetUtcNow(), 2, 3));
        await limiter.FlushAsync();
        store.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.True(limiter.TryAcquireGateway("192.0.2.15", store.Clock.GetUtcNow(), 2, 3));
        Assert.True(limiter.TryAcquireGateway("192.0.2.15", store.Clock.GetUtcNow(), 2, 3));
        Assert.False(limiter.TryAcquireGateway("192.0.2.15", store.Clock.GetUtcNow(), 2, 3));
        store.Clock.Advance(TimeSpan.FromMinutes(59));
        for (var i = 0; i < 5; i++) Assert.True(limiter.TryAcquireGateway("192.0.2.15", store.Clock.GetUtcNow(), 2, 3));
        Assert.False(limiter.TryAcquireGateway("192.0.2.15", store.Clock.GetUtcNow(), 2, 3));
    }

    [Fact]
    public async Task Bad_key_history_spans_unflushed_minutes_and_is_not_double_counted_after_flush()
    {
        await using var store = await LimiterStore.CreateAsync();
        store.Options.Admin.MaxBadKeyPerIpPer24h = 3;
        var limiter = await store.NewServiceAsync();
        var firstRequest = Request("192.0.2.16");
        await limiter.RecordFailureAsync(firstRequest, "invalid", true);
        await limiter.RecordFailureAsync(firstRequest, "invalid", true);
        await limiter.FlushAsync();
        Assert.Equal(1, limiter.GetAdminBadKeyCalls("192.0.2.16", store.Clock.GetUtcNow()));
        store.Clock.Advance(TimeSpan.FromMinutes(1));
        await limiter.RecordFailureAsync(Request("192.0.2.16"), "invalid", true);
        Assert.False(limiter.IsBanned("192.0.2.16"));
        store.Clock.Advance(TimeSpan.FromMinutes(1));
        await limiter.RecordFailureAsync(Request("192.0.2.16"), "invalid", true);
        Assert.Equal(3, limiter.GetAdminBadKeyCalls("192.0.2.16", store.Clock.GetUtcNow()));
        Assert.True(limiter.IsBanned("192.0.2.16"));
        await limiter.FlushAsync();
        var restarted = await store.NewServiceAsync();
        Assert.True(restarted.IsBanned("192.0.2.16"));
        Assert.Equal(3, restarted.GetAdminBadKeyCalls("192.0.2.16", store.Clock.GetUtcNow()));
    }

    [Fact]
    public async Task Active_bans_and_whitelists_are_restored_with_the_same_decisions()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        await limiter.BanIpAsync("2001:db8::10", TimeSpan.FromHours(1));
        await limiter.AddWhitelistIpAsync("192.0.2.17", expiresUtc: store.Clock.GetUtcNow().AddHours(1));
        await limiter.BanIpv6PrefixAsync("2001:db8:1:2::99/64", TimeSpan.FromHours(1));
        await limiter.AddWhitelistIpv6PrefixAsync("2001:db8:3:4::/64");
        var restarted = await store.NewServiceAsync();
        Assert.True(restarted.IsBanned("2001:db8::10"));
        Assert.True(restarted.IsBanned("2001:db8:1:2::1234"));
        Assert.True(await restarted.IsWhitelistedAsync("::ffff:192.0.2.17"));
        Assert.True(await restarted.IsWhitelistedPrefixAsync("2001:db8:3:4::ffff/64"));
    }

    [Fact]
    public async Task Whitelist_expiry_is_enforced_during_lookup_and_after_restart()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        await limiter.BanIpAsync("192.0.2.18", TimeSpan.FromHours(2));
        await limiter.AddWhitelistIpAsync("192.0.2.18", expiresUtc: store.Clock.GetUtcNow().AddMinutes(1));
        await limiter.AddWhitelistIpv6PrefixAsync("2001:db8:5:6::/64", expiresUtc: store.Clock.GetUtcNow().AddMinutes(-1));
        Assert.False(limiter.IsBanned("192.0.2.18"));
        Assert.False(await limiter.IsWhitelistedPrefixAsync("2001:db8:5:6::/64"));
        store.Clock.Advance(TimeSpan.FromMinutes(1));
        Assert.False(await limiter.IsWhitelistedAsync("192.0.2.18"));
        Assert.True(limiter.IsBanned("192.0.2.18"));
        var restarted = await store.NewServiceAsync();
        Assert.False(await restarted.IsWhitelistedAsync("192.0.2.18"));
        Assert.True(restarted.IsBanned("192.0.2.18"));
    }

    [Fact]
    public async Task Plain_and_mapped_IPv4_share_policy_and_whitelist_upserts()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        await limiter.BanIpAsync("192.0.2.19", TimeSpan.FromHours(1));
        Assert.True(limiter.IsBanned("192.0.2.19"));
        Assert.True(limiter.IsBanned("::ffff:192.0.2.19"));
        Assert.True(await limiter.UnbanIpAsync("::ffff:192.0.2.19"));
        Assert.False(limiter.IsBanned("192.0.2.19"));
        await limiter.AddWhitelistIpAsync("::ffff:192.0.2.19");
        await limiter.AddWhitelistIpAsync("192.0.2.19", reason: "updated");
        await using (var db = store.Factory.CreateDbContext())
        {
            var whitelist = await db.Whitelists.SingleAsync();
            Assert.Equal("192.0.2.19", whitelist.Ip);
            Assert.Equal("updated", whitelist.Reason);
        }
        Assert.True(await limiter.RemoveWhitelistIpAsync("::ffff:192.0.2.19"));
        Assert.False(await limiter.IsWhitelistedAsync("192.0.2.19"));
        Assert.False(await limiter.BanIpv6PrefixAsync("::ffff:192.0.2.19/64", TimeSpan.FromHours(1)));
        Assert.False(await limiter.AddWhitelistIpv6PrefixAsync("2001:db8::/48"));
    }

    [Fact]
    public async Task Legacy_mapped_policy_rows_are_hydrated_and_removable()
    {
        await using var store = await LimiterStore.CreateAsync();
        await using (var db = store.Factory.CreateDbContext())
        {
            db.Bans.Add(new Ban { Ip = "::ffff:192.0.2.20", CreatedUtc = store.Clock.GetUtcNow(), ExpiresUtc = store.Clock.GetUtcNow().AddHours(1) });
            db.Whitelists.Add(new Whitelist { Ip = "::ffff:192.0.2.21", CreatedUtc = store.Clock.GetUtcNow() });
            await db.SaveChangesAsync();
        }
        var limiter = await store.NewServiceAsync();
        Assert.True(limiter.IsBanned("192.0.2.20"));
        Assert.True(await limiter.IsWhitelistedAsync("192.0.2.21"));
        Assert.True(await limiter.UnbanIpAsync("192.0.2.20"));
        Assert.True(await limiter.RemoveWhitelistIpAsync("192.0.2.21"));
    }

    [Fact]
    public async Task Removing_one_ban_preserves_other_active_bans_for_the_address()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        await limiter.BanIpAsync("192.0.2.22", TimeSpan.FromHours(1));
        await limiter.BanIpAsync("192.0.2.22", TimeSpan.FromHours(2));
        var (bans, _) = await limiter.GetBansAsync(1, 10);
        Assert.True(await limiter.UnbanByIdAsync(bans.Single(x => x.ExpiresUtc == store.Clock.GetUtcNow().AddHours(2)).Id));
        Assert.True(limiter.IsBanned("192.0.2.22"));
        store.Clock.Advance(TimeSpan.FromHours(1));
        Assert.False(limiter.IsBanned("192.0.2.22"));
    }

    [Fact]
    public async Task Purge_removes_only_expired_policy_and_preserves_future_and_permanent_rows()
    {
        await using var store = await LimiterStore.CreateAsync();
        store.Options.Retention.PurgeExpiredBanAfterDays = 0;
        var now = store.Clock.GetUtcNow();
        await using (var db = store.Factory.CreateDbContext())
        {
            db.Bans.AddRange(new Ban { Ip = "192.0.2.23", CreatedUtc = now, ExpiresUtc = now.AddHours(-1) },
                new Ban { Ip = "192.0.2.24", CreatedUtc = now, ExpiresUtc = now.AddYears(3) });
            db.Whitelists.AddRange(new Whitelist { Ip = "192.0.2.25", CreatedUtc = now, ExpiresUtc = now.AddHours(-1) },
                new Whitelist { Ip = "192.0.2.26", CreatedUtc = now, ExpiresUtc = now.AddYears(3) },
                new Whitelist { Ip = "192.0.2.27", CreatedUtc = now });
            db.GracePairs.AddRange(new GracePair { Ip = "192.0.2.28", KeyHash = "expired", ExpiresUtc = now.AddHours(-1) },
                new GracePair { Ip = "192.0.2.28", KeyHash = "future", ExpiresUtc = now.AddYears(3) });
            await db.SaveChangesAsync();
        }
        var worker = new RateLimiterPurgeWorker(store.Factory, Options.Create(store.Options),
            NullLogger<RateLimiterPurgeWorker>.Instance, store.Clock);
        await worker.PurgeOnceAsync();
        await using var check = store.Factory.CreateDbContext();
        Assert.Equal("192.0.2.24", (await check.Bans.SingleAsync()).Ip);
        Assert.Equal(new[] { "192.0.2.26", "192.0.2.27" }, await check.Whitelists.OrderBy(x => x.Ip).Select(x => x.Ip).ToArrayAsync());
        Assert.Equal("future", (await check.GracePairs.SingleAsync()).KeyHash);
    }

    [Fact]
    public async Task Expired_clean_windows_are_evicted_but_failed_deltas_remain_retryable()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        Assert.True(limiter.TryAcquireGateway("192.0.2.29", store.Clock.GetUtcNow(), 10, 10));
        await limiter.FlushAsync();
        store.Clock.Advance(TimeSpan.FromHours(2));
        await limiter.FlushAsync();
        Assert.Equal(0, limiter.GetGlobalLastHourTotal(store.Clock.GetUtcNow()));
        Assert.Equal(0, CounterBucketCount(limiter));
        Assert.True(limiter.TryAcquireGateway("192.0.2.29", store.Clock.GetUtcNow(), 10, 10));
        store.Interceptor.FailNext = true;
        await limiter.FlushAsync();
        store.Clock.Advance(TimeSpan.FromHours(2));
        await limiter.FlushAsync();
        Assert.Equal(0, CounterBucketCount(limiter));
        await using var db = store.Factory.CreateDbContext();
        Assert.Equal(2, await db.IpMinuteCounters.SumAsync(x => x.GatewayCalls));
    }

    private static int CounterBucketCount(RateLimiterService limiter)
    {
        var field = typeof(RateLimiterService).GetField("_ipMinute", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        return ((System.Collections.IDictionary)field.GetValue(limiter)!).Count;
    }

    internal static DefaultHttpContext Request(string ip)
    {
        var context = new DefaultHttpContext();
        context.Connection.RemoteIpAddress = IPAddress.Parse(ip);
        return context;
    }
}

internal sealed class LimiterStore : IAsyncDisposable
{
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "truthgate-rate-regression", Guid.NewGuid().ToString("N"));
    private readonly MemoryCache _cache = new(new MemoryCacheOptions());
    public ManualClock Clock { get; } = new();
    public RateLimiterOptions Options { get; } = new();
    public FlushInterceptor Interceptor { get; } = new();
    public TestRateDbFactory Factory { get; private set; } = default!;

    public static async Task<LimiterStore> CreateAsync()
    {
        var store = new LimiterStore();
        Directory.CreateDirectory(store._directory);
        store.Options.Public.PerIpPerMinute = 6;
        store.Options.Public.GlobalTiers = [];
        store.Options.TlsChurn.Enabled = false;
        var options = new DbContextOptionsBuilder<RateLimiterDbContext>()
            .UseSqlite($"Data Source={Path.Combine(store._directory, "rate.db")};Pooling=False")
            .AddInterceptors(store.Interceptor).Options;
        store.Factory = new TestRateDbFactory(options);
        await using var db = store.Factory.CreateDbContext();
        await db.Database.EnsureCreatedAsync();
        return store;
    }

    public async Task<RateLimiterService> NewServiceAsync()
    {
        var service = new RateLimiterService(_cache, Factory, Microsoft.Extensions.Options.Options.Create(Options),
            NullLogger<RateLimiterService>.Instance, Clock);
        await service.InitializeAsync();
        return service;
    }

    public ValueTask DisposeAsync()
    {
        _cache.Dispose();
        Directory.Delete(_directory, true);
        return ValueTask.CompletedTask;
    }
}

internal sealed class TestRateDbFactory(DbContextOptions<RateLimiterDbContext> options) : IDbContextFactory<RateLimiterDbContext>
{
    public RateLimiterDbContext CreateDbContext() => new(options);
    public Task<RateLimiterDbContext> CreateDbContextAsync(CancellationToken cancellationToken = default) => Task.FromResult(CreateDbContext());
}

internal sealed class ManualClock : TimeProvider
{
    private DateTimeOffset _now = new(2027, 1, 1, 12, 0, 0, TimeSpan.Zero);
    public override DateTimeOffset GetUtcNow() => _now;
    public void Advance(TimeSpan amount) => _now += amount;
}

internal sealed class FlushInterceptor : SaveChangesInterceptor
{
    public bool FailNext { get; set; }
    public bool PauseNext { get; set; }
    public TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
        InterceptionResult<int> result, CancellationToken cancellationToken = default)
    {
        if (FailNext)
        {
            FailNext = false;
            throw new IOException("Injected local persistence failure.");
        }
        if (PauseNext)
        {
            PauseNext = false;
            Entered.TrySetResult();
            await Release.Task.WaitAsync(cancellationToken);
        }
        return result;
    }
}
