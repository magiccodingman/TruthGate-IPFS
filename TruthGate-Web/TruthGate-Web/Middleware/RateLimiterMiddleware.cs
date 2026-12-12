using Microsoft.AspNetCore.Authorization;
using Microsoft.Extensions.Options;
using TruthGate_Web.Security;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Middleware;

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class AdminProtectedAttribute : Attribute { }

[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class, AllowMultiple = false, Inherited = true)]
public sealed class PublicLimitedAttribute : Attribute { }

public sealed class RateLimiterMiddleware(RequestDelegate next, IRateLimiterService service,
    IOptions<RateLimiterOptions> options)
{
    public async Task InvokeAsync(HttpContext context)
    {
        var endpoint = context.GetEndpoint();
        var isAdmin = endpoint?.Metadata.GetMetadata<AdminProtectedAttribute>() is not null
            && endpoint.Metadata.GetMetadata<IAllowAnonymous>() is null;
        var isPublic = endpoint?.Metadata.GetMetadata<PublicLimitedAttribute>() is not null;
        var ip = IpUtils.GetClientIpString(context);
        var credential = ApiKeyAuthentication.Authenticate(context);

        // Whitelisting exempts traffic policy, never endpoint authorization.
        if (isAdmin && !(credential.IsValid || (credential.Status == KeyValidationResult.Missing
            && context.User.Identity?.IsAuthenticated == true)))
        {
            await service.RecordFailureAsync(context, credential.PresentedKey, isAdminScope: true);
            context.Response.StatusCode = service.IsBanned(context)
                ? StatusCodes.Status403Forbidden : StatusCodes.Status401Unauthorized;
            await context.Response.WriteAsync(context.Response.StatusCode == StatusCodes.Status403Forbidden
                ? "Access denied." : "Unauthorized.");
            return;
        }

        var whitelisted = await service.IsWhitelistedAsync(ip)
            || (IpUtils.TryGetIpv6Prefix64(ip, out var prefix) && await service.IsWhitelistedPrefixAsync(prefix));
        if (!whitelisted && service.IsBanned(context))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("Access denied.");
            return;
        }
        if (isAdmin)
        {
            await service.RecordSuccessAsync(context, credential.PresentedKey);
            await next(context);
            return;
        }
        if (isPublic && !whitelisted)
        {
            var limiter = (RateLimiterService)service;
            if (!limiter.TryAcquirePublic(ip, limiter.UtcNow, context))
            {
                await service.BanIpAsync(ip, options.Value.Public.SoftBanDuration, RateScope.Public,
                    reasonCode: "PUBLIC_RATE_LIMIT_EXCEEDED");
                context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
                context.Response.Headers.RetryAfter = "60";
                await context.Response.WriteAsync("Rate limit exceeded.");
                return;
            }
        }
        await next(context);
    }
}
