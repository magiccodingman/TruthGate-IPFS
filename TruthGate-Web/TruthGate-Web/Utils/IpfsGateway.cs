using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Primitives;
using System.Collections.Concurrent;
using System.Reflection.Metadata;
using System.Text.Json;
using TruthGate_Web.Endpoints;
using TruthGate_Web.Services;

namespace TruthGate_Web.Utils
{
    public static class IpfsGateway
    {
        // ----- Cache keys -----
        private static string LsCacheKey(string cid, string canonicalDirectory) => $"ls:{cid}:{canonicalDirectory}";
        private static string ResolveCacheKey(string cid, string input) => $"resolve:{cid}:{input}";
        private static string ExistsCacheKey(string cid, string corrected) => $"exists:{cid}:{corrected}";
        private static string DomainCidCacheKey(string mfsPath) => $"cid:{mfsPath}";
        private sealed record PathResolution(bool Exists, string? Path);
        private static string LocalityCacheKey(string cid) => $"local:{cid}";


        public enum CacheMode
        {
            UseCache,  // read & write cache (today's behavior)
            Bypass,    // do not read cache and do not write cache
            Refresh    // do not read cache; write fresh results
        }

        private static MemoryCacheEntryOptions Tag(
            MemoryCacheEntryOptions opts, string? cid = null, string? mfsPath = null)
        {
            if (!string.IsNullOrWhiteSpace(cid))
                opts.AddExpirationToken(IpfsCacheIndex.GetCidToken(cid));
            if (!string.IsNullOrWhiteSpace(mfsPath))
                opts.AddExpirationToken(IpfsCacheIndex.GetMfsToken(mfsPath));

            // Optional: a global token lets you nuke *everything* instantly.
            opts.AddExpirationToken(IpfsCacheIndex.GetGlobalToken());
            return opts;
        }

        public static string NormalizeMfs(string path)
        {
            path = (path ?? "").Trim();
            if (string.IsNullOrEmpty(path)) return "/";
            if (!path.StartsWith("/")) path = "/" + path;
            // Collapse duplicate slashes, strip trailing except root
            path = "/" + string.Join("/", path.Split('/', StringSplitOptions.RemoveEmptyEntries));
            return path == "" ? "/" : path;
        }

        /// <summary>
        /// Validates a single-leaf name (no slashes, no traversal). Returns cleaned leaf or null.
        /// </summary>
        public static string? ToSafeLeaf(string input)
        {
            var s = (input ?? string.Empty).Trim();
            s = s.Replace('\\', '/').Trim('/');
            if (s.Length == 0) return null;
            if (s.Contains('/') || s.Contains("..")) return null;
            return s;
        }

        /// <summary>
        /// Resolve an /ipns/&lt;name&gt; to a root CID using the node API via your proxy pipeline.
        /// No caching by design (IPNS can change; you asked to keep it fresh).
        /// Returns <c>null</c> if resolve fails or the result is not an /ipfs/&lt;cid&gt; path.
        /// </summary>
        public static async Task<string?> ResolveIpnsToCidAsync(
            string ipnsName,
            IHttpClientFactory clientFactory,
            IApiKeyProvider keys, CancellationToken ct = default)
        {
            // Sanitize: single-leaf only (no slashes/traversal)
            var safe = ToSafeLeaf(ipnsName);
            if (safe is null) return null;

            // Build REST path for your proxy pipeline (not a full URL)
            // /api/v0/resolve?arg=/ipns/<name>&recursive=true
            // (recursive=true lets IPNS/DNSLink chase whatever it needs to reach the current record)
            var arg = $"/ipns/{safe}";
            var rest = $"/api/v0/resolve?arg={Uri.EscapeDataString(arg)}&recursive=true";

            using var res = await ApiProxyEndpoints.SendProxyApiRequest(rest, clientFactory, keys, ct: ct);
            if (!res.IsSuccessStatusCode) return null;

            var payload = await res.Content.ReadAsStringAsync(ct);

            // The HTTP API may return:
            //   1) JSON: {"Path":"/ipfs/<cid>[...optional subpath]"}
            //   2) Plain text: "/ipfs/<cid>[...optional subpath]\n"
            // We’ll accept both, then extract the leading CID.
            string? path = null;

            // Try JSON first
            try
            {
                using var doc = JsonDocument.Parse(payload);
                if (doc.RootElement.TryGetProperty("Path", out var pathProp))
                {
                    path = pathProp.GetString();
                }
            }
            catch
            {
                // Not JSON; fall back to plaintext
            }

            if (string.IsNullOrWhiteSpace(path))
                path = payload.Trim();

            if (string.IsNullOrWhiteSpace(path)) return null;

            // Expect something like "/ipfs/<cid>" or "/ipfs/<cid>/sub/path"
            // Extract the CID (the first segment after /ipfs/)
            if (!path.StartsWith("/ipfs/", StringComparison.OrdinalIgnoreCase))
                return null;

            var after = path.Substring("/ipfs/".Length).Trim('/');
            var firstSeg = after.Split('/', 2)[0];

            // Basic sanity: ensure it looks like a CID (we'll accept and let downstream validate further)
            // If you want to be stricter, you can add a CID regex or call /cid/format.
            return string.IsNullOrWhiteSpace(firstSeg) ? null : firstSeg;
        }

