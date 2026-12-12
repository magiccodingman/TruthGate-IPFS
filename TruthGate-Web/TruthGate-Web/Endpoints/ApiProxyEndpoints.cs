using System.Net;
using TruthGate_Web.Middleware;
using TruthGate_Web.Models;
using TruthGate_Web.Security;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Endpoints;

public static class ApiProxyEndpoints
{
    /// <summary>
    /// Streams an internal RPC directly to the loopback Kubo API. The caller owns content
    /// and the returned response, and must dispose both. Cancellation covers send and reads.
    /// </summary>
    public static async Task<HttpResponseMessage> SendProxyApiRequest(
        string rest, IHttpClientFactory clientFactory, IApiKeyProvider keys,
        HttpContent? content = null, string? method = null,
        IDictionary<string, string>? extraHeaders = null, CancellationToken ct = default)
    {
        var path = rest.TrimStart('/');
        var command = path.Split('?', 2)[0];
        if (!command.StartsWith("api/v0/", StringComparison.Ordinal) ||
            !ContentIdentifier.IsSafePath(command) || rest.Contains('#') || rest.Any(char.IsControl))
            throw new ArgumentException("An absolute Kubo /api/v0 command path is required.", nameof(rest));

        using var request = new HttpRequestMessage(new HttpMethod(method ?? "POST"),
            new Uri("http://127.0.0.1:5001/" + path)) { Content = content };
        if (extraHeaders is not null)
            foreach (var (name, value) in extraHeaders)
                if (!IpfsGateway.IsHopByHopHeader(name))
                    request.Headers.TryAddWithoutValidation(name, value);
        try
        {
            return await clientFactory.CreateClient("TruthGate.Kubo").SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        finally
        {
            // The surrounding caller's using scope owns the original streaming content.
            request.Content = null;
        }
    }

    public static IEndpointRouteBuilder MapTruthGateApiProxyEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapMethods("/api/v0/{**rest}", ["GET", "HEAD", "POST", "PUT", "DELETE", "PATCH"],
            async (HttpContext context, string? rest, IHttpClientFactory clients, IRateLimiterService rate) =>
        {
            context.Response.Headers.CacheControl = "private, no-store";
            if (!ManagementBoundary.IsManagementHost(context))
            {
                context.Response.StatusCode = StatusCodes.Status404NotFound;
                return;
            }
            var auth = ApiKeyAuthentication.Authenticate(context);
            if (!auth.IsValid)
            {
                if (auth.Status == KeyValidationResult.Invalid || context.User.Identity?.IsAuthenticated != true)
                {
                    await rate.RecordFailureAsync(context, auth.PresentedKey, isAdminScope: true);
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    context.Response.Headers.WWWAuthenticate = "ApiKey realm=\"TruthGate\"";
                    return;
                }
                // Kubo RPCs can mutate state even through legacy GET commands.
                if (!await BrowserRequestSecurity.ValidateAsync(context, requireHeader: true)) return;
            }
            if (string.IsNullOrWhiteSpace(rest) || !ContentIdentifier.IsSafePath(rest))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                return;
            }
            await rate.RecordSuccessAsync(context, auth.IsValid ? auth.PresentedKey : null);
            var target = RequestHelpers.CombineTarget("api/v0", rest, context);
            var ok = await IpfsGateway.Proxy(context, target, clients, isStaticUrl: false);
            if (ok && rest.StartsWith("files/", StringComparison.Ordinal) &&
                !new[] { "files/stat", "files/ls", "files/read" }.Contains(rest, StringComparer.Ordinal))
                IpfsCacheIndex.InvalidateAll();
        }).WithMetadata(new AdminProtectedAttribute(), new ManagementEndpointAttribute());
        return app;
    }
}
