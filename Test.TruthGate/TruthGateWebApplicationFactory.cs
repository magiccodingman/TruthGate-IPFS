using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using System.Net;
using System.Security.Claims;
using System.Text.Encodings.Web;
using TruthGate_Web.Middleware;
using TruthGate_Web.Models;
using TruthGate_Web.Security;
using TruthGate_Web.Services;

namespace Test.TruthGate;

/// <summary>
/// A local TestServer for the real rate/auth middleware. Only identity transport, client
/// address and connection IDs are supplied by fixtures; key validation is production code.
/// Each server has an isolated database unless a restart test explicitly reuses its path.
/// </summary>
public sealed class TruthGateWebApplicationFactory : IDisposable
{
    public const string ValidAdminKey = "VALID-ADMIN-KEY";
    private readonly TestServer _server;
    public string DatabasePath { get; }
    public IServiceProvider Services => _server.Services;
    public TestKeyProvider Keys { get; } = new();

    public TruthGateWebApplicationFactory(SqliteTestFixture fixture, string? databasePath = null,
        Action<RateLimiterOptions>? configure = null)
    {
        DatabasePath = databasePath ?? Path.Combine(fixture.TempRoot, Guid.NewGuid().ToString("N"), "ratelimiter.db");
        Directory.CreateDirectory(Path.GetDirectoryName(DatabasePath)!);
        var builder = new WebHostBuilder().UseEnvironment("Testing")
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddRouting();
                services.AddAuthentication("TestCookie")
                    .AddScheme<AuthenticationSchemeOptions, TestCookieHandler>("TestCookie", _ => { });
                services.AddSingleton<IApiKeyProvider>(Keys);
                services.AddSingleton<IConfigService>(new TestConfigService(Path.ChangeExtension(DatabasePath, ".json")));
                services.AddMemoryCache();
                services.Configure<RateLimiterOptions>(options =>
                {
                    options.Admin.MaxBadKeyPerIpPer24h = 3;
                    options.Public.PerIpPerMinute = 6;
                    options.Public.GlobalTiers = [(10, 4), (20, 3), (30, 2)];
                    options.Gateway.FreePerMinute = 8;
                    options.Gateway.HourlyOverage = 16;
                    options.Gateway.BanOnExhaustion = TimeSpan.FromMinutes(1);
                    options.TlsChurn.Enabled = false;
                    options.TlsChurn.NewConnectionsPerSec = 3;
                    options.TlsChurn.ObserveSeconds = 3;
                    options.TlsChurn.MinReqPerConn = 1.2;
                    configure?.Invoke(options);
                });
                services.AddTruthGateRateLimiter($"Data Source={DatabasePath};Pooling=False");
                // These tests control flushing explicitly. Worker scheduling is covered
                // separately and must not make enforcement assertions timing-dependent.
                foreach (var descriptor in services.Where(x => x.ServiceType == typeof(IHostedService)
                    && (x.ImplementationType == typeof(RateLimiterFlushWorker)
                        || x.ImplementationType == typeof(RateLimiterPurgeWorker))).ToArray())
                    services.Remove(descriptor);
            })
            .Configure(app =>
            {
                var database = app.ApplicationServices.GetRequiredService<IDbContextFactory<RateLimiterDbContext>>();
                using (var db = database.CreateDbContext()) db.Database.Migrate();
                ((RateLimiterService)app.ApplicationServices.GetRequiredService<IRateLimiterService>())
                    .InitializeAsync().GetAwaiter().GetResult();

                app.Use(async (context, next) =>
                {
                    var supplied = context.Request.Headers["X-Test-IP"].FirstOrDefault()
                        ?? context.Request.Headers["X-Test-IPv6"].FirstOrDefault();
                    context.Connection.RemoteIpAddress = IPAddress.Parse(supplied ?? "192.0.2.254");
                    context.Connection.Id = context.Request.Headers.ContainsKey("X-Test-Conn-Close")
                        ? Guid.NewGuid().ToString("N") : "reused-test-connection";
                    await next();
                });
                // Keep the same relative ordering as the production entry point.
                app.UseRouting();
                app.UseAuthentication();
                app.UseApiKeyAuthentication();
                app.UseGatewayRateProtection();
                app.UseTruthGateRateLimiter();
                app.UseEndpoints(endpoints =>
                {
                    endpoints.MapGet("/admin/secret", () => Results.Ok("ok"))
                        .WithMetadata(new AdminProtectedAttribute());
                    endpoints.MapGet("/public/ping", () => Results.Ok("ok"))
                        .WithMetadata(new PublicLimitedAttribute()).AllowAnonymous();
                    endpoints.MapGet("/ipfs/cat", () => Results.Ok("ok")).AllowAnonymous();
                    endpoints.MapPost("/auth/login", () => Results.Ok("login fixture")).AllowAnonymous();
                    endpoints.MapPost("/api/v0/name/publish", (HttpContext context) => Results.Text(context.Request.Query["key"].ToString()))
                        .WithMetadata(new AdminProtectedAttribute());
                    endpoints.MapPost("/_test/flush", async context =>
                    {
                        await ((RateLimiterService)context.RequestServices.GetRequiredService<IRateLimiterService>()).FlushAsync();
                        await Results.Ok().ExecuteAsync(context);
                    }).AllowAnonymous();
                });
            });
        _server = new TestServer(builder);
    }

    public HttpClient CreateClient() => _server.CreateClient();
    public void Dispose() => _server.Dispose();

    public sealed class TestKeyProvider : IApiKeyProvider
    {
        private int _validations;
        public int ValidationCount => Volatile.Read(ref _validations);
        public string GetCurrentKey() => ValidAdminKey;
        public bool IsValid(string? apiKey)
        {
            Interlocked.Increment(ref _validations);
            return apiKey == ValidAdminKey;
        }
        public DateTimeOffset CreatedAt => DateTimeOffset.UtcNow;
        public DateTimeOffset ExpiresAt => DateTimeOffset.UtcNow.AddDays(1);
    }

    private sealed class TestConfigService(string path) : IConfigService
    {
        private Config _config = new();
        public string ConfigPath => path;
        public Config Get() => _config;
        public Task SaveAsync(Config newConfig, CancellationToken ct = default) { _config = newConfig; return Task.CompletedTask; }
        public Task UpdateAsync(Action<Config> mutator, CancellationToken ct = default) { mutator(_config); return Task.CompletedTask; }
    }

    private sealed class TestCookieHandler(IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger, UrlEncoder encoder) : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            if (Request.Headers["X-Test-User-Authenticated"] != "1")
                return Task.FromResult(AuthenticateResult.NoResult());
            var identity = new ClaimsIdentity([new Claim(ClaimTypes.Name, "test-user")], Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
