using Microsoft.Extensions.Options;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Security;

public static class GatewayRateProtectionExtensions
{
    // Routing, cookie authentication, and host policy must precede this middleware.
    public static IApplicationBuilder UseGatewayRateProtection(this IApplicationBuilder app)
        => app.Use(async (context, next) =>
        {
            var service = context.RequestServices.GetRequiredService<IRateLimiterService>();
            var limiter = (RateLimiterService)service;
            var options = context.RequestServices.GetRequiredService<IOptions<RateLimiterOptions>>().Value.Gateway;
            // IsBanned accounts for exact and prefix whitelists before any password-hash work.
            if (service.IsBanned(context))
            {
                await Deny(context);
                return;
            }

            var credential = ApiKeyAuthentication.Authenticate(context);
            var ip = IpUtils.GetClientIpString(context);

            // An explicitly invalid credential is a real failure, even if another layer
            // subsequently handles an optional-auth request. The service counts it once.
            if (credential.Status == KeyValidationResult.Invalid)
                await service.RecordFailureAsync(context, credential.PresentedKey, isAdminScope: true);

            if (await service.IsWhitelistedAsync(ip)
                || (IpUtils.TryGetIpv6Prefix64(ip, out var prefix) && await service.IsWhitelistedPrefixAsync(prefix)))
            {
                await next();
                return;
            }
            if (service.IsBanned(context))
            {
                await Deny(context);
                return;
            }

            var authenticated = credential.IsValid
                || (credential.Status == KeyValidationResult.Missing && context.User.Identity?.IsAuthenticated == true);
            if (authenticated)
            {
                if (options.AutoWhitelistOnAuthOrValidKey)
                    await service.AddWhitelistIpAsync(ip, "Auto (Gateway auth/key)", limiter.UtcNow.AddDays(7), auto: true);
                await service.RecordSuccessAsync(context, credential.PresentedKey);
                await next();
                return;
            }

            await limiter.TrackTlsChurnAsync(context);
            if (service.IsBanned(context))
            {
                await Deny(context);
                return;
            }
            if (!limiter.TryAcquireGateway(ip, limiter.UtcNow, options.FreePerMinute, options.HourlyOverage, context))
            {
                await service.BanIpAsync(ip, options.BanOnExhaustion, RateScope.Gateway,
                    reasonCode: "GATEWAY_OVERAGE_EXHAUSTED");
                await Deny(context);
                return;
            }
            await next();
        });

    private static async Task Deny(HttpContext context)
    {
        context.Response.StatusCode = StatusCodes.Status403Forbidden;
        await context.Response.WriteAsync("Access denied.");
    }
}
