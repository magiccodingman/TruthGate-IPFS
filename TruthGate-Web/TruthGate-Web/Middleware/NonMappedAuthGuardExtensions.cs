using Microsoft.AspNetCore.Authorization;
using TruthGate_Web.Security;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Middleware;

public static class NonMappedAuthGuardExtensions
{
    public static IApplicationBuilder UseNonMappedDomainAuthGuard(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            if (DomainHelpers.IsMappedDomain(context))
            {
                await next();
                return;
            }
            var endpoint = context.GetEndpoint();
            // Trust matched endpoint metadata, never a lexical URL prefix or HTTP verb.
            if (endpoint?.Metadata.GetMetadata<IAllowAnonymous>() is not null ||
                endpoint?.Metadata.GetMetadata<PublicLimitedAttribute>() is not null ||
                endpoint?.Metadata.GetMetadata<AdminProtectedAttribute>() is not null ||
                endpoint?.Metadata.GetMetadata<AcmeChallengeEndpointAttribute>() is not null)
            {
                await next();
                return;
            }
            if (context.User.Identity?.IsAuthenticated != true)
            {
                if (RequestHelpers.IsHtmlRequest(context.Request))
                {
                    var destination = context.Request.Path + context.Request.QueryString;
                    context.Response.Redirect("/login?returnUrl=" + Uri.EscapeDataString(destination));
                }
                else context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                return;
            }
            await next();
        });

    public static bool IsRequestingWwwrootFile(IWebHostEnvironment env, string requestPath)
    {
        if (env is null || !ContentIdentifier.IsSafePath(requestPath)) return false;
        var root = env.WebRootPath ?? Path.Combine(AppContext.BaseDirectory, "wwwroot");
        var fullRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var fullPath = Path.GetFullPath(Path.Combine(fullRoot, requestPath.TrimStart('/')));
        return fullPath.StartsWith(fullRoot, StringComparison.Ordinal) && File.Exists(fullPath);
    }
}
