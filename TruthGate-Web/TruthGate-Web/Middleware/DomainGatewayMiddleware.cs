using Microsoft.Extensions.Caching.Memory;
using TruthGate_Web.Security;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Middleware;

public static class DomainGatewayMiddleware
{
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    public static IApplicationBuilder UseDomainGateway(this IApplicationBuilder app) =>
        app.Use(async (context, next) =>
        {
            var mfsPath = DomainHelpers.GetMappedDomain(context);
            if (string.IsNullOrWhiteSpace(mfsPath))
            {
                await next();
                return;
            }
            var endpoint = context.GetEndpoint();
            if (endpoint?.Metadata.GetMetadata<AcmeChallengeEndpointAttribute>() is not null ||
                endpoint?.Metadata.GetMetadata<PublicLimitedAttribute>() is not null)
            {
                await next();
                return;
            }
            if (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method))
            {
                context.Response.StatusCode = StatusCodes.Status405MethodNotAllowed;
                context.Response.Headers.Allow = "GET, HEAD";
                return;
            }
            if (!ContentIdentifier.IsSafePath(context.Request.Path.Value ?? ""))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var redirect = DomainHelpers.GetRedirectUrl(context);
            if (!string.IsNullOrWhiteSpace(redirect))
            {
                context.Response.Headers.CacheControl = "no-cache, max-age=0, must-revalidate";
                context.Response.Redirect(redirect);
                return;
            }
            var clients = context.RequestServices.GetRequiredService<IHttpClientFactory>();
            var cache = context.RequestServices.GetRequiredService<IMemoryCache>();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var (cid, target) = await ResolveTargetAsync(context, mfsPath, clients, cache);
                if (target is null)
                {
                    if (attempt == 0 && await RootChangedAsync(mfsPath, cid, clients, cache, context.RequestAborted))
                        continue;
                    context.Response.StatusCode = StatusCodes.Status404NotFound;
                    context.Response.Headers.CacheControl = "no-cache, max-age=0, must-revalidate";
                    if (!HttpMethods.IsHead(context.Request.Method))
                        await context.Response.WriteAsync("Site or path not available locally.", context.RequestAborted);
                    return;
                }
                // Read upstream headers first. A stale response is disposed before any
                // downstream status, header or body is committed; streaming remains intact.
                using var response = await IpfsGateway.OpenResponseAsync(context, target, clients);
                if (attempt == 0 && (int)response.StatusCode is 400 or 404 or 410 &&
                    await RootChangedAsync(mfsPath, cid, clients, cache, context.RequestAborted))
                    continue;
                await IpfsGateway.WriteResponseAsync(context, response, isStaticUrl: false, mappedCid: cid);
                return;
            }
        });

    private static async Task<bool> RootChangedAsync(string mfsPath, string? cid, IHttpClientFactory clients,
        IMemoryCache cache, CancellationToken ct)
    {
        IpfsCacheIndex.InvalidateMfs(mfsPath);
        var refreshed = await IpfsGateway.ResolveMfsFolderToCidCachedAsync(mfsPath, clients, cache, CacheTtl, ct);
        return !string.Equals(refreshed, cid, StringComparison.Ordinal);
    }

    private static async Task<(string? Cid, string? Target)> ResolveTargetAsync(
        HttpContext context, string mfsPath, IHttpClientFactory clients, IMemoryCache cache)
    {
        var cid = await IpfsGateway.ResolveMfsFolderToCidCachedAsync(mfsPath, clients, cache, CacheTtl, context.RequestAborted);
        if (string.IsNullOrWhiteSpace(cid) || !await IpfsGateway.IsCidLocalCachedAsync(cid, clients, cache, CacheTtl, context.RequestAborted))
            return (cid, null);
        var rest = context.Request.Path.Value?.TrimStart('/') ?? "";
        var navigation = !Path.HasExtension(rest) && RequestHelpers.IsHtmlRequest(context.Request);
        if (navigation && !string.IsNullOrEmpty(rest.TrimEnd('/')))
        {
            var index = rest.TrimEnd('/') + "/index.html";
            var (exists, corrected) = await IpfsGateway.PathExistsInIpfsAsync(cid, index, 9010, clients, cache, CacheTtl, context.RequestAborted);
            if (exists) return (cid, Target(cid, corrected ?? index, context));
        }
        var (found, path) = await IpfsGateway.PathExistsInIpfsAsync(cid, rest, 9010, clients, cache, CacheTtl, context.RequestAborted);
        if (found)
        {
            var effective = path ?? rest;
            if (rest.EndsWith('/') && !effective.EndsWith('/')) effective += "/";
            return (cid, Target(cid, effective, context));
        }
        if (navigation)
        {
            foreach (var fallback in new[] { "index.html", "200.html" })
            {
                var (exists, corrected) = await IpfsGateway.PathExistsInIpfsAsync(cid, fallback, 9010, clients, cache, CacheTtl, context.RequestAborted);
                if (exists) return (cid, Target(cid, corrected ?? fallback, context));
            }
        }
        return (cid, null);
    }

    private static string Target(string cid, string path, HttpContext context) =>
        $"http://127.0.0.1:9010/ipfs/{cid}/{path}{RequestHelpers.ContentQuery(context.Request)}";
}
