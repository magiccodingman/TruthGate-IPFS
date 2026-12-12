using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using System.Net;
using TruthGate_Web.Models;
using TruthGate_Web.Security;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;

namespace Test.TruthGate.Tests;

[Collection("TruthGateServerCollection")]
public sealed class ApiKeyPipelineTests(SqliteTestFixture fixture)
{
    [Theory]
    [InlineData("X-Admin-Key")]
    [InlineData("X-API-Key")]
    [InlineData("Bearer")]
    [InlineData("api_key")]
    [InlineData("key")]
    public async Task Every_supported_transport_is_validated_once_before_gateway_decisions(string transport)
    {
        using var server = new TruthGateWebApplicationFactory(fixture, configure: options =>
        {
            options.Gateway.AutoWhitelistOnAuthOrValidKey = false;
            options.Gateway.FreePerMinute = 0;
            options.Gateway.HourlyOverage = 0;
        });
        using var client = server.CreateClient();
        using var request = Request("/admin/secret", transport, TruthGateWebApplicationFactory.ValidAdminKey);
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, server.Keys.ValidationCount);
        var limiter = (RateLimiterService)server.Services.GetRequiredService<IRateLimiterService>();
        await limiter.FlushAsync();
        await using var db = server.Services.GetRequiredService<IDbContextFactory<RateLimiterDbContext>>().CreateDbContext();
        var usage = await db.IpMinuteCounters.SingleAsync();
        Assert.Equal(0, usage.AdminBadKeyCalls);
        Assert.Equal(1, usage.AdminGoodKeyCalls);
        Assert.Equal(0, usage.GatewayCalls);
        Assert.Equal(1, (await db.GlobalMinuteCounters.SingleAsync()).TotalCalls);
    }

    [Fact]
    public async Task Existing_hashed_keys_remain_accepted_without_changing_the_token_format()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        var config = server.Services.GetRequiredService<IConfigService>();
        await config.UpdateAsync(value => value.ApiKeys.Add(new ApiKey
        { Name = "legacy", KeyHashed = StringHasher.HashString("legacy-secret") }));
        using var client = server.CreateClient();
        using var response = await client.SendAsync(Request("/admin/secret", "X-API-Key", "legacy-secret"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(1, server.Keys.ValidationCount);
    }

    [Fact]
    public async Task Invalid_key_is_counted_once_across_gateway_and_protected_route_middleware()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        using var client = server.CreateClient();
        using var response = await client.SendAsync(Request("/admin/secret", "X-API-Key", "invalid"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Equal(1, server.Keys.ValidationCount);
        var limiter = (RateLimiterService)server.Services.GetRequiredService<IRateLimiterService>();
        await limiter.FlushAsync();
        await using var db = server.Services.GetRequiredService<IDbContextFactory<RateLimiterDbContext>>().CreateDbContext();
        var usage = await db.IpMinuteCounters.SingleAsync();
        Assert.Equal(1, usage.AdminBadKeyCalls);
        Assert.Equal(1, (await db.GlobalMinuteCounters.SingleAsync()).TotalCalls);
    }

    [Fact]
    public async Task Optional_authentication_does_not_reject_anonymous_gateway_or_login_requests()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        using var client = server.CreateClient();
        using var gateway = await client.SendAsync(Request("/ipfs/cat"));
        using var login = await client.SendAsync(Request("/auth/login", method: HttpMethod.Post));
        Assert.Equal(HttpStatusCode.OK, gateway.StatusCode);
        Assert.Equal(HttpStatusCode.OK, login.StatusCode);
        Assert.Equal(0, server.Keys.ValidationCount);
        var limiter = (RateLimiterService)server.Services.GetRequiredService<IRateLimiterService>();
        Assert.Equal(0, limiter.GetAdminBadKeyCalls("192.0.2.100", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Optional_route_with_invalid_key_remains_anonymous_but_records_one_failure()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        using var client = server.CreateClient();
        using var response = await client.SendAsync(Request("/ipfs/cat", "Bearer", "invalid"));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var limiter = (RateLimiterService)server.Services.GetRequiredService<IRateLimiterService>();
        Assert.Equal(1, limiter.GetAdminBadKeyCalls("192.0.2.100", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task An_invalid_explicit_key_cannot_fall_back_to_cookie_identity()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        using var client = server.CreateClient();
        using var request = Request("/admin/secret", "Bearer", "invalid");
        request.Headers.Add("X-Test-User-Authenticated", "1");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.False(await server.Services.GetRequiredService<IRateLimiterService>().IsWhitelistedAsync("192.0.2.100"));
    }

    [Fact]
    public async Task Cookie_identity_is_available_to_gateway_before_it_applies_anonymous_limits()
    {
        using var server = new TruthGateWebApplicationFactory(fixture, configure: options =>
        {
            options.Gateway.FreePerMinute = 0;
            options.Gateway.HourlyOverage = 0;
            options.Gateway.AutoWhitelistOnAuthOrValidKey = false;
        });
        using var client = server.CreateClient();
        using var request = Request("/admin/secret");
        request.Headers.Add("X-Test-User-Authenticated", "1");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task A_whitelist_does_not_authorize_a_protected_endpoint()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        await server.Services.GetRequiredService<IRateLimiterService>().AddWhitelistIpAsync("192.0.2.100");
        using var client = server.CreateClient();
        using var response = await client.SendAsync(Request("/admin/secret"));
        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Kubo_operation_key_is_not_misclassified_as_an_API_credential(bool useCookie)
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        using var client = server.CreateClient();
        using var request = Request("/api/v0/name/publish?key=site-signing-key",
            useCookie ? null : "X-API-Key", useCookie ? null : TruthGateWebApplicationFactory.ValidAdminKey, HttpMethod.Post);
        if (useCookie) request.Headers.Add("X-Test-User-Authenticated", "1");
        using var response = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("site-signing-key", await response.Content.ReadAsStringAsync());
        var limiter = (RateLimiterService)server.Services.GetRequiredService<IRateLimiterService>();
        Assert.Equal(0, limiter.GetAdminBadKeyCalls("192.0.2.100", DateTimeOffset.UtcNow));
    }

    [Fact]
    public async Task Legacy_query_key_authentication_still_works_for_anonymous_RPC_clients()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        using var client = server.CreateClient();
        using var response = await client.SendAsync(Request("/api/v0/name/publish", "key",
            TruthGateWebApplicationFactory.ValidAdminKey, HttpMethod.Post));
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Conflicting_aliases_are_rejected_and_identical_aliases_use_one_validation()
    {
        using var server = new TruthGateWebApplicationFactory(fixture);
        using var client = server.CreateClient();
        using var conflict = Request("/admin/secret?key=other", "X-API-Key", TruthGateWebApplicationFactory.ValidAdminKey);
        using var rejected = await client.SendAsync(conflict);
        Assert.Equal(HttpStatusCode.Unauthorized, rejected.StatusCode);
        Assert.Equal(0, server.Keys.ValidationCount);
        using var matching = Request("/admin/secret?key=" + TruthGateWebApplicationFactory.ValidAdminKey,
            "X-API-Key", TruthGateWebApplicationFactory.ValidAdminKey);
        using var accepted = await client.SendAsync(matching);
        Assert.Equal(HttpStatusCode.OK, accepted.StatusCode);
        Assert.Equal(1, server.Keys.ValidationCount);
    }

    private static HttpRequestMessage Request(string path, string? transport = null, string? key = null, HttpMethod? method = null)
    {
        if (transport is "api_key" or "key") path += (path.Contains('?') ? "&" : "?") + transport + "=" + Uri.EscapeDataString(key!);
        var request = new HttpRequestMessage(method ?? HttpMethod.Get, path);
        request.Headers.Add("X-Test-IP", "192.0.2.100");
        if (transport == "Bearer") request.Headers.Add("Authorization", "Bearer " + key);
        else if (transport is not null && transport is not ("api_key" or "key")) request.Headers.Add(transport, key);
        return request;
    }
}
