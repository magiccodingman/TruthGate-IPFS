using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Server;
using TruthGate_Web.Models;
using TruthGate_Web.Services;

namespace TruthGate_Web.Security;

public static class UserSessionValidator
{
    public const string StampClaim = "truthgate:session-version";

    // Include the password hash so an externally edited config also revokes old tickets.
    public static string Stamp(UserAccount user) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{user.UserName.ToLowerInvariant()}\n{user.SecurityStamp}\n{user.PasswordHashed}")));

    public static bool IsCurrent(ClaimsPrincipal principal, IConfigService config)
    {
        if (principal.Identity?.IsAuthenticated != true) return false;
        var name = principal.Identity.Name;
        var supplied = principal.FindFirstValue(StampClaim);
        if (string.IsNullOrEmpty(name) || string.IsNullOrEmpty(supplied)) return false;
        var account = config.Get().Users.FirstOrDefault(u =>
            string.Equals(u.UserName, name, StringComparison.OrdinalIgnoreCase));
        return account is not null && Utils.RequestHelpers.SafeEquals(supplied, Stamp(account));
    }

    public static async Task ValidateCookieAsync(CookieValidatePrincipalContext context)
    {
        if (context.Principal is not null && IsCurrent(context.Principal,
                context.HttpContext.RequestServices.GetRequiredService<IConfigService>())) return;
        context.RejectPrincipal();
        await context.HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }
}

/// <summary>Revokes already-open interactive management circuits within 30 seconds.</summary>
public sealed class ConfigRevalidatingAuthenticationStateProvider(
    ILoggerFactory loggerFactory, IConfigService config)
    : RevalidatingServerAuthenticationStateProvider(loggerFactory)
{
    protected override TimeSpan RevalidationInterval => TimeSpan.FromSeconds(30);

    protected override Task<bool> ValidateAuthenticationStateAsync(
        AuthenticationState authenticationState, CancellationToken cancellationToken)
        => Task.FromResult(UserSessionValidator.IsCurrent(authenticationState.User, config));
}
