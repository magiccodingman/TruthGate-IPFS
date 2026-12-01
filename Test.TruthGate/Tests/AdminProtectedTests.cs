using System.Net;

namespace Test.TruthGate.Tests;

[Collection("TruthGateServerCollection")]
public sealed class AdminProtectedTests(SqliteTestFixture fixture)
{
    [Fact]
    public async Task ValidKey_Bypasses_Anonymous_Limits()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var client = new TestClient(server.CreateClient());
        var responses = await client.BurstAsync("/admin/secret", 32, ip: "192.0.2.40", apiKey: TruthGateWebApplicationFactory.ValidAdminKey);
        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
    }

    [Fact]
    public async Task InvalidKey_Threshold_Bans()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var client = new TestClient(server.CreateClient());
        for (var i = 0; i < 2; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.SendAsync("/admin/secret", "192.0.2.41", apiKey: "invalid")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync("/admin/secret", "192.0.2.41", apiKey: "invalid")).StatusCode);
        await client.FlushAsync();
        Assert.Equal(HttpStatusCode.Forbidden, (await client.SendAsync("/admin/secret", "192.0.2.41", apiKey: "invalid")).StatusCode);
    }

    [Fact]
    public async Task Missing_And_Invalid_Keys_Have_Identical_Unauthorized_Bodies()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var client = new TestClient(server.CreateClient());
        using var missing = await client.SendAsync("/admin/secret", "192.0.2.42");
        using var invalid = await client.SendAsync("/admin/secret", "192.0.2.42", apiKey: "invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, invalid.StatusCode);
        Assert.Equal(await missing.Content.ReadAsStringAsync(), await invalid.Content.ReadAsStringAsync());
    }
}
