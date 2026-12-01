using System.Net;

namespace Test.TruthGate.Tests;

[Collection("TruthGateServerCollection")]
public sealed class PublicLimitedTests(SqliteTestFixture fixture)
{
    [Fact]
    public async Task Exceed_PerMinute_Triggers_429_And_Then_The_Soft_Ban()
    {
        using var server = new TruthGateWebApplicationFactory(fixture, configure: options => options.Public.GlobalTiers = []);
        var client = new TestClient(server.CreateClient());
        for (var i = 0; i < 6; i++) Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/public/ping", "192.0.2.45")).StatusCode);
        using var denied = await client.SendAsync("/public/ping", "192.0.2.45");
        Assert.Equal(HttpStatusCode.TooManyRequests, denied.StatusCode);
        Assert.Equal(TimeSpan.FromSeconds(60), denied.Headers.RetryAfter!.Delta);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync("/public/ping", "192.0.2.45")).StatusCode);
    }

    [Fact]
    public async Task Tier_Tightens_When_Global_Load_High_And_Persists_Across_Flush()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var client = new TestClient(server.CreateClient());
        for (var i = 1; i <= 10; i++)
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/public/ping", $"198.51.100.{i}")).StatusCode);
        await client.FlushAsync();
        for (var i = 0; i < 4; i++) Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/public/ping", "192.0.2.46")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync("/public/ping", "192.0.2.46")).StatusCode);
    }
}
