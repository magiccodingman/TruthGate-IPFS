using Microsoft.EntityFrameworkCore;

namespace Test.TruthGate.Tests;

public sealed class FailureModeTests
{
    [Fact]
    public async Task Persistence_failure_does_not_reset_a_full_enforcement_window()
    {
        await using var store = await LimiterStore.CreateAsync();
        var limiter = await store.NewServiceAsync();
        for (var i = 0; i < 6; i++) Assert.True(limiter.TryAcquirePublic("192.0.2.49", store.Clock.GetUtcNow()));
        store.Interceptor.FailNext = true;
        await limiter.FlushAsync();
        Assert.False(limiter.TryAcquirePublic("192.0.2.49", store.Clock.GetUtcNow()));
        await limiter.FlushAsync();
        await using var db = store.Factory.CreateDbContext();
        Assert.Equal(6, (await db.IpMinuteCounters.SingleAsync()).PublicCalls);
    }
}
