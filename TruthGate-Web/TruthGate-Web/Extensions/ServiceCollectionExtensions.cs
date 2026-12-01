using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.ResponseCompression;
using System.IO.Compression;
using TruthGate_Web.Models;
using TruthGate_Web.Services;
using TruthGate_Web.Security;
using Microsoft.AspNetCore.Components.Authorization;
using System.Net;

namespace TruthGate_Web.Extensions
{
    public static class ServiceCollectionExtensions
    {
        public static IServiceCollection AddTruthGateCore(
            this IServiceCollection services,
            IConfiguration config)
        {
            services.AddHttpClient();
            services.AddHttpClient("TruthGate.Kubo", client => client.Timeout = TimeSpan.FromHours(2))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });
            services.AddHttpClient("TruthGate.Gateway", client => client.Timeout = TimeSpan.FromHours(2))
                .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
                {
                    AllowAutoRedirect = false,
                    AutomaticDecompression = DecompressionMethods.All
                });
            services.AddMemoryCache();
            services.AddOptions<GatewaySecurityOptions>().Bind(config.GetSection("Gateway"))
                .Validate(o => o.IsValid(), "Gateway requires an HTTPS content origin without a path and exact management host names.")
                .ValidateOnStart();
            services.AddAntiforgery(o =>
            {
                o.HeaderName = BrowserRequestSecurity.HeaderName;
                o.Cookie.Name = "__Host-TruthGate.Antiforgery";
                o.Cookie.Path = "/";
                o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                o.Cookie.SameSite = SameSiteMode.Strict;
            });
            services.AddCors(options => options.AddPolicy("TruthGatePublic", policy =>
                policy.AllowAnyOrigin().WithMethods("GET", "HEAD").AllowAnyHeader()));

            // Auth & Authorization
            services.AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)
                .AddCookie(o =>
                {
                    o.LoginPath = "/login";
                    o.AccessDeniedPath = "/login";
                    o.SlidingExpiration = true;
                    o.ExpireTimeSpan = TimeSpan.FromHours(8);

                    o.Cookie.Name = "__Host-TruthGate.Session";
                    o.Cookie.Path = "/";
                    o.Cookie.SecurePolicy = CookieSecurePolicy.Always;
                    o.Cookie.SameSite = SameSiteMode.Strict;
                    o.Cookie.HttpOnly = true;
                    o.Events.OnValidatePrincipal = UserSessionValidator.ValidateCookieAsync;
                });


            services.AddAuthorization();
            services.AddCascadingAuthenticationState();
            services.AddScoped<AuthenticationStateProvider, ConfigRevalidatingAuthenticationStateProvider>();

            // Options
            services.Configure<PortOptions>(config.GetSection("Ports"));
            //services.Configure<DomainListOptions>(config);
            //services.Configure<CertificateOptions>(config.GetSection("Certificate"));

            // Compression

            services.AddResponseCompression(options =>
            {
                options.EnableForHttps = true;

                // Add providers explicitly
                options.Providers.Add<BrotliCompressionProvider>();
                options.Providers.Add<GzipCompressionProvider>();

                // Be explicit about compressible text/binary types
                options.MimeTypes = ResponseCompressionDefaults.MimeTypes.Concat(new[]
                {
                    "text/plain",
                    "text/css",
                    "text/html",
                    "text/xml",
                    "application/xml",
                    "application/json",
                    "application/ld+json",
                    "application/x-ndjson",
                    "application/javascript",
                    "application/x-javascript",
                    "image/svg+xml",
                    "application/wasm",
                });
            });

            services.Configure<BrotliCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);
            services.Configure<GzipCompressionProviderOptions>(o => o.Level = CompressionLevel.Fastest);

            return services;
        }
    }
}
