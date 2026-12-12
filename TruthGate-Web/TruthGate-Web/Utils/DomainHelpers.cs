using Microsoft.Extensions.Options;
using System.Globalization;
using System.Net;
using TruthGate_Web.Models;
using TruthGate_Web.Services;

namespace TruthGate_Web.Utils
{
    public static class DomainHelpers
    {
        private static readonly object MappingItem = new();
        private sealed record RequestMapping(string? Path, string? Redirect);

        /// <summary>Returns the mapped domain's persisted site path, if any.</summary>
        public static string? GetMappedDomain(HttpContext ctx) => ResolveMapping(ctx)?.Path;

        public static string? GetRedirectUrl(HttpContext ctx) => ResolveMapping(ctx)?.Redirect;

        private static RequestMapping? ResolveMapping(HttpContext ctx)
        {
            if (ctx.Items.TryGetValue(MappingItem, out var cached)) return (RequestMapping?)cached;
            var mapping = ReadMapping(ctx);
            ctx.Items[MappingItem] = mapping;
            return mapping;
        }

        private static RequestMapping? ReadMapping(HttpContext ctx)
        {
            var host = GetEffectiveHost(ctx);
            if (string.IsNullOrWhiteSpace(host) || IPAddress.TryParse(host, out _)) return null;
            var config = ctx.RequestServices.GetRequiredService<IConfigService>().Get();
            if (config.Domains is not { Count: > 0 }) return null;

            var settings = ctx.RequestServices.GetRequiredService<IConfiguration>();
            var direct = config.Domains.FirstOrDefault(domain =>
                string.Equals(NormalizeHost(domain?.Domain), host, StringComparison.Ordinal));
            if (direct is not null) return new RequestMapping(GetSiteMfsPath(direct, settings), direct.RedirectUrl);

            var wildcard = NormalizeHost(config.IpnsWildCardSubDomain?.WildCardSubDomain);
            var path = string.IsNullOrWhiteSpace(wildcard) ? null : TryResolveWildcardToSitePath(config, host, wildcard, settings);
            return path is null ? null : new RequestMapping(path, null);
        }