        /// <summary>
        /// Formats a CID via /api/v0/cid/format using the TruthGate proxy pipeline.
        /// Returns null if conversion isn’t possible (e.g., v0 constraints) or the node rejects it.
        /// </summary>
        public static async Task<string?> FormatCidAsync(
            string cid,
            int version,
            string baseEncoding,
            IHttpClientFactory clientFactory, IApiKeyProvider keys, CancellationToken ct = default)
        {
            // Build the IPFS API REST (not a full URL!) that your proxy will forward.
            // Example: /api/v0/cid/format?arg=<cid>&v=1&b=base32
            var rest = $"/api/v0/cid/format?arg={Uri.EscapeDataString(cid)}&v={version}&b={Uri.EscapeDataString(baseEncoding)}";

            using var res = await ApiProxyEndpoints.SendProxyApiRequest(rest, clientFactory, keys, ct: ct);
            if (!res.IsSuccessStatusCode) return null;

            var text = await res.Content.ReadAsStringAsync(ct);
            return text.Trim(); // ipfs typically includes a trailing newline
        }

        private static async Task<Dictionary<string, string>?> ListDirMapAsync(
    string cid, string dirCanonical, IHttpClientFactory factory, IMemoryCache cache, TimeSpan ttl,
    CacheMode mode = CacheMode.UseCache, CancellationToken ct = default)
        {
            var key = LsCacheKey(cid, (dirCanonical ?? "").Trim('/'));
            if (mode == CacheMode.UseCache && cache.TryGetValue(key, out Dictionary<string, string>? cached))
                return cached;

            var client = factory.CreateClient();
            var arg = string.IsNullOrWhiteSpace(dirCanonical) ? cid : $"{cid}/{dirCanonical.Trim('/')}";
            var url = $"http://127.0.0.1:5001/api/v0/ls?arg={Uri.EscapeDataString(arg)}";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return null;

            using var s = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);

            var dict = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (doc.RootElement.TryGetProperty("Objects", out var objs) && objs.GetArrayLength() > 0)
            {
                foreach (var link in objs[0].GetProperty("Links").EnumerateArray())
                {
                    var name = link.GetProperty("Name").GetString() ?? "";
                    if (!string.IsNullOrEmpty(name))
                        if (!dict.TryAdd(name, name)) dict[name] = ""; // Ambiguous case variants do not resolve arbitrarily.
                }
            }

            if (mode != CacheMode.Bypass)
            {
                cache.Set(key, dict, Tag(
                    new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, cid: cid));
            }

            return dict;
        }




        // ----- Path resolution (case-insensitive) -----
        public static async Task<string?> ResolvePathCaseInsensitiveAsync(
    string cid, string rest, IHttpClientFactory factory, IMemoryCache cache, TimeSpan ttl,
    CacheMode mode = CacheMode.UseCache, CancellationToken ct = default)
        {
            var decoded = Uri.UnescapeDataString(rest ?? "");
            var path = decoded.Trim('/');
            if (string.IsNullOrEmpty(path)) return ""; // root

            var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var resolved = new List<string>(segments.Length);
            var currentDir = "";

            for (int i = 0; i < segments.Length; i++)
            {
                var seg = segments[i];
                var map = await ListDirMapAsync(cid, currentDir, factory, cache, ttl, mode, ct);
                if (map is null) return null;
                if (!map.TryGetValue(seg, out var actual) || string.IsNullOrEmpty(actual)) return null;

                resolved.Add(actual);
                currentDir = string.Join('/', resolved);
            }

            return string.Join('/', resolved);
        }


