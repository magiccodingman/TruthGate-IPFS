using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using TruthGate_Web.Security;

namespace Test.TruthGate.Tests;

[Collection("TruthGateServerCollection")]
public sealed class PersistenceWriteBehindTests(SqliteTestFixture fixture)
{
    [Fact]
    public async Task Flush_Persists_Counters()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var client = new TestClient(server.CreateClient());
        for (var i = 0; i < 3; i++) await client.SendAsync("/public/ping", "192.0.2.47");
        await client.FlushAsync();
        await using var db = server.Services.GetRequiredService<IDbContextFactory<RateLimiterDbContext>>().CreateDbContext();
        Assert.Equal(3, await db.IpMinuteCounters.Where(x => x.Ip == "192.0.2.47").SumAsync(x => x.PublicCalls));
    }

    [Fact]
    public async Task Ban_Persists_And_Is_Enforced_After_Restart()
    {
        string databasePath;
        using (var server = new TruthGateWebApplicationFactory(fixture))
        {
            databasePath = server.DatabasePath;
            var client = new TestClient(server.CreateClient());
            for (var i = 0; i < 24; i++) Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/ipfs/cat", "192.0.2.48")).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync("/ipfs/cat", "192.0.2.48")).StatusCode);
        }
        using var restarted = new TruthGateWebApplicationFactory(fixture, databasePath);
        var restartedClient = new TestClient(restarted.CreateClient());
        Assert.Equal(HttpStatusCode.Forbidden, (await restartedClient.SendAsync("/ipfs/cat", "192.0.2.48")).StatusCode);
    }
}