        // NEW: wildcard -> site path
        private static string? TryResolveWildcardToSitePath(
            TruthGate_Web.Models.Config cfg,
            string host,
            string wildcardRoot,
            IConfiguration configuration)
        {
            // wildcardRoot like "ipns.example.com"; host like "<peerOrKey>.ipns.example.com"
            if (!host.EndsWith("." + wildcardRoot, StringComparison.OrdinalIgnoreCase))
                return null;

            var leftPart = host[..^(wildcardRoot.Length + 1)];
            if (string.IsNullOrWhiteSpace(leftPart) || leftPart.Contains(' '))
                return null;

            // Use only the leftmost label as the identity
            var firstDot = leftPart.IndexOf('.');
            var keyOrPeer = firstDot >= 0 ? leftPart[..firstDot] : leftPart;
            if (string.IsNullOrWhiteSpace(keyOrPeer)) return null;

            // Find domain bound to this IPNS identity
            var ed = cfg.Domains.FirstOrDefault(d =>
                !string.IsNullOrWhiteSpace(d?.Domain) &&
                (
                    (!string.IsNullOrWhiteSpace(d.IpnsPeerId) && d.IpnsPeerId.Equals(keyOrPeer, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(d.IpnsKeyName) && d.IpnsKeyName.Equals(keyOrPeer, StringComparison.OrdinalIgnoreCase))
                ));

            if (ed is null) return null;

            return GetSiteMfsPath(ed, configuration);
        }

        public static string GetSiteMfsPath(EdgeDomain domain, IConfiguration configuration)
        {
            var leaf = string.IsNullOrWhiteSpace(domain.SiteFolderLeaf)
                ? IpfsGateway.ToSafeLeaf(domain.Domain)
                : IpfsGateway.ToSafeLeaf(domain.SiteFolderLeaf);
            if (string.IsNullOrWhiteSpace(leaf) || leaf == ".")
                throw new InvalidOperationException("Invalid site folder name.");
            var basePath = (configuration["SitesRootBasePath"] ?? "production/sites").Trim().Trim('/');
            if (basePath.Split('/').Any(p => p is "." or ".." || p.Contains('\\')))
                throw new InvalidOperationException("Invalid SitesRootBasePath.");
            return IpfsGateway.NormalizeMfs($"/{basePath}/{leaf}");
        }

        private static string? TryResolveWildcardToTgpPath(TruthGate_Web.Models.Config cfg, string host, string wildcardRoot)
        {
            // wildcardRoot is like "ipns.truthgate.io" (no "*.")
            // expected host is "<keyOrPeer>.ipns.truthgate.io"
            // Require at least one extra label in front:
            if (!host.EndsWith("." + wildcardRoot, StringComparison.OrdinalIgnoreCase))
                return null;

            var leftPart = host[..^(wildcardRoot.Length + 1)]; // strip ".<wildcardRoot>"
            if (string.IsNullOrWhiteSpace(leftPart) || leftPart.Contains(' '))
                return null;

            var keyOrPeer = leftPart; // the leftmost label(s) before the wildcard root — we use the full leftPart
                                      // Normalize to one label (common case "<peerId>.<wildcardRoot>")
                                      // If someone used nested labels, we only take the leftmost as identity:
            var firstDot = keyOrPeer.IndexOf('.');
            if (firstDot >= 0) keyOrPeer = keyOrPeer[..firstDot];

            if (string.IsNullOrWhiteSpace(keyOrPeer)) return null;

            // Find a domain whose IPNS identity matches this left label
            var ed = cfg.Domains.FirstOrDefault(d =>
                !string.IsNullOrWhiteSpace(d?.Domain) &&
                (
                    (!string.IsNullOrWhiteSpace(d.IpnsPeerId) && d.IpnsPeerId.Equals(keyOrPeer, StringComparison.OrdinalIgnoreCase)) ||
                    (!string.IsNullOrWhiteSpace(d.IpnsKeyName) && d.IpnsKeyName.Equals(keyOrPeer, StringComparison.OrdinalIgnoreCase))
                )
            );

            if (ed is null) return null;

            // For wildcard we map to the TGP bundle
            var siteLeaf = string.IsNullOrWhiteSpace(ed.SiteFolderLeaf)
                ? (IpfsGateway.ToSafeLeaf(ed.Domain) ?? ed.Domain.ToLowerInvariant())
                : ed.SiteFolderLeaf;

            var tgpLeaf = string.IsNullOrWhiteSpace(ed.TgpFolderLeaf)
                ? $"tgp-{siteLeaf.Replace('.', '-')}"
                : ed.TgpFolderLeaf;

            return IpfsGateway.NormalizeMfs($"/production/pinned/{tgpLeaf}");
        }

        /// <summary>
        /// Returns the canonical actual request host. Content/admin origin separation must not be
        /// changed by query parameters, preview headers, or development emulation settings.
        /// </summary>
        public static string GetEffectiveHost(HttpContext ctx)
        {
            return NormalizeHost(ctx.Request.Host.Host);
        }

        private static string NormalizeHost(string? host)
        {
            var value = (host ?? string.Empty).Trim().TrimEnd('.');
            if (IPAddress.TryParse(value.Trim('[', ']'), out var address)) return address.ToString();
            try { return new IdnMapping().GetAscii(value).ToLowerInvariant(); }
            catch (ArgumentException) { return string.Empty; }
        }


        /// <summary>
        /// True if current request host is mapped to an EdgeDomain in config.
        /// </summary>
        public static bool IsMappedDomain(HttpContext ctx)
        {
            return !string.IsNullOrWhiteSpace(GetMappedDomain(ctx));
        }
    }
}
