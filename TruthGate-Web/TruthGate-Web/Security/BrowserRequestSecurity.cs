using Microsoft.AspNetCore.Antiforgery;

namespace TruthGate_Web.Security;

/// <summary>Checks browser authority separately from API-key authentication.</summary>
public static class BrowserRequestSecurity
{
    public const string HeaderName = "X-TruthGate-CSRF";

    public static bool IsSameOrigin(HttpRequest request)
    {
        var origin = request.Headers.Origin.ToString();
        if (!string.IsNullOrEmpty(origin))
            return MatchesOrigin(request, origin);

        // Older same-origin form submissions may omit Origin but send Referer.
        var referer = request.Headers.Referer.ToString();
        return !string.IsNullOrEmpty(referer)
            ? MatchesOrigin(request, referer)
            : string.Equals(request.Headers["Sec-Fetch-Site"], "same-origin", StringComparison.Ordinal);
    }

    private static bool MatchesOrigin(HttpRequest request, string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var origin) ||
            origin.Scheme is not ("https" or "http") || !string.IsNullOrEmpty(origin.UserInfo))
            return false;
        var port = request.Host.Port ?? (request.IsHttps ? 443 : 80);
        return string.Equals(origin.Scheme, request.Scheme, StringComparison.OrdinalIgnoreCase)
            && string.Equals(origin.IdnHost, request.Host.Host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
            && origin.Port == port;
    }

    public static bool IsSafeMethod(string method) =>
        HttpMethods.IsGet(method) || HttpMethods.IsHead(method) || HttpMethods.IsOptions(method);

    public static async Task<bool> ValidateAsync(HttpContext context, bool validateToken = true, bool requireHeader = false)
    {
        context.Response.Headers.CacheControl = "no-store";
        if (!IsSameOrigin(context.Request))
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            await context.Response.WriteAsync("A same-origin management request is required.", context.RequestAborted);
            return false;
        }

        if (validateToken)
        {
            // Streaming endpoints must not let antiforgery consume multipart content
            // while searching for a form field. Login/logout still accept form tokens.
            if (requireHeader && (context.Request.Headers[HeaderName].Count != 1 ||
                string.IsNullOrWhiteSpace(context.Request.Headers[HeaderName])))
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("The antiforgery header is required for this API request.", context.RequestAborted);
                return false;
            }
            try
            {
                await context.RequestServices.GetRequiredService<IAntiforgery>().ValidateRequestAsync(context);
            }
            catch (AntiforgeryValidationException)
            {
                context.Response.StatusCode = StatusCodes.Status400BadRequest;
                await context.Response.WriteAsync("Invalid or missing antiforgery token.", context.RequestAborted);
                return false;
            }
        }
        return true;
    }
}
