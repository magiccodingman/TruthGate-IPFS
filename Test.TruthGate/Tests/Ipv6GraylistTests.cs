using Microsoft.Extensions.DependencyInjection;
using System.Net;
using TruthGate_Web.Services;

namespace Test.TruthGate.Tests;

[Collection("TruthGateServerCollection")]
public sealed class Ipv6GraylistTests(SqliteTestFixture fixture)
{
    [Fact]
    public async Task ManualPrefixBan_Applies_To_All_Addresses_In_That_Prefix()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var service = server.Services.GetRequiredService<IRateLimiterService>();
        var client = new TestClient(server.CreateClient());
        Assert.True(await service.BanIpv6PrefixAsync("2001:db8:1:2::/64", TimeSpan.FromHours(1)));
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync("/ipfs/cat", ipv6: "2001:db8:1:2::1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync("/ipfs/cat", ipv6: "2001:db8:1:2::2")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/ipfs/cat", ipv6: "2001:db8:1:3::1")).StatusCode);
    }
}
