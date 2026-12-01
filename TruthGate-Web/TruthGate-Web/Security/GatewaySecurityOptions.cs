using System.Globalization;
using System.Net;

namespace TruthGate_Web.Security;

public sealed class GatewaySecurityOptions
{
    /// <summary>Optional external gateway origin. No credentials or query keys are forwarded.</summary>
    public string? ContentGatewayOrigin { get; set; }

    /// <summary>Optional exact host allowlist for the management application.</summary>
    public string[] ManagementHosts { get; set; } = [];

    public bool TryGetContentOrigin(out Uri? origin)
    {
        origin = null;
        if (string.IsNullOrWhiteSpace(ContentGatewayOrigin)) return false;
        if (!Uri.TryCreate(ContentGatewayOrigin, UriKind.Absolute, out var parsed) ||
            parsed.Scheme != "https" || parsed.AbsolutePath != "/" ||
            !string.IsNullOrEmpty(parsed.Query) || !string.IsNullOrEmpty(parsed.Fragment) ||
            !string.IsNullOrEmpty(parsed.UserInfo)) return false;
        origin = parsed;
        return true;
    }

    public static string? NormalizeHost(string? host)
    {
        var value = host?.Trim().TrimEnd('.');
        if (string.IsNullOrEmpty(value)) return null;
        if (IPAddress.TryParse(value.Trim('[', ']'), out var address)) return address.ToString();
        try
        {
            value = new IdnMapping().GetAscii(value).ToLowerInvariant();
            return Uri.CheckHostName(value) == UriHostNameType.Dns ? value : null;
        }
        catch (ArgumentException) { return null; }
    }

    public bool IsValid() => (string.IsNullOrWhiteSpace(ContentGatewayOrigin) || TryGetContentOrigin(out _)) &&
        ManagementHosts is not null && ManagementHosts.All(h => NormalizeHost(h) is not null);
}
