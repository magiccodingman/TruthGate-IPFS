using System.Net;

namespace Test.TruthGate.Tests;

[Collection("TruthGateServerCollection")]
public sealed class GatewayOverageTests(SqliteTestFixture fixture)
{
    [Fact]
    public async Task Exact_Overage_Allowance_Survives_A_Flush()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var client = new TestClient(server.CreateClient());
        for (var i = 0; i < 24; i++)
        {
            Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/ipfs/cat", "192.0.2.43")).StatusCode);
            if (i == 11) await client.FlushAsync();
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync("/ipfs/cat", "192.0.2.43")).StatusCode);
    }

    [Fact]
    public async Task ValidKey_AutoWhitelist_Bypasses_Gateway_Limits()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var client = new TestClient(server.CreateClient());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync("/ipfs/cat", "192.0.2.44", apiKey: TruthGateWebApplicationFactory.ValidAdminKey)).StatusCode);
        var responses = await client.BurstAsync("/ipfs/cat", 32, ip: "192.0.2.44");
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
    }
}
