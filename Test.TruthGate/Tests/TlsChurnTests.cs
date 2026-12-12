using Microsoft.AspNetCore.Http;
using System.Net;

namespace Test.TruthGate.Tests;

public sealed class TlsChurnTests
{
    [Fact]
    public async Task New_connections_trigger_a_persisted_ban_but_reused_connections_do_not()
    {
        await using var store = await LimiterStore.CreateAsync();
        store.Options.TlsChurn.Enabled = true;
        store.Options.TlsChurn.NewConnectionsPerSec = 3;
        store.Options.TlsChurn.ObserveSeconds = 3;
        var limiter = await store.NewServiceAsync();
        for (var i = 0; i < 12; i++)
        {
            var context = RateLimiterLifecycleTests.Request("192.0.2.51");
            context.Connection.Id = "same-connection";
            await limiter.TrackTlsChurnAsync(context);
        }
        Assert.False(limiter.IsBanned("192.0.2.51"));
        for (var i = 0; i < 10; i++)
        {
            var context = RateLimiterLifecycleTests.Request("192.0.2.52");
            context.Connection.Id = "connection-" + i;
            await limiter.TrackTlsChurnAsync(context);
        }
        Assert.True(limiter.IsBanned("192.0.2.52"));
        var restarted = await store.NewServiceAsync();
        Assert.True(restarted.IsBanned("192.0.2.52"));
    }
}
