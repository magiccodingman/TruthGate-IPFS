using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using TruthGate_Web.Endpoints;
using TruthGate_Web.Extensions;
using TruthGate_Web.Middleware;
using TruthGate_Web.Models;
using TruthGate_Web.Security;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;

namespace Test.TruthGate.Tests;

[CollectionDefinition("Gateway regressions", DisableParallelization = true)]
public sealed class GatewayRegressionCollection { }

[Collection("Gateway regressions")]
public sealed class GatewayRegressionTests
{
    private const string Cid = "QmYwAPJzv5CZsnAzt8auVTLvE6Gg3K7V3PJrJHGhQ7mBeV";
    private const string OtherCid = "QmT78zSuBmuS4z925WZfrqQ1UXMmdWfRf6rF4kBJngQXRc";

    [Fact]
    public async Task RepeatedMissingAssetNeverBecomesTheRoot_AndCaseVariantsStayDistinct()
    {
        var calls = 0;
        var clients = new Clients((request, _) =>
        {
            calls++;
            if (request.Method == HttpMethod.Head)
                return Reply(request.RequestUri!.AbsolutePath.EndsWith("/Readme.txt") ? 200 : 404);
            return Reply(200, "{\"Objects\":[{\"Links\":[]}]}", "application/json");
        });
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var first = await IpfsGateway.PathExistsInIpfsAsync(Cid, "missing.js", 9010, clients, cache, TimeSpan.FromMinutes(1));
        var count = calls;
        var second = await IpfsGateway.PathExistsInIpfsAsync(Cid, "missing.js", 9010, clients, cache, TimeSpan.FromMinutes(1));
        Assert.Equal((false, (string?)null), first);
        Assert.Equal(first, second);
        Assert.Equal(count, calls);
        Assert.True((await IpfsGateway.PathExistsInIpfsAsync(Cid, "Readme.txt", 9010, clients, cache, TimeSpan.FromMinutes(1))).exists);
        Assert.False((await IpfsGateway.PathExistsInIpfsAsync(Cid, "readme.txt", 9010, clients, cache, TimeSpan.FromMinutes(1))).exists);
    }

    [Fact]
    public async Task UnknownLengthRequestBodyStreamsToKubo_WithoutForwardingCredentials()
    {
        var bytes = Encoding.UTF8.GetBytes("streamed body without Content-Length");
        var context = Context("POST", "/api/v0/add");
        context.Request.Body = new NonSeekableReadStream(bytes);
        context.Request.ContentLength = null;
        context.Request.Headers.Cookie = "session=secret";
        context.Request.Headers.UserAgent = "Mozilla/5.0";
        context.Request.Headers.Authorization = "Bearer secret";
        context.Request.Headers["X-Admin-Key"] = "secret";
        context.Request.Headers["Connection"] = "X-Hop";
        context.Request.Headers["X-Hop"] = "drop";
        byte[]? received = null;
        var clients = new Clients(async (request, ct) =>
        {
            Assert.NotNull(request.Content);
            Assert.Null(request.Content.Headers.ContentLength);
            Assert.Equal("TruthGate", request.Headers.UserAgent.ToString());
            Assert.False(request.Headers.Contains("Cookie"));
            Assert.False(request.Headers.Contains("Authorization"));
            Assert.False(request.Headers.Contains("X-Admin-Key"));
            Assert.False(request.Headers.Contains("X-Hop"));
            received = await request.Content.ReadAsByteArrayAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });
        await IpfsGateway.Proxy(context, "http://127.0.0.1:5001/api/v0/add", clients);
        Assert.Equal(bytes, received);
        Assert.Equal("private, no-store", context.Response.Headers.CacheControl);
    }

    [Fact]
    public async Task StreamingApiAntiforgeryRejectsMissingHeaderBeforeInspectingMultipartBody()
    {
        var context = Context("POST", "/api/v0/add");
        context.Request.Headers.Origin = "https://admin.example";
        context.Request.ContentType = "multipart/form-data; boundary=example";
        using var body = new MemoryStream(Encoding.UTF8.GetBytes("unread multipart body"));
        context.Request.Body = body;
        Assert.False(await BrowserRequestSecurity.ValidateAsync(context, requireHeader: true));
        Assert.Equal(400, context.Response.StatusCode);
        Assert.Equal(0, body.Position);
    }

