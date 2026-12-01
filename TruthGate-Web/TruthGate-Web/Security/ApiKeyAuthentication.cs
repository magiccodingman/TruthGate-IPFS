using Microsoft.Extensions.Primitives;
using TruthGate_Web.Services;
using TruthGate_Web.Utils;

namespace TruthGate_Web.Security;

/// <summary>The API credential decision for one request. Cookie identity remains independent.</summary>
public sealed class ApiKeyAuthenticationResult(KeyValidationResult status, string? presentedKey, bool usesLegacyQueryKey = false)
{
    public KeyValidationResult Status { get; } = status;
    public string? PresentedKey { get; } = presentedKey;
    public bool UsesLegacyQueryKey { get; } = usesLegacyQueryKey;
    public bool IsValid => Status == KeyValidationResult.Valid;

    // Avoid including a plaintext credential in diagnostic output.
    public override string ToString() => Status.ToString();
}

public static class ApiKeyAuthentication
{
    private static readonly object ResultItem = new();

    /// <summary>
    /// Validate at most once per request, including callers that invoke an endpoint directly.
    /// This does not require credentials, reject a request, or increment rate counters.
    /// </summary>
    public static ApiKeyAuthenticationResult Authenticate(HttpContext context)
    {
        if (context.Items.TryGetValue(ResultItem, out var cached) && cached is ApiKeyAuthenticationResult result)
            return result;

        var (key, ambiguous, usesLegacyQueryKey) = Extract(context);
        var status = KeyValidationResult.Missing;
        if (ambiguous)
        {
            status = KeyValidationResult.Invalid;
        }
        else if (key is not null)
        {
            var provider = context.RequestServices.GetRequiredService<IApiKeyProvider>();
            // Internal calls use the rotating key; avoid trying every PBKDF2 hash first.
            var valid = provider.IsValid(key);
            if (!valid)
            {
                var configuration = context.RequestServices.GetRequiredService<IConfigService>().Get();
                valid = configuration.ApiKeys?.Any(k =>
                    !string.IsNullOrWhiteSpace(k?.KeyHashed) && VerifyStoredKey(key, k.KeyHashed)) == true;
            }
            status = valid ? KeyValidationResult.Valid : KeyValidationResult.Invalid;
        }

        result = new ApiKeyAuthenticationResult(status, key, usesLegacyQueryKey);
        context.Items[ResultItem] = result;
        context.Items[RateLimiterConstants.KeyValidationResultItem] = status;
        return result;
    }

    public static IApplicationBuilder UseApiKeyAuthentication(this IApplicationBuilder app)
        => app.Use(async (context, next) =>
        {
            Authenticate(context);
            await next();
        });

    private static bool VerifyStoredKey(string key, string hash)
    {
        try { return StringHasher.VerifyHash(key, hash); }
        catch (FormatException) { return false; }
        catch (ArgumentException) { return false; }
    }

    private static (string? Key, bool Ambiguous, bool UsesLegacyQueryKey) Extract(HttpContext context)
    {
        var request = context.Request;
        string? key = null;
        var ambiguous = false;

        void Accept(StringValues values)
        {
            foreach (var value in values)
            {
                if (string.IsNullOrWhiteSpace(value)) continue;
                var candidate = value.Trim();
                if (key is null) key = candidate;
                else if (!string.Equals(key, candidate, StringComparison.Ordinal)) ambiguous = true;
            }
        }

        Accept(request.Headers["X-Admin-Key"]);
        Accept(request.Headers["X-API-Key"]);
        foreach (var header in request.Headers.Authorization)
        {
            if (header?.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase) == true)
                Accept(header["Bearer ".Length..]);
        }
        Accept(request.Query["api_key"]);
        var isKuboRpc = request.Path.StartsWithSegments("/api/v0", StringComparison.OrdinalIgnoreCase);
        // Kubo name/publish uses key as an operation argument. Explicit API credentials
        // or an existing cookie identity disambiguate it from the legacy auth alias.
        var usesLegacyQueryKey = isKuboRpc && key is null && context.User.Identity?.IsAuthenticated != true &&
            request.Query["key"].Any(value => !string.IsNullOrWhiteSpace(value));
        if (!isKuboRpc || (key is null && context.User.Identity?.IsAuthenticated != true))
            Accept(request.Query["key"]);

        // Multiple aliases carrying the same credential are harmless; conflicting credentials
        // must not mean different identities to middleware and the eventual endpoint.
        return (key, ambiguous, usesLegacyQueryKey);
    }
}
