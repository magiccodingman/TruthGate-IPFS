using Microsoft.Extensions.DependencyInjection;
using System.Net;
using TruthGate_Web.Services;

namespace Test.TruthGate.Tests;

[Collection("TruthGateServerCollection")]
public sealed class WhitelistUnbanTests(SqliteTestFixture fixture)
{
    [Fact]
    public async Task ManualWhitelist_Bypasses_Then_Removal_Reenables_Limits()
    {
        using var server = new TruthGateWebApplicationFactory(fixture, configure: options => options.Public.GlobalTiers = []);
        var service = server.Services.GetRequiredService<IRateLimiterService>();
        var client = new TestClient(server.CreateClient());
        await service.AddWhitelistIpAsync("192.0.2.50", reason: "test");
        var responses = await client.BurstAsync("/public/ping", 32, ip: "192.0.2.50");
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        Assert.True(await service.RemoveWhitelistIpAsync("192.0.2.50"));
        for (var i = 0; i < 6; i++) Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/public/ping", "192.0.2.50")).StatusCode);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync("/public/ping", "192.0.2.50")).StatusCode);
    }

    [Theory]
    [InlineData("198.51.100.23")]
    [InlineData("2001:db8::1234")]
    public async Task Unban_By_Ip_Clears_Forbidden_And_Resets_Recent_Usage(string ip)
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var service = server.Services.GetRequiredService<IRateLimiterService>();
        var client = new TestClient(server.CreateClient());
        for (var i = 0; i < 24; i++) Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/ipfs/cat", ip)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync("/ipfs/cat", ip)).StatusCode);
        await client.FlushAsync();
        Assert.True(service.IsBanned(ip));
        Assert.True(await service.UnbanIpAsync(ip));
        Assert.False(service.IsBanned(ip));
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/ipfs/cat", ip)).StatusCode);
    }
}
