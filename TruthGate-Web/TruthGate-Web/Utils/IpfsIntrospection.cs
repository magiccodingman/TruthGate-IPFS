namespace TruthGate_Web.Utils;

public static class IpfsIntrospection
{
    public static async Task<string?> TryGetWebUiCidAsync(string webUiUrl, IHttpClientFactory clientFactory, CancellationToken ct)
    {
        // Only the local node may identify the trusted Web UI. Do not follow redirects.
        var client = clientFactory.CreateClient("TruthGate.Gateway");
        using var request = new HttpRequestMessage(HttpMethod.Head, webUiUrl);
        request.Headers.CacheControl = new() { NoCache = true };
        using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        var status = (int)response.StatusCode;
        if (!response.IsSuccessStatusCode && status is not (301 or 302 or 303 or 307 or 308)) return null;
        if (response.Headers.Location is { } location)
        {
            var path = location.IsAbsoluteUri ? location.AbsolutePath : location.OriginalString.Split('?', '#')[0];
            var cid = FromPath(path);
            if (cid is not null) return cid;
        }
        if (response.Headers.TryGetValues("X-Ipfs-Roots", out var roots))
        {
            var cid = roots.SelectMany(x => x.Split(',', StringSplitOptions.TrimEntries)).FirstOrDefault(ContentIdentifier.IsCid);
            if (cid is not null) return cid;
        }
        if (response.Headers.TryGetValues("X-Ipfs-Path", out var paths))
            foreach (var path in paths)
                if (FromPath(path) is { } cid) return cid;
        var etag = response.Headers.ETag?.Tag.Trim('"');
        return ContentIdentifier.IsCid(etag) ? etag : null;
    }

    private static string? FromPath(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length >= 2 && parts[0] == "ipfs" && ContentIdentifier.IsCid(parts[1]) ? parts[1] : null;
    }
}
