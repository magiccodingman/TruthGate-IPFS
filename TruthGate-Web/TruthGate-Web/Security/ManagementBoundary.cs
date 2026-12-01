using Microsoft.Extensions.Options;
using TruthGate_Web.Middleware;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Security;

public sealed class ManagementEndpointAttribute : Attribute { }
public sealed class AcmeChallengeEndpointAttribute : Attribute { }

public static class ManagementBoundary
{
    public static bool IsContentHost(HttpContext context)
    {
        if (DomainHelpers.IsMappedDomain(context)) return true;
        var options = context.RequestServices.GetService<IOptions<GatewaySecurityOptions>>()?.Value;
        return options is not null && options.TryGetContentOrigin(out var origin) &&
            string.Equals(GatewaySecurityOptions.NormalizeHost(origin!.IdnHost), GatewaySecurityOptions.NormalizeHost(context.Request.Host.Host), StringComparison.Ordinal);
    }

    public static bool IsManagementHost(HttpContext context)
    {
        if (IsContentHost(context)) return false;
        var hosts = context.RequestServices.GetService<IOptions<GatewaySecurityOptions>>()?.Value.ManagementHosts;
        var host = GatewaySecurityOptions.NormalizeHost(context.Request.Host.Host);
        return host is not null && (hosts is null || hosts.Length == 0 || hosts.Any(h =>
            string.Equals(GatewaySecurityOptions.NormalizeHost(h), host, StringComparison.Ordinal)));
    }

    public static bool IsManagementPath(PathString path) =>
        path.StartsWithSegments("/api/v0", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/api/truthgate/v1/admin", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/auth", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWithSegments("/webui", StringComparison.OrdinalIgnoreCase);

    public static IApplicationBuilder UseManagementBoundary(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var endpoint = context.GetEndpoint();
            if (endpoint?.Metadata.GetMetadata<AcmeChallengeEndpointAttribute>() is not null)
            {
                await next();
                return;
            }

            var management = IsManagementHost(context);
            if (!management && (IsManagementPath(context.Request.Path) ||
                endpoint?.Metadata.GetMetadata<AdminProtectedAttribute>() is not null ||
                endpoint?.Metadata.GetMetadata<ManagementEndpointAttribute>() is not null))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if (!management && !IsContentHost(context))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }

            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            if (management)
            {
                context.Response.Headers["Content-Security-Policy"] = "frame-ancestors 'self'; base-uri 'self'; object-src 'none'";
                context.Response.Headers["Referrer-Policy"] = "same-origin";
                // CORS does not protect WebSocket handshakes. Check the browser origin explicitly.
                if (context.Request.Path.StartsWithSegments("/_blazor", StringComparison.OrdinalIgnoreCase) &&
                    !BrowserRequestSecurity.IsSameOrigin(context.Request))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
            }
            await next();
        });
}
