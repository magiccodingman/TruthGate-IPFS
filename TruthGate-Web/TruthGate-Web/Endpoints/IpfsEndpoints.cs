using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Options;
using TruthGate_Web.Security;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Endpoints;

public static class IpfsEndpoints
{
    private static readonly string[] ReadMethods = ["GET", "HEAD"];

    public static IEndpointRouteBuilder MapTruthGateIpfsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/webui", ReadMethods, async (HttpContext context, IHttpClientFactory clients) =>
        {
            if (!ManagementBoundary.IsManagementHost(context))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var cid = await WebUiCidAsync(context, clients);
            context.Response.Headers.CacheControl = "private, no-store";
            if (cid is null)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                await context.Response.WriteAsync("The local Kubo Web UI could not be identified.", context.RequestAborted);
                return;
            }
            context.Response.Redirect($"/ipfs/{cid}/");
        }).RequireAuthorization().WithMetadata(new ManagementEndpointAttribute());

        app.MapMethods("/ipfs/{**rest}", ReadMethods,
            (HttpContext context, string? rest, IHttpClientFactory clients) =>
                ServeAsync(context, "ipfs", rest, clients)).RequireAuthorization();
        app.MapMethods("/ipns/{**rest}", ReadMethods,
            (HttpContext context, string? rest, IHttpClientFactory clients) =>
                ServeAsync(context, "ipns", rest, clients)).RequireAuthorization();

        // Older generated HTML uses query markers. Authorization belongs to the endpoint,
        // so reserved-looking paths cannot turn this into an anonymous content proxy.
        app.MapMethods("/{**path}", ReadMethods, async (HttpContext context, string? path, IHttpClientFactory clients) =>
        {
            var cid = context.Request.Query["tgcid"];
            var ipns = context.Request.Query["tgipns"];
            if (cid.Count == 0 && ipns.Count == 0)
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            if ((cid.Count > 0 && ipns.Count > 0) || cid.Count > 1 || ipns.Count > 1)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            var ns = cid.Count > 0 ? "ipfs" : "ipns";
            var identifier = cid.Count > 0 ? cid.ToString() : ipns.ToString();
            await ServeAsync(context, ns, identifier + "/" + (path ?? ""), clients);
        }).RequireAuthorization();
        return app;
    }

    internal static async Task ServeAsync(HttpContext context, string ns, string? rest, IHttpClientFactory clients)
    {
        if (!ManagementBoundary.IsManagementHost(context))
        {
            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return;
        }
        var parts = (rest ?? "").TrimStart('/').Split('/', 2);
        var identifier = parts[0];
        var path = parts.Length > 1 ? parts[1] : "";
        if (!(ns == "ipfs" ? ContentIdentifier.IsCid(identifier) : ContentIdentifier.IsIpnsName(identifier)) ||
            !ContentIdentifier.IsSafePath(path))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            await context.Response.WriteAsync("Invalid content identifier or path.", context.RequestAborted);
            return;
        }

        // The local node's Web UI is the trusted application on the management origin.
        // Arbitrary IPFS/IPNS HTML executes on a separate origin, even for signed-in users.
        if (ns == "ipfs" && string.Equals(identifier, await WebUiCidAsync(context, clients), StringComparison.Ordinal))
        {
            var target = RequestHelpers.CombineTargetHttp(ns, identifier + "/" + path, context, 9010);
            var rewriteHtml = path.Length == 0 || path.EndsWith('/') ||
                path.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || RequestHelpers.IsHtmlRequest(context.Request);
            await IpfsGateway.Proxy(context, target, clients, rewriteIndexForCid: rewriteHtml,
                basePrefix: $"/ipfs/{identifier}/", isStaticUrl: false, trustedWebUi: true);
            return;
        }

        context.Response.Headers.CacheControl = "private, no-store";
        context.Response.Headers["Referrer-Policy"] = "no-referrer";
        var options = context.RequestServices.GetRequiredService<IOptions<GatewaySecurityOptions>>().Value;
        if (!options.TryGetContentOrigin(out var origin) ||
            string.Equals(origin!.IdnHost.TrimEnd('.'), context.Request.Host.Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase))
        {
            context.Response.StatusCode = StatusCodes.Status409Conflict;
            await context.Response.WriteAsync(
                "Raw content browsing requires Gateway:ContentGatewayOrigin, an HTTPS gateway on a separate host. " +
                "Published sites remain available on their mapped domains.", context.RequestAborted);
            return;
        }
        var escapedPath = string.Join('/', path.Split('/').Select(Uri.EscapeDataString));
        var targetUrl = origin.GetLeftPart(UriPartial.Authority) + $"/{ns}/{Uri.EscapeDataString(identifier)}/{escapedPath}" +
            RequestHelpers.ContentQuery(context.Request);
        context.Response.Redirect(targetUrl);
    }

    private static async Task<string?> WebUiCidAsync(HttpContext context, IHttpClientFactory clients)
    {
        var cache = context.RequestServices.GetRequiredService<IMemoryCache>();
        const string key = "TruthGate:trusted-webui-cid";
        if (cache.TryGetValue<string>(key, out var cid)) return cid;
        // Kubo redirects /webui to /webui/ before advertising the Web UI CID.
        cid = await IpfsIntrospection.TryGetWebUiCidAsync("http://127.0.0.1:5001/webui/", clients, context.RequestAborted);
        if (cid is not null) cache.Set(key, cid, TimeSpan.FromMinutes(5));
        return cid;
    }
}