        public static async Task<bool> PathExistsHeadAsync(
            string cid, string rest, int gatewayPort, IHttpClientFactory factory, CancellationToken ct = default)
        {
            var client = factory.CreateClient();
            var canonical = (rest ?? string.Empty).Trim('/');
            var headUrl = string.IsNullOrEmpty(canonical)
                ? $"http://127.0.0.1:{gatewayPort}/ipfs/{cid}"
                : $"http://127.0.0.1:{gatewayPort}/ipfs/{cid}/{canonical}";

            using var req = new HttpRequestMessage(HttpMethod.Head, headUrl);
            using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            return resp.IsSuccessStatusCode;
        }

        public static Task<(bool exists, string? correctedPath)> PathExistsInIpfsAsync(
    string cid,
    string rest,
    int gatewayPort,
    IHttpClientFactory factory,
    IMemoryCache cache,
    TimeSpan ttl, CancellationToken ct = default)
        {
            return PathExistsInIpfsAsync(
                cid, rest, gatewayPort, factory, cache, ttl, CacheMode.UseCache, ct);
        }


        // Returns: (exists, correctedPath)
        public static async Task<(bool exists, string? correctedPath)> PathExistsInIpfsAsync(
    string cid,
    string rest,
    int gatewayPort,
    IHttpClientFactory factory,
    IMemoryCache cache,
    TimeSpan ttl,
    CacheMode mode, CancellationToken ct = default)
        {
            string? correctedPath = null;

            var input = (rest ?? string.Empty).Trim('/');
            // Path lookup caches retain the requested case.
            if (string.IsNullOrEmpty(input)) return (true, "");

            // ✅ use variables, not expression-bodied locals
            var canReadCache = (mode == CacheMode.UseCache);
            var canWriteCache = (mode != CacheMode.Bypass);

            // A negative hit is a first-class value, never the empty root path.
            if (canReadCache && cache.TryGetValue<PathResolution>(ResolveCacheKey(cid, input), out var cached) && cached is not null)
                return (cached.Exists, cached.Path);

            // 2) Fast HEAD as-is
            if (await PathExistsHeadAsync(cid, input, gatewayPort, factory, ct))
            {
                correctedPath = input;

                if (canWriteCache)
                {
                    cache.Set(
                        ResolveCacheKey(cid, input),
                        new PathResolution(true, correctedPath),
                        Tag(new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, cid: cid)
                    );

                    cache.Set(
                        ExistsCacheKey(cid, correctedPath),
                        true,
                        Tag(new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, cid: cid)
                    );
                }
                return (true, correctedPath);
            }

            // 3) Slow: case-insensitive walk
            var resolved = await ResolvePathCaseInsensitiveAsync(cid, input, factory, cache, ttl, mode, ct);
            if (resolved is null)
            {
                if (canWriteCache)
                {
                    cache.Set(
                        ResolveCacheKey(cid, input),
                        new PathResolution(false, null),
                        Tag(new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, cid: cid)
                    );
                }
                return (false, null);
            }

            var ok = await PathExistsHeadAsync(cid, resolved, gatewayPort, factory, ct);
            correctedPath = ok ? resolved : null;

            if (canWriteCache)
            {
                cache.Set(
                    ResolveCacheKey(cid, input),
                    new PathResolution(ok, correctedPath),
                    Tag(new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, cid: cid)
                );

                cache.Set(
                    ExistsCacheKey(cid, resolved),
                    ok,
                    Tag(new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, cid: cid)
                );
            }

            return (ok, correctedPath);
        }

        public static async Task<string?> GetCidForMfsPathAsync(
    string mfsFolderPath, IHttpClientFactory factory, IMemoryCache cache, TimeSpan ttl,
    CacheMode mode = CacheMode.UseCache, CancellationToken ct = default)
        {
            mfsFolderPath = NormalizeMfs(mfsFolderPath);

            if (mode == CacheMode.UseCache)
                return await ResolveMfsFolderToCidCachedAsync(mfsFolderPath, factory, cache, ttl, ct);

            // Bypass/Refresh -> hit the node directly
            var cid = await ResolveMfsFolderToCidAsync(mfsFolderPath, factory, ct);

            if (mode == CacheMode.Refresh && !string.IsNullOrWhiteSpace(cid))
            {
                cache.Set(DomainCidCacheKey(mfsFolderPath), cid!,
                    Tag(new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = ttl }, cid: cid, mfsPath: mfsFolderPath));
            }

