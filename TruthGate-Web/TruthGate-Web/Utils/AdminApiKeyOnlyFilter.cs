using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;
using TruthGate_Web.Models;
using TruthGate_Web.Security;
using TruthGate_Web.Services;

namespace TruthGate_Web.Utils;

/// <summary>Management writes accept an explicit API key or a CSRF-protected session.</summary>
public sealed class AdminApiKeyOnlyFilter : IAsyncActionFilter
{
    private readonly IRateLimiterService _rate;
    public AdminApiKeyOnlyFilter(IConfigService config, IApiKeyProvider keys, IRateLimiterService rate)
        => _rate = rate;

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "private, no-store";
        if (!ManagementBoundary.IsManagementHost(http))
        {
            context.Result = new NotFoundResult();
            return;
        }
        var auth = ApiKeyAuthentication.Authenticate(http);
        if (auth.IsValid)
        {
            await _rate.RecordSuccessAsync(http, auth.PresentedKey);
            await next();
            return;
        }
        if (auth.Status != KeyValidationResult.Invalid && http.User.Identity?.IsAuthenticated == true)
        {
            if (!BrowserRequestSecurity.IsSafeMethod(http.Request.Method) &&
                !await BrowserRequestSecurity.ValidateAsync(http, requireHeader: true))
            {
                context.Result = new EmptyResult();
                return;
            }
            await _rate.RecordSuccessAsync(http, null);
            await next();
            return;
        }
        await _rate.RecordFailureAsync(http, auth.PresentedKey, isAdminScope: true);
        http.Response.Headers.WWWAuthenticate = "ApiKey realm=\"TruthGate\"";
        context.Result = new UnauthorizedObjectResult("A valid API key or management session is required.");
    }
}