    [Fact]
    public async Task InternalAdapterPassesOriginalContentAndCancellationWithoutPrebuffering()
    {
        var content = new DeferredContent();
        using var cts = new CancellationTokenSource();
        var clients = new Clients((request, token) =>
        {
            Assert.Same(content, request.Content);
            Assert.Equal(0, content.Serializations);
            Assert.True(token.CanBeCanceled);
            return Reply(200, "result");
        });
        using (var response = await ApiProxyEndpoints.SendProxyApiRequest("/api/v0/add", clients, new Keys(), content, ct: cts.Token))
            Assert.Equal("result", await response.Content.ReadAsStringAsync());
        Assert.False(content.Disposed);
        content.Dispose();
        cts.Cancel();
        var cancelled = new Clients(async (_, token) => { await Task.Delay(Timeout.Infinite, token); return new HttpResponseMessage(); });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ApiProxyEndpoints.SendProxyApiRequest("/api/v0/add", cancelled, new Keys(), ct: cts.Token));
    }

    [Fact]
    public async Task MutableResponsesRevalidate_AndRewrittenHtmlKeepsStorageAndSupportedAssetPaths()
    {
        var context = Context();
        using (var upstream = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("asset") })
        {
            upstream.Headers.CacheControl = new() { MaxAge = TimeSpan.FromDays(365) };
            await IpfsGateway.WriteResponseAsync(context, upstream);
        }
        Assert.Equal("no-cache, max-age=0, must-revalidate", context.Response.Headers.CacheControl);
        context = Context();
        using (var notModified = new HttpResponseMessage(HttpStatusCode.NotModified))
            await IpfsGateway.WriteResponseAsync(context, notModified);
        Assert.Equal("no-cache, max-age=0, must-revalidate", context.Response.Headers.CacheControl);
        context = Context();
        using var html = new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent("<html><head><script src=\"/app.js\"></script><link href='/manifest.json'></head><body></body></html>", Encoding.UTF8, "text/html")
        };
        html.Headers.ETag = new("\"old\"");
        await IpfsGateway.WriteResponseAsync(context, html, rewriteIndexForCid: true, basePrefix: "/ipns/docs.example/");
        var output = Encoding.UTF8.GetString(((MemoryStream)context.Response.Body).ToArray());
        Assert.Contains("/ipns/docs.example/app.js", output);
        Assert.Contains("/ipns/docs.example/manifest.json", output);
        Assert.DoesNotContain("tgcid=", output);
        Assert.DoesNotContain("tgipns=", output);
        Assert.DoesNotContain("localStorage.clear", output);
        Assert.DoesNotContain("indexedDB.deleteDatabase", output);
        Assert.DoesNotContain("unregister(", output);
        Assert.False(context.Response.Headers.ContainsKey("ETag"));
    }

    [Fact]
    public async Task HtmlRewriteRequestsAFullDocument_AndRejectsAnUnexpectedPartialResponse()
    {
        var context = Context("GET", "/ipfs/" + Cid + "/");
        context.Request.Headers.Range = "bytes=0-10";
        context.Request.Headers.IfRange = "etag";
        var clients = new Clients((request, _) =>
        {
            Assert.False(request.Headers.Contains("Range"));
            Assert.False(request.Headers.Contains("If-Range"));
            var response = new HttpResponseMessage(HttpStatusCode.PartialContent)
            { Content = new StringContent("<html><head>", Encoding.UTF8, "text/html") };
            response.Content.Headers.ContentRange = new(0, 10, 100);
            return Task.FromResult(response);
        });
        Assert.False(await IpfsGateway.Proxy(context, "http://127.0.0.1:9010/ipfs/" + Cid, clients,
            rewriteIndexForCid: true, basePrefix: "/ipfs/" + Cid + "/"));
        Assert.Equal(502, context.Response.StatusCode);
        Assert.False(context.Response.Headers.ContainsKey("Content-Range"));
    }

    [Fact]
    public async Task HeadOfRewrittenHtmlDoesNotAdvertiseTheOriginalRepresentation()
    {
        var context = Context("HEAD", "/ipfs/" + Cid + "/");
        using var response = new HttpResponseMessage(HttpStatusCode.OK)
        { Content = new StringContent("<head></head>", Encoding.UTF8, "text/html") };
        response.Headers.ETag = new("\"original\"");
        response.Headers.AcceptRanges.Add("bytes");
        response.Content.Headers.ContentLength = 13;
        await IpfsGateway.WriteResponseAsync(context, response, rewriteIndexForCid: true, basePrefix: "/ipfs/" + Cid + "/");
        Assert.False(context.Response.Headers.ContainsKey("ETag"));
        Assert.False(context.Response.Headers.ContainsKey("Accept-Ranges"));
        Assert.Null(context.Response.ContentLength);
        Assert.Equal(0, context.Response.Body.Length);
    }

    [Theory]
    [InlineData("X-API-Key", "")]
    [InlineData("Authorization", "Basic irrelevant")]
    public async Task LegacyQueryCredentialIsStrippedEvenWhenAnUnrelatedHeaderExists(string header, string value)
    {
        var clients = new Clients((request, _) =>
        {
            Assert.DoesNotContain("key=", request.RequestUri!.Query);
            Assert.DoesNotContain(Keys.Value, request.RequestUri.Query);
            return Reply(200);
        });
        await using var host = await Host.Start(clients);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v0/id?key=" + Keys.Value);
        request.Headers.TryAddWithoutValidation(header, value);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(request)).StatusCode);
    }

    [Fact]
    public async Task MappedGatewayDiscardsStaleResponseBeforeCommittingTheReplacement()
    {
        var reads = 0;
        var requests = 0;
        var clients = new Clients((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("files/stat")) return Reply(200, "{\"Hash\":\"" + (++reads == 1 ? Cid : OtherCid) + "\"}", "application/json");
            if (path.EndsWith("pin/ls")) return Reply(200);
            if (request.Method == HttpMethod.Head) return Reply(200);
            requests++;
            return Reply(requests == 1 ? 404 : 200, requests == 1 ? "STALE-BODY" : "CURRENT-BODY");
        });
        await using var host = await Host.Start(clients, mapped: true);
        var response = await host.Client.GetAsync("https://site.example/asset.js");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("CURRENT-BODY", await response.Content.ReadAsStringAsync());
        Assert.Equal(2, requests);
        Assert.Equal(2, reads);
        Assert.Contains("must-revalidate", response.Headers.CacheControl!.ToString());
    }

    [Fact]
    public async Task OrdinaryMappedMissKeepsImmutablePathAndPinEntries()
    {
        var stats = 0;
        var pins = 0;
        var pathChecks = 0;
        var listings = 0;
        var clients = new Clients((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("files/stat"))
            {
                stats++;
                return Reply(200, "{\"Hash\":\"" + Cid + "\"}", "application/json");
            }
            if (path.EndsWith("pin/ls")) { pins++; return Reply(200); }
            if (request.Method == HttpMethod.Head) { pathChecks++; return Reply(404); }
            if (path.EndsWith("/ls")) { listings++; return Reply(200, "{\"Objects\":[]}", "application/json"); }
            throw new InvalidOperationException("Unexpected content fetch");
        });
        await using var host = await Host.Start(clients, mapped: true);
        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client.GetAsync("https://site.example/missing.js")).StatusCode);
        Assert.Equal(4, stats); // initial resolution and one mutable-root check per miss
        Assert.Equal(1, pins);
        Assert.Equal(1, pathChecks);
        Assert.Equal(1, listings);
    }

    [Fact]
    public async Task RealRelayHandlersPreserveEncodedRepresentationsAndDoNotPoolCookies()
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var upstream = builder.Build();
        byte[] gzip;
        using (var sink = new MemoryStream())
        {
            using (var encoder = new System.IO.Compression.GZipStream(sink, System.IO.Compression.CompressionMode.Compress, leaveOpen: true))
                encoder.Write("<html><head></head><body>fixture</body></html>"u8);
            gzip = sink.ToArray();
        }
        upstream.MapMethods("/{**rest}", ["GET", "HEAD"], async context =>
        {
            Assert.False(context.Request.Headers.ContainsKey("Cookie"));
            context.Response.Headers.SetCookie = "origin=one; Path=/";
            if (context.Request.Path == "/cookie") return;
            if (context.Request.Path == "/rewrite") Assert.Equal("identity", context.Request.Headers.AcceptEncoding.ToString());
            context.Response.Headers.ContentEncoding = "gzip";
            context.Response.Headers.ETag = "\"encoded-fixture\"";
            context.Response.Headers["Content-Digest"] = "sha-256=:Zml4dHVyZQ==:";
            context.Response.ContentType = "text/html";
            var body = gzip.AsMemory();
            if (context.Request.Headers.ContainsKey("Range"))
            {
                context.Response.StatusCode = 206;
                context.Response.Headers.ContentRange = $"bytes 0-7/{gzip.Length}";
                body = body[..8];
            }
            context.Response.ContentLength = body.Length;
            if (!HttpMethods.IsHead(context.Request.Method)) await context.Response.Body.WriteAsync(body);
        });
        await upstream.StartAsync();
        var address = upstream.Urls.Single();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddTruthGateCore(new ConfigurationBuilder().Build());
        await using var provider = services.BuildServiceProvider();
        var factory = provider.GetRequiredService<IHttpClientFactory>();

        foreach (var method in new[] { "GET", "HEAD", "RANGE" })
        {
            var context = Context(method == "HEAD" ? "HEAD" : "GET");
            context.Request.Headers.AcceptEncoding = "gzip";
            if (method == "RANGE") context.Request.Headers.Range = "bytes=0-7";
            await IpfsGateway.Proxy(context, address + "/encoded", factory);
            Assert.Equal(method == "RANGE" ? 206 : 200, context.Response.StatusCode);
            Assert.Equal("gzip", context.Response.Headers.ContentEncoding.ToString());
            Assert.Equal("\"encoded-fixture\"", context.Response.Headers.ETag.ToString());
            Assert.Equal("sha-256=:Zml4dHVyZQ==:", context.Response.Headers["Content-Digest"].ToString());
            Assert.False(context.Response.Headers.ContainsKey("Set-Cookie"));
            var expected = method == "RANGE" ? gzip[..8] : method == "HEAD" ? [] : gzip;
            Assert.Equal(expected, ((MemoryStream)context.Response.Body).ToArray());
            if (method == "RANGE") Assert.Equal($"bytes 0-7/{gzip.Length}", context.Response.Headers.ContentRange.ToString());
        }

        var rewrite = Context();
        rewrite.Request.Headers.AcceptEncoding = "gzip";
        await IpfsGateway.Proxy(rewrite, address + "/rewrite", factory, rewriteIndexForCid: true, basePrefix: "/ipfs/" + Cid + "/");
        Assert.Contains("<body>fixture</body>", Encoding.UTF8.GetString(((MemoryStream)rewrite.Response.Body).ToArray()));
        Assert.False(rewrite.Response.Headers.ContainsKey("Content-Encoding"));
        Assert.False(rewrite.Response.Headers.ContainsKey("ETag"));
        Assert.False(rewrite.Response.Headers.ContainsKey("Content-Digest"));

        using var kubo = factory.CreateClient("TruthGate.Kubo");
        using var first = await kubo.GetAsync(address + "/cookie");
        using var second = await kubo.GetAsync(address + "/cookie");
        first.EnsureSuccessStatusCode();
        second.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task MappedDirectoryRedirectStaysAtSiteRoot_AndTrailingSlashDoesNotLoop()
    {
        var clients = new Clients((request, _) =>
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("files/stat")) return Reply(200, "{\"Hash\":\"" + Cid + "\"}", "application/json");
            if (path.EndsWith("pin/ls") || request.Method == HttpMethod.Head) return Reply(200);
            if (path.EndsWith("/folder/")) return Reply(200, "directory");
            var response = new HttpResponseMessage(HttpStatusCode.MovedPermanently) { Content = new StringContent("") };
            response.Headers.Location = new Uri("http://127.0.0.1:9010/ipfs/" + Cid + "/folder/");
            return Task.FromResult(response);
        });
        await using var host = await Host.Start(clients, mapped: true);
        using var response = await host.Client.GetAsync("https://site.example/folder");
        Assert.Equal(HttpStatusCode.MovedPermanently, response.StatusCode);
        Assert.Equal("/folder/", response.Headers.Location!.ToString());
        using var followed = await host.Client.GetAsync("https://site.example/folder/");
        Assert.Equal(HttpStatusCode.OK, followed.StatusCode);
        Assert.Equal("directory", await followed.Content.ReadAsStringAsync());
    }

    [Theory]
    [InlineData("/api/not-a-route?tgcid=" + Cid)]
    [InlineData("/_framework/not-a-file?tgcid=" + Cid)]
    [InlineData("/auth/not-a-route?tgipns=docs.example")]
    public async Task ReservedLookingFallbackPathsRequireAuthentication(string path)
    {
        var clients = new Clients((_, _) => throw new InvalidOperationException("Anonymous request reached Kubo"));
        await using var host = await Host.Start(clients);
        var response = await host.Client.GetAsync(path);
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Found);
    }

    [Fact]
    public async Task ArbitraryContentUsesSeparateOrigin_AndIpnsMarkerPreservesAssetsWithoutCredentials()
    {
        var clients = WebUiClients();
        await using var host = await Host.Start(clients, contentOrigin: "https://content.example");
        await host.SignIn();
        var response = await host.Get("/app.js?tgipns=docs.example&api_key=secret&key=secret&version=2");
        Assert.Equal(HttpStatusCode.Found, response.StatusCode);
        Assert.Equal("https://content.example/ipns/docs.example/app.js?version=2", response.Headers.Location!.ToString());
        Assert.Equal("no-referrer", response.Headers.GetValues("Referrer-Policy").Single());
        response = await host.Get($"/ipfs/{OtherCid}/index.html");
        Assert.Equal("content.example", response.Headers.Location!.Host);
    }

    [Fact]
    public async Task RawContentFailsClosedUntilSeparateOriginConfigured_TrustedWebUiStillWorks()
    {
        await using var host = await Host.Start(WebUiClients());
        await host.SignIn();
        var response = await host.Get($"/ipfs/{OtherCid}/index.html");
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        response = await host.Get("/webui");
        Assert.Equal($"/ipfs/{Cid}/", response.Headers.Location!.ToString());
        response = await host.Get($"/ipfs/{Cid}/");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(BrowserRequestSecurity.HeaderName, html);
        Assert.DoesNotContain("const token = null", html);
    }

    [Fact]
    public async Task CookieRpcRequiresSameOriginAndAntiforgery_ButExplicitValidKeyWorks()
    {
        await using var host = await Host.Start(new Clients((_, _) => Reply(200, "rpc-ok")));
        await host.SignIn();
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Post("/api/v0/files/mkdir", "https://evil.example")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await host.Post("/api/v0/files/mkdir", "https://admin.example")).StatusCode);
        var csrf = await host.Get("/auth/csrf");
        using var doc = JsonDocument.Parse(await csrf.Content.ReadAsStringAsync());
        var token = doc.RootElement.GetProperty("token").GetString()!;
        Assert.Equal(HttpStatusCode.OK, (await host.Post("/api/v0/files/mkdir", "https://admin.example", token)).StatusCode);
        using var keyRequest = new HttpRequestMessage(HttpMethod.Post, "/api/v0/files/mkdir");
        keyRequest.Headers.Add("X-API-Key", Keys.Value);
        Assert.Equal(HttpStatusCode.OK, (await host.Client.SendAsync(keyRequest)).StatusCode);
        using var badKey = host.Request(HttpMethod.Post, "/api/v0/files/mkdir");
        badKey.Headers.Add("X-API-Key", "invalid");
        Assert.Equal(HttpStatusCode.Unauthorized, (await host.Client.SendAsync(badKey)).StatusCode);
    }

    [Fact]
    public async Task LoginRejectsCrossOrigin_AndPasswordChangeRevokesExistingCookie()
    {
        await using var host = await Host.Start(new Clients((_, _) => Reply(200)));
        using var login = new HttpRequestMessage(HttpMethod.Post, "/auth/login")
        {
            Content = new FormUrlEncodedContent(new Dictionary<string, string> { ["username"] = "alice", ["password"] = "test-password" })
        };
        login.Headers.Add("Origin", "https://evil.example");
        Assert.Equal(HttpStatusCode.Forbidden, (await host.Client.SendAsync(login)).StatusCode);
        await host.SignIn();
        Assert.Equal(HttpStatusCode.OK, (await host.Get("/private")).StatusCode);
        host.Config.Value.Users.Single(x => x.UserName == "alice").PasswordHashed = StringHasher.HashString("changed-password");
        var response = await host.Get("/private");
        Assert.True(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Found);
    }

    [Fact]
    public async Task MappedContentHostCannotReachManagementRpcOrAuthentication()
    {
        await using var host = await Host.Start(new Clients((_, _) => throw new InvalidOperationException("Reached Kubo")), mapped: true);
        foreach (var path in new[] { "/auth/csrf", "/api/v0/id", "/_blazor/negotiate", "/webui" })
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, "https://site.example" + path);
            request.Headers.Add("X-API-Key", Keys.Value);
            Assert.Equal(HttpStatusCode.NotFound, (await host.Client.SendAsync(request)).StatusCode);
        }
    }

    [Fact]
    public void SessionVersionRejectsDeletedOrRecreatedAccount_AndIdentifiersRejectUrlInjection()
    {
        var config = new TestConfig();
        var user = config.Value.Users.Single(x => x.UserName == "alice");
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(ClaimTypes.Name, user.UserName), new Claim(UserSessionValidator.StampClaim, UserSessionValidator.Stamp(user)) }, "test"));
        Assert.True(UserSessionValidator.IsCurrent(principal, config));
        config.Value.Users.Remove(user);
        Assert.False(UserSessionValidator.IsCurrent(principal, config));
        config.Value.Users.Add(new UserAccount { UserName = "alice", PasswordHashed = user.PasswordHashed });
        Assert.False(UserSessionValidator.IsCurrent(principal, config));
        Assert.True(ContentIdentifier.IsCid(Cid));
        Assert.True(ContentIdentifier.IsIpnsName("docs.example"));
        foreach (var bad in new[] { "baf-fake", "Qm../../api", "https://host", "host?arg=x", "user@host.example" })
        {
            Assert.False(ContentIdentifier.IsCid(bad));
            Assert.False(ContentIdentifier.IsIpnsName(bad));
        }
        foreach (var bad in new[] { "../id", "%2e%2e/id", "%2fapi/v0", "dir\\file", "file?arg=x" }) Assert.False(ContentIdentifier.IsSafePath(bad));
    }

    private static DefaultHttpContext Context(string method = "GET", string path = "/asset.js")
    {
        var context = new DefaultHttpContext();
        context.Request.Method = method; context.Request.Path = path;
        context.Request.Scheme = "https"; context.Request.Host = new HostString("admin.example");
        context.Response.Body = new MemoryStream();
        return context;
    }
    private static Task<HttpResponseMessage> Reply(int status, string body = "", string type = "text/plain") =>
        Task.FromResult(new HttpResponseMessage((HttpStatusCode)status) { Content = new StringContent(body, Encoding.UTF8, type) });
    private static Clients WebUiClients() => new((request, _) =>
    {
        if (request.RequestUri!.AbsolutePath == "/webui/")
        {
            var response = new HttpResponseMessage(HttpStatusCode.Found) { Content = new StringContent("") };
            response.Headers.Location = new Uri($"/ipfs/{Cid}/", UriKind.Relative);
            return Task.FromResult(response);
        }
        return Reply(200, "<html><head></head><body>trusted UI</body></html>", "text/html");
    });

    private sealed class Clients(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(new Handler(send));
    }
    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
    private sealed class Keys : IApiKeyProvider
    {
        public const string Value = "test-administrative-key";
        public string GetCurrentKey() => Value;
        public bool IsValid(string? key) => key == Value;
        public DateTimeOffset CreatedAt => DateTimeOffset.MinValue;
        public DateTimeOffset ExpiresAt => DateTimeOffset.MaxValue;
    }
    private sealed class TestConfig : IConfigService
    {
        public Config Value = new() { Users = [new UserAccount { UserName = "alice", PasswordHashed = StringHasher.HashString("test-password") }] };
        public Config Get() => Value;
        public string ConfigPath => "/unused/config.json";
        public Task SaveAsync(Config config, CancellationToken ct = default) { Value = config; return Task.CompletedTask; }
        public Task UpdateAsync(Action<Config> update, CancellationToken ct = default) { update(Value); return Task.CompletedTask; }
    }
    // The rate limiter has its own SQLite/middleware integration suite; these tests isolate gateway boundaries.
    public class NoopRate : System.Reflection.DispatchProxy
    {
        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args) => method!.ReturnType == typeof(Task)
            ? Task.CompletedTask : throw new NotSupportedException(method.Name);
    }
    private sealed class Host(WebApplication app, HttpClient client, TestConfig config) : IAsyncDisposable
    {
        public HttpClient Client => client;
        public TestConfig Config => config;
        private readonly CookieContainer _cookies = new();
        public static async Task<Host> Start(Clients clients, bool mapped = false, string? contentOrigin = null)
        {
            var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = "Testing" });
            builder.WebHost.UseTestServer();
            if (contentOrigin is not null) builder.Configuration["Gateway:ContentGatewayOrigin"] = contentOrigin;
            builder.Services.AddTruthGateCore(builder.Configuration);
            var config = new TestConfig();
            if (mapped) config.Value.Domains.Add(new EdgeDomain { Domain = "site.example", SiteFolderLeaf = "site.example" });
            builder.Services.AddSingleton<IConfigService>(config);
            builder.Services.AddSingleton<IApiKeyProvider>(new Keys());
            builder.Services.AddSingleton(System.Reflection.DispatchProxy.Create<IRateLimiterService, NoopRate>());
            builder.Services.AddSingleton<IHttpClientFactory>(clients);
            var app = builder.Build();
            app.UseRouting(); app.UseCors(); app.UseAuthentication();             app.UseManagementBoundary(); app.UseDomainGateway(); app.UseAuthorization(); app.UseAntiforgery(); app.UseNonMappedDomainAuthGuard();
            app.MapGet("/login", (HttpContext ctx, IAntiforgery af) => Results.Json(new { token = af.GetAndStoreTokens(ctx).RequestToken })).AllowAnonymous();
            app.MapGet("/private", () => Results.Ok()).RequireAuthorization();
            app.MapTruthGateAuthEndpoints(); app.MapTruthGateApiProxyEndpoints(); app.MapTruthGateIpfsEndpoints();
            await app.StartAsync();
            var client = app.GetTestClient(); client.BaseAddress = new Uri("https://admin.example");
            return new Host(app, client, config);
        }
        public HttpRequestMessage Request(HttpMethod method, string path)
        {
            var request = new HttpRequestMessage(method, path);
            var cookies = _cookies.GetCookieHeader(new Uri(Client.BaseAddress!, path));
            if (cookies.Length > 0) request.Headers.Add("Cookie", cookies);
            return request;
        }
        private void Remember(HttpResponseMessage response)
        {
            if (response.Headers.TryGetValues("Set-Cookie", out var headers))
                foreach (var cookie in headers) _cookies.SetCookies(Client.BaseAddress!, cookie);
        }
        public async Task<HttpResponseMessage> Get(string path)
        {
            using var request = Request(HttpMethod.Get, path);
            var response = await Client.SendAsync(request); Remember(response); return response;
        }
        public async Task<HttpResponseMessage> Post(string path, string origin, string? token = null)
        {
            using var request = Request(HttpMethod.Post, path);
            request.Headers.Add("Origin", origin);
            if (token is not null) request.Headers.Add(BrowserRequestSecurity.HeaderName, token);
            var response = await Client.SendAsync(request); Remember(response); return response;
        }
        public async Task SignIn()
        {
            using var seed = await Get("/login");
            using var json = JsonDocument.Parse(await seed.Content.ReadAsStringAsync());
            using var request = Request(HttpMethod.Post, "/auth/login");
            request.Headers.Add("Origin", Client.BaseAddress!.GetLeftPart(UriPartial.Authority));
            request.Content = new FormUrlEncodedContent(new Dictionary<string, string>
            {
                ["username"] = "alice", ["password"] = "test-password", ["__RequestVerificationToken"] = json.RootElement.GetProperty("token").GetString()!
            });
            using var response = await Client.SendAsync(request); Remember(response);
            Assert.Equal(HttpStatusCode.Found, response.StatusCode);
            Assert.Equal("/", response.Headers.Location!.ToString());
        }
        public async ValueTask DisposeAsync() { Client.Dispose(); await app.DisposeAsync(); }
    }
    private sealed class NonSeekableReadStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
        public override long Length => throw new NotSupportedException();
    }
    private sealed class DeferredContent : HttpContent
    {
        public int Serializations; public bool Disposed;
        protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) { Serializations++; return stream.WriteAsync(new byte[] { 1, 2, 3 }).AsTask(); }
        protected override bool TryComputeLength(out long length) { length = 0; return false; }
        protected override void Dispose(bool disposing) { Disposed = true; base.Dispose(disposing); }
    }
}