            return cid;
        }

        private static IEnumerable<string> EnumerateMfsAncestors(string mfsPath, bool includeSelf = true)
        {
            var p = NormalizeMfs(mfsPath);
            if (includeSelf) yield return p;

            while (p != "/")
            {
                var lastSlash = p.LastIndexOf('/');
                p = lastSlash <= 0 ? "/" : p.Substring(0, lastSlash);
                yield return p;
            }
        }

        public static void InvalidateMfsCascade(string mfsPath)
        {
            foreach (var a in EnumerateMfsAncestors(mfsPath, includeSelf: true))
                IpfsCacheIndex.InvalidateMfs(a);
        }


        public static async Task<string> EnsureMfsFolderExistsAsync(
    string mfsFolderPath, IHttpClientFactory factory, bool aggressiveGlobalInvalidate = false, CancellationToken ct = default)
        {
            mfsFolderPath = NormalizeMfs(mfsFolderPath);
            var existing = await ResolveMfsFolderToCidAsync(mfsFolderPath, factory, ct);
            if (!string.IsNullOrWhiteSpace(existing)) return existing!;

            var client = factory.CreateClient();
            var mkUrl = $"http://127.0.0.1:5001/api/v0/files/mkdir?arg={Uri.EscapeDataString(mfsFolderPath)}&parents=true";

            using (var mkReq = new HttpRequestMessage(HttpMethod.Post, mkUrl))
            using (var mkRes = await client.SendAsync(mkReq, ct))
            {
                if (!mkRes.IsSuccessStatusCode)
                    throw new InvalidOperationException($"mkdir failed for '{mfsFolderPath}' ({(int)mkRes.StatusCode})");
            }

            var after = await ResolveMfsFolderToCidAsync(mfsFolderPath, factory, ct);
            if (string.IsNullOrWhiteSpace(after))
                throw new InvalidOperationException($"mkdir succeeded but stat failed for '{mfsFolderPath}'");

            // Targeted: invalidate MFStoCID for this path and all parents (so new CIDs will be fetched)
            InvalidateMfsCascade(mfsFolderPath);

            // (optional) go-nuclear if you want: blow everything
            if (aggressiveGlobalInvalidate) IpfsCacheIndex.InvalidateAll();

            return after!;
        }


        // Convenience for “create by names” under a base path, return end CID.
        public static Task<string> EnsureMfsFolderPathAsync(
            string baseFolder, IEnumerable<string> names, IHttpClientFactory factory, CancellationToken ct = default)
        {
            baseFolder = NormalizeMfs(baseFolder);
            var tail = string.Join("/", (names ?? Array.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim('/')));
            var full = NormalizeMfs(baseFolder.TrimEnd('/') + "/" + tail);
            return EnsureMfsFolderExistsAsync(full, factory, ct: ct);
        }

        public static async Task<string> RenameMfsLeafAsync(
     string currentPath, string newLeafName, IHttpClientFactory factory, bool overwriteIfExists = false,
     bool aggressiveGlobalInvalidate = false, CancellationToken ct = default)
        {
            currentPath = NormalizeMfs(currentPath);
            newLeafName = (newLeafName ?? "").Trim();
            if (string.IsNullOrWhiteSpace(newLeafName))
                throw new ArgumentException("New leaf name is required.", nameof(newLeafName));

            var srcCid = await ResolveMfsFolderToCidAsync(currentPath, factory, ct);
            if (string.IsNullOrWhiteSpace(srcCid))
                throw new FileNotFoundException($"MFS path not found: {currentPath}");

            var slash = currentPath.LastIndexOf('/');
            var parent = slash <= 0 ? "/" : currentPath.Substring(0, slash);
            var dest = NormalizeMfs((parent.EndsWith("/") ? parent : parent + "/") + newLeafName);

            var client = factory.CreateClient();

            if (overwriteIfExists)
            {
                var rmUrl = $"http://127.0.0.1:5001/api/v0/files/rm?arg={Uri.EscapeDataString(dest)}&recursive=true";
                using var rmReq = new HttpRequestMessage(HttpMethod.Post, rmUrl);
                using var rmRes = await client.SendAsync(rmReq, ct);
                // ignore non-2xx; dest might not exist
            }

            var mvUrl = $"http://127.0.0.1:5001/api/v0/files/mv?arg={Uri.EscapeDataString(currentPath)}&arg={Uri.EscapeDataString(dest)}&parents=true";
            using (var mvReq = new HttpRequestMessage(HttpMethod.Post, mvUrl))
            using (var mvRes = await client.SendAsync(mvReq, ct))
            {
                if (!mvRes.IsSuccessStatusCode)
                    throw new IOException($"Rename failed: {currentPath} -> {dest} ({(int)mvRes.StatusCode})");
            }

            var newCid = await ResolveMfsFolderToCidAsync(dest, factory, ct);
            if (string.IsNullOrWhiteSpace(newCid))
                throw new IOException($"Rename succeeded but stat failed for destination: {dest}");

            // Targeted: invalidate MFS maps for source path, dest path, and their parents
            InvalidateMfsCascade(currentPath);
            InvalidateMfsCascade(dest);

            // Optionally nuke everything
            if (aggressiveGlobalInvalidate) IpfsCacheIndex.InvalidateAll();

            return newCid!;
        }



        // ----- MFS folder to root CID (with cache), and local presence checks -----
        public static async Task<string?> ResolveMfsFolderToCidCachedAsync(
            string mfsFolderPath, IHttpClientFactory factory, IMemoryCache cache, TimeSpan ttl, CancellationToken ct = default)
        {
            if (cache.TryGetValue<string>(DomainCidCacheKey(mfsFolderPath), out var cached))
                return cached;

            var cid = await ResolveMfsFolderToCidAsync(mfsFolderPath, factory, ct);
            if (!string.IsNullOrWhiteSpace(cid))
            {
                cache.Set(DomainCidCacheKey(mfsFolderPath), cid!,
                    new MemoryCacheEntryOptions
                    {
                        AbsoluteExpirationRelativeToNow = ttl
                    }.AddExpirationToken(IpfsCacheIndex.GetGlobalToken())
                     .AddExpirationToken(IpfsCacheIndex.GetMfsToken(mfsFolderPath)) // tag by MFS path
                     .AddExpirationToken(IpfsCacheIndex.GetCidToken(cid!)));       // and by CID for good measure
            }
            return cid;
        }

        public static async Task<bool> IsCidLocalCachedAsync(
            string cid, IHttpClientFactory factory, IMemoryCache cache, TimeSpan ttl, CancellationToken ct = default)
        {
            if (cache.TryGetValue<bool>(LocalityCacheKey(cid), out var cached))
                return cached;

            var isLocal = await IsCidLocalAsync(cid, factory, ct);
            cache.Set(LocalityCacheKey(cid), isLocal,
                new MemoryCacheEntryOptions
                {
                    AbsoluteExpirationRelativeToNow = ttl
                }.AddExpirationToken(IpfsCacheIndex.GetGlobalToken())
                 .AddExpirationToken(IpfsCacheIndex.GetCidToken(cid)));

            return isLocal;
        }

        public static async Task<string?> ResolveMfsFolderToCidAsync(
            string mfsFolderPath, IHttpClientFactory factory, CancellationToken ct = default)
        {
            var client = factory.CreateClient();
            var url = $"http://127.0.0.1:5001/api/v0/files/stat?arg={Uri.EscapeDataString(mfsFolderPath)}";

            using var req = new HttpRequestMessage(HttpMethod.Post, url);
            using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
            if (!res.IsSuccessStatusCode) return null;

            using var s = await res.Content.ReadAsStreamAsync(ct);
            using var doc = await JsonDocument.ParseAsync(s, cancellationToken: ct);
            if (doc.RootElement.TryGetProperty("Hash", out var hashProp))
                return hashProp.GetString();

            return null;
        }

        public static async Task<bool> IsCidLocalAsync(string cid, IHttpClientFactory factory, CancellationToken ct = default)
        {
            var client = factory.CreateClient();

            // 1) Prefer: pinned check
            {
                var url = $"http://127.0.0.1:5001/api/v0/pin/ls?arg={Uri.EscapeDataString(cid)}";
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (res.IsSuccessStatusCode) return true;
            }

            // 2) Fallback: root block present?
            {
                var url = $"http://127.0.0.1:5001/api/v0/block/stat?arg={Uri.EscapeDataString(cid)}";
                using var req = new HttpRequestMessage(HttpMethod.Post, url);
                using var res = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (res.IsSuccessStatusCode) return true;
            }

            return false;
        }

        // ----- Streaming transport and final-response delivery -----
        public static bool IsHopByHopHeader(string name) => name.Equals("Connection", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Transfer-Encoding", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Keep-Alive", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Proxy-Authenticate", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Proxy-Authorization", StringComparison.OrdinalIgnoreCase)
            || name.Equals("TE", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Trailer", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Upgrade", StringComparison.OrdinalIgnoreCase);

        private static bool IsCredentialHeader(string name) =>
            name.Equals("Cookie", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Authorization", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("X-API-Key", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("X-Admin-Key", StringComparison.OrdinalIgnoreCase) ||
            name.Equals(TruthGate_Web.Security.BrowserRequestSecurity.HeaderName, StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Origin", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("Referer", StringComparison.OrdinalIgnoreCase);

        /// <summary>Open upstream headers without touching the outward response, so a retry remains possible.</summary>
        public static async Task<HttpResponseMessage> OpenResponseAsync(HttpContext context, string targetUri,
            IHttpClientFactory clientFactory, bool forwardConditionals = true)
        {
            using var request = new HttpRequestMessage(new HttpMethod(context.Request.Method), targetUri);
            var detection = context.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpRequestBodyDetectionFeature>();
            var hasBody = detection?.CanHaveBody ?? (context.Request.ContentLength > 0 ||
                (!HttpMethods.IsGet(context.Request.Method) && !HttpMethods.IsHead(context.Request.Method) &&
                 context.Request.ContentLength != 0));
            if (hasBody)
            {
                request.Content = new StreamContent(new TruthGate_Web.Models.NonDisposingStream(context.Request.Body));
                if (context.Request.ContentLength is long length) request.Content.Headers.ContentLength = length;
            }
            var connectionHeaders = context.Request.Headers.Connection.ToString()
                .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var isKuboRpc = context.Request.Path.StartsWithSegments("/api/v0", StringComparison.OrdinalIgnoreCase);
            // TruthGate validates browser requests at its own boundary. Kubo sees a
            // server-to-server RPC without the browser's Origin or Referer.
            if (isKuboRpc) request.Headers.UserAgent.ParseAdd("TruthGate");
            foreach (var header in context.Request.Headers)
            {
                if ((isKuboRpc && header.Key.Equals("User-Agent", StringComparison.OrdinalIgnoreCase)) ||
                    header.Key.Equals("Host", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Content-Length", StringComparison.OrdinalIgnoreCase) ||
                    IsHopByHopHeader(header.Key) || connectionHeaders.Contains(header.Key) || IsCredentialHeader(header.Key)) continue;
                if (!forwardConditionals && (header.Key.StartsWith("If-", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Range", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Accept-Encoding", StringComparison.OrdinalIgnoreCase))) continue;
                if (!request.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray()))
                    request.Content?.Headers.TryAddWithoutValidation(header.Key, header.Value.ToArray());
            }
            if (!forwardConditionals) request.Headers.AcceptEncoding.ParseAdd("identity");
            return await clientFactory.CreateClient("TruthGate.Gateway").SendAsync(
                request, HttpCompletionOption.ResponseHeadersRead, context.RequestAborted);
        }

        public static async Task<bool> Proxy(HttpContext context, string targetUri, IHttpClientFactory clientFactory,
            bool rewriteIndexForCid = false, string? basePrefix = null, bool isStaticUrl = false,
            bool trustedWebUi = false)
        {
            using var response = await OpenResponseAsync(context, targetUri, clientFactory, !rewriteIndexForCid);
            return await WriteResponseAsync(context, response, rewriteIndexForCid, basePrefix, isStaticUrl, trustedWebUi);
        }

        public static async Task<bool> WriteResponseAsync(HttpContext context, HttpResponseMessage response,
            bool rewriteIndexForCid = false, string? basePrefix = null, bool isStaticUrl = false,
            bool trustedWebUi = false, string? mappedCid = null)
        {
            if (rewriteIndexForCid && response.StatusCode == System.Net.HttpStatusCode.PartialContent &&
                response.Content.Headers.ContentType?.MediaType?.Contains("text/html", StringComparison.OrdinalIgnoreCase) == true)
            {
                context.Response.StatusCode = StatusCodes.Status502BadGateway;
                context.Response.Headers.CacheControl = "private, no-store";
                context.Response.ContentType = "text/plain; charset=utf-8";
                if (!HttpMethods.IsHead(context.Request.Method))
                    await context.Response.WriteAsync("The upstream gateway returned incomplete HTML.", context.RequestAborted);
                return false;
            }
            context.Response.StatusCode = (int)response.StatusCode;
            var connectionHeaders = response.Headers.Connection.ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var header in response.Headers.Concat(response.Content.Headers))
            {
                if (IsHopByHopHeader(header.Key) || connectionHeaders.Contains(header.Key) ||
                    header.Key.Equals("Set-Cookie", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.StartsWith("Access-Control-", StringComparison.OrdinalIgnoreCase) ||
                    header.Key.Equals("Service-Worker-Allowed", StringComparison.OrdinalIgnoreCase) ||
                    (trustedWebUi && header.Key.Equals("Content-Security-Policy", StringComparison.OrdinalIgnoreCase))) continue;
                context.Response.Headers[header.Key] = header.Value.ToArray();
            }
            context.Response.Headers["X-Content-Type-Options"] = "nosniff";
            var isApi = context.Request.Path.StartsWithSegments("/api/v0", StringComparison.OrdinalIgnoreCase);
            var mediaType = response.Content.Headers.ContentType?.MediaType ?? "";
            var rewrite = rewriteIndexForCid && mediaType.Contains("text/html", StringComparison.OrdinalIgnoreCase) &&
                !string.IsNullOrWhiteSpace(basePrefix) && response.IsSuccessStatusCode;
            var cacheable = response.IsSuccessStatusCode || response.StatusCode == System.Net.HttpStatusCode.NotModified;
            context.Response.Headers.CacheControl = isApi || !cacheable || rewrite
                ? "private, no-store"
                : isStaticUrl
                    ? (context.User.Identity?.IsAuthenticated == true ? "private" : "public") + ", max-age=31536000, immutable"
                    : "no-cache, max-age=0, must-revalidate";
            context.Response.Headers.Remove("Pragma");

            if (context.Response.Headers.TryGetValue("Location", out var locations) &&
                Uri.TryCreate(locations.FirstOrDefault(), UriKind.Absolute, out var location) && location.IsLoopback)
            {
                context.Response.Headers.Location = location.PathAndQuery + location.Fragment;
            }
            if (!string.IsNullOrEmpty(mappedCid) && context.Response.Headers.TryGetValue("Location", out var mappedLocation))
            {
                var prefix = "/ipfs/" + mappedCid;
                var value = mappedLocation.ToString();
                if (value == prefix || value.StartsWith(prefix + "/", StringComparison.Ordinal) ||
                    value.StartsWith(prefix + "?", StringComparison.Ordinal) || value.StartsWith(prefix + "#", StringComparison.Ordinal))
                {
                    var relative = value[prefix.Length..];
                    context.Response.Headers.Location = relative.StartsWith('/') ? relative : "/" + relative;
                }
            }

            // HEAD describes the representation GET would send. Rewriting changes its
            // validators, encoding and length; remove those before the body-free return.
            if (rewrite)
            {
                foreach (var header in new[] { "ETag", "Last-Modified", "Content-Length", "Content-Range",
                    "Content-Encoding", "Accept-Ranges", "Content-MD5", "Content-Digest", "Digest", "Repr-Digest" })
                    context.Response.Headers.Remove(header);
                context.Response.ContentType = "text/html; charset=utf-8";
            }
            var ok = (int)response.StatusCode < 400;
            if (response.StatusCode == System.Net.HttpStatusCode.NotModified ||
                response.StatusCode == System.Net.HttpStatusCode.NoContent || HttpMethods.IsHead(context.Request.Method)) return ok;

            if (rewrite)
            {
                var html = await ReadRewrittenHtmlAsync(response.Content, context.RequestAborted);
                html = System.Text.RegularExpressions.Regex.Replace(html, "<base\\b[^>]*>", "",
                    System.Text.RegularExpressions.RegexOptions.IgnoreCase);
                html = RewriteRootRelativeAttributes(html, basePrefix!);
                // Keep all relative assets on the supported /ipfs or /ipns route. No root-query workaround.
                var csrf = trustedWebUi
                    ? context.RequestServices.GetRequiredService<Microsoft.AspNetCore.Antiforgery.IAntiforgery>()
                        .GetAndStoreTokens(context).RequestToken
                    : null;
                html = InjectAfterHead(html, $"<base href=\"{System.Net.WebUtility.HtmlEncode(basePrefix)}\" />\n" +
                    RuntimePrefixScript(basePrefix!, csrf));
                // Never unregister another application's workers or delete its browser storage.
                context.Response.Headers.Remove("ETag");
                context.Response.Headers.Remove("Last-Modified");
                context.Response.Headers.Remove("Content-Range");
                context.Response.Headers.Remove("Content-Encoding");
                var bytes = System.Text.Encoding.UTF8.GetBytes(html);
                context.Response.ContentLength = bytes.Length;
                context.Response.ContentType = "text/html; charset=utf-8";
                await context.Response.Body.WriteAsync(bytes, context.RequestAborted);
                return ok;
            }
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
            return ok;
        }

        private static async Task<string> ReadRewrittenHtmlAsync(HttpContent content, CancellationToken ct)
        {
            await using var upstream = await content.ReadAsStreamAsync(ct);
            Stream decoded = upstream;
            try
            {
                foreach (var encoding in content.Headers.ContentEncoding.Reverse())
                {
                    decoded = encoding.ToLowerInvariant() switch
                    {
                        "identity" => decoded,
                        "gzip" => new System.IO.Compression.GZipStream(decoded, System.IO.Compression.CompressionMode.Decompress),
                        "br" => new System.IO.Compression.BrotliStream(decoded, System.IO.Compression.CompressionMode.Decompress),
                        "deflate" => new System.IO.Compression.ZLibStream(decoded, System.IO.Compression.CompressionMode.Decompress),
                        _ => throw new InvalidDataException("The upstream HTML used an unsupported content encoding.")
                    };
                }
                using var body = new StreamContent(decoded);
                body.Headers.ContentType = content.Headers.ContentType;
                return await body.ReadAsStringAsync(ct);
            }
            finally { if (decoded != upstream) await decoded.DisposeAsync(); }
        }

        // --- Small HTML helpers (no external deps) ---

        static string InjectAfterHead(string html, string inject)
        {
            var idx = html.IndexOf("<head", StringComparison.OrdinalIgnoreCase);
            if (idx < 0) return html; // no head tag, skip
            var close = html.IndexOf(">", idx);
            if (close < 0) return html;
            return html.Insert(close + 1, "\n" + inject + "\n");
        }

        // Replace href="/..." | src="/..." | action="/..." with the CID/IPNS prefix.
        // Avoid double-prefixing /ipfs/ or /ipns/.
        static string RewriteRootRelativeAttributes(string html, string prefix)
        {
            // very targeted and safe-ish replacements without pulling a full HTML parser
            // patterns: href="/x", src="/x", action="/x"
            string[] attrs = { "href", "src", "action" };
            foreach (var attr in attrs)
            {
                // attr="/..."
                html = System.Text.RegularExpressions.Regex.Replace(
                    html,
                    $@"(?i)\b{attr}\s*=\s*""/(?!/|ipfs/|ipns/|api/v0/)([^""]*)""",
                    $"{attr}=\"{prefix}$1\"");

                // attr='/...'
                html = System.Text.RegularExpressions.Regex.Replace(
                    html,
                    $@"(?i)\b{attr}\s*=\s*'/(?!/|ipfs/|ipns/|api/v0/)([^']*)'",
                    $"{attr}='{prefix}$1'");
            }
            return html;
        }

        static string RuntimePrefixScript(string basePrefix, string? csrfToken = null)
        {
            var header = TruthGate_Web.Security.BrowserRequestSecurity.HeaderName;
            return $$"""
<script>
(function () {
  const base = {{System.Text.Json.JsonSerializer.Serialize(basePrefix)}};
  const token = {{System.Text.Json.JsonSerializer.Serialize(csrfToken)}};
  const header = {{System.Text.Json.JsonSerializer.Serialize(header)}};
  function target(raw) {
    const value = String(raw);
    const url = new URL(value, document.baseURI);
    if ((url.hostname === 'localhost' || url.hostname === '127.0.0.1') && url.port === '5001') {
      if (!token || !url.pathname.startsWith('/api/v0/')) throw new Error('Unsupported local node request');
      return new URL(url.pathname + url.search, location.origin);
    }
    if (url.origin !== location.origin) return url;
    if (url.pathname.startsWith('/api/v0/') || url.pathname.startsWith('/ipfs/') || url.pathname.startsWith('/ipns/')) return url;
    return new URL(base + url.pathname.replace(/^\//, '') + url.search + url.hash, location.origin);
  }
  function isRpc(url) { return token && url.origin === location.origin && url.pathname.startsWith('/api/v0/'); }
  const originalFetch = window.fetch.bind(window);
  window.fetch = function (input, init) {
    try {
      const source = input instanceof Request ? input.url : input;
      const url = target(source);
      let request = input instanceof Request ? new Request(url, input) : new Request(url, init);
      if (input instanceof Request && init) request = new Request(request, init);
      if (isRpc(url)) {
        const headers = new Headers(request.headers); headers.set(header, token);
        request = new Request(request, { headers, credentials: 'same-origin' });
      }
      return originalFetch(request);
    } catch (error) { return Promise.reject(error); }
  };
  const originalOpen = XMLHttpRequest.prototype.open;
  const originalSend = XMLHttpRequest.prototype.send;
  XMLHttpRequest.prototype.open = function (method, raw, ...args) {
    const url = target(raw); this.__truthGateRpc = !!isRpc(url);
    return originalOpen.call(this, method, url.href, ...args);
  };
  XMLHttpRequest.prototype.send = function (body) {
    if (this.__truthGateRpc) this.setRequestHeader(header, token);
    return originalSend.call(this, body);
  };
})();
</script>
""";
        }
    }
}
