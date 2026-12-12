using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.FileProviders;
using Microsoft.Net.Http.Headers;
using TruthGate_Web.Models;
using TruthGate_Web.Services;

namespace TruthGate_Web.Tests;

internal sealed class PublishingHostEnvironment : IWebHostEnvironment
{
    public string EnvironmentName { get; set; } = "Production";
    public string ApplicationName { get; set; } = "TruthGate-Web.Tests";
    public string WebRootPath { get; set; } = "/unused";
    public IFileProvider WebRootFileProvider { get; set; } = new NullFileProvider();
    public string ContentRootPath { get; set; } = "/unused";
    public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
}

internal sealed class PublishingConfig(Config value, string configPath) : IConfigService
{
    private Config _value = value;
    public string ConfigPath { get; } = configPath;
    public Config Get() => JsonSerializer.Deserialize<Config>(JsonSerializer.Serialize(_value))!;
    public Task SaveAsync(Config value, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        _value = value;
        return Task.CompletedTask;
    }
    public Task UpdateAsync(Action<Config> mutator, CancellationToken ct = default)
    {
        ct.ThrowIfCancellationRequested();
        mutator(_value);
        return Task.CompletedTask;
    }
}

internal sealed class PublishingKeys : IApiKeyProvider
{
    public string GetCurrentKey() => "internal-test-key";
    public bool IsValid(string? key) => key == GetCurrentKey();
    public DateTimeOffset CreatedAt => DateTimeOffset.MinValue;
    public DateTimeOffset ExpiresAt => DateTimeOffset.MaxValue;
}

/// <summary>
/// In-memory Kubo API at the HTTP boundary. Exercises the production adapter and multipart writer;
/// immutable snapshots model copies by CID, while injected failures exercise promotion recovery.
/// </summary>
internal sealed class PublishingKubo : HttpMessageHandler, IHttpClientFactory
{
    internal sealed record Request(string Command, string[] Args);
    public Dictionary<string, string> Files { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Directories { get; } = new(StringComparer.Ordinal) { "/" };
    public Dictionary<string, Dictionary<string, string>> Ipfs { get; } = new(StringComparer.Ordinal);
    public HashSet<string> Pins { get; } = new(StringComparer.Ordinal);
    public Dictionary<string, string> Keys { get; } = new(StringComparer.Ordinal);
    public List<Request> Requests { get; } = [];
    public List<string> Published { get; } = [];
    public Func<Request, HttpResponseMessage?>? Respond { get; set; }
    public Func<Request, string?>? Fail { get; set; }
    public string ResolvedCid { get; set; } = "pointer1";
    private readonly Dictionary<string, string> _rootCids = new(StringComparer.Ordinal);

    public HttpClient CreateClient(string name = "") => new(this, disposeHandler: false);

    public void Put(string path, string content)
    {
        Files[path] = content;
        var parent = path[..path.LastIndexOf('/')];
        MakeDirectory(parent);
        foreach (var root in _rootCids.Keys.Where(root => path.StartsWith(root + "/", StringComparison.Ordinal)).ToArray())
            _rootCids.Remove(root);
    }

    public void MakeDirectory(string path)
    {
        while (!string.IsNullOrEmpty(path) && path != "/")
        {
            Directories.Add(path);
            var slash = path.LastIndexOf('/');
            path = slash <= 0 ? "" : path[..slash];
        }
    }

    public string Hash(string path)
    {
        if (_rootCids.TryGetValue(path, out var known)) return known;
        var content = Files.TryGetValue(path, out var file) ? file : string.Join("\n", Files
            .Where(p => p.Key.StartsWith(path + "/", StringComparison.Ordinal))
            .OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => p.Key[(path.Length + 1)..] + "=" + p.Value));
        var cid = "baf-test-" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));
        if (Directories.Contains(path))
            Ipfs[cid] = Files.Where(p => p.Key.StartsWith(path + "/", StringComparison.Ordinal))
                .ToDictionary(p => p.Key[(path.Length + 1)..], p => p.Value, StringComparer.Ordinal);
        return cid;
    }

    public void Mount(string cid, string destination)
    {
        MakeDirectory(destination);
        foreach (var (relative, content) in Ipfs[cid]) Put(destination + "/" + relative, content);
        _rootCids[destination] = cid;
    }

    public void Remove(string path)
    {
        foreach (var file in Files.Keys.Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal)).ToArray()) Files.Remove(file);
        foreach (var directory in Directories.Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal)).ToArray()) Directories.Remove(directory);
        foreach (var root in _rootCids.Keys.Where(p => p == path || p.StartsWith(path + "/", StringComparison.Ordinal) || path.StartsWith(p + "/", StringComparison.Ordinal)).ToArray()) _rootCids.Remove(root);
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var query = QueryHelpers.ParseQuery(request.RequestUri!.Query);
        var args = query.TryGetValue("arg", out var values) ? values.Select(v => v!).ToArray() : [];
        var command = request.RequestUri.AbsolutePath;
        var observed = new Request(command, args);
        Requests.Add(observed);
        if (Respond?.Invoke(observed) is { } response) return response;
        var failure = Fail?.Invoke(observed);
        if (failure is not null) return Error(failure);
        string Arg(int index = 0) => args.Length > index ? args[index] : "";
        bool Exists(string path) => Directories.Contains(path) || Files.ContainsKey(path);

        switch (command)
        {
            case "/api/v0/files/stat":
                return Exists(Arg()) ? Json(new { Hash = Hash(Arg()) }) : Missing();
            case "/api/v0/files/mkdir":
                MakeDirectory(Arg());
                return Ok();
            case "/api/v0/files/write":
                Put(Arg(), await ReadFilePartAsync(request.Content!, ct));
                return Ok();
            case "/api/v0/files/read":
                return Files.TryGetValue(Arg(), out var text) ? Ok(text) : Missing();
            case "/api/v0/files/rm":
                if (!Exists(Arg())) return Missing();
                Remove(Arg());
                return Ok();
            case "/api/v0/files/cp":
            case "/api/v0/files/mv":
            {
                var source = Arg();
                var destination = Arg(1);
                if (Exists(destination)) return Error("file already exists");
                if (source.StartsWith("/ipfs/", StringComparison.Ordinal))
                {
                    var cid = source[6..];
                    if (!Ipfs.ContainsKey(cid)) return Error("remote DAG is unavailable");
                    Mount(cid, destination);
                }
                else if (Files.TryGetValue(source, out var data)) Put(destination, data);
                else if (Directories.Contains(source)) Mount(Hash(source), destination);
                else return Missing();
                if (command.EndsWith("/mv", StringComparison.Ordinal)) Remove(source);
                return Ok();
            }
            case "/api/v0/files/ls":
            {
                var root = Arg();
                if (!Directories.Contains(root)) return Missing();
                var entries = Directories.Where(path => path.StartsWith(root + "/", StringComparison.Ordinal)
                        && !path[(root.Length + 1)..].Contains('/'))
                    .Select(path => new { Name = path[(root.Length + 1)..], Hash = Hash(path), Type = 1 }).ToArray();
                return Json(new { Entries = entries });
            }
            case "/api/v0/pin/add":
                if (!Ipfs.ContainsKey(Arg())) return Error("remote DAG is unavailable");
                Pins.Add(Arg());
                return Json(new { Pins = new[] { Arg() } });
            case "/api/v0/pin/rm":
                Pins.Remove(Arg());
                return Ok();
            case "/api/v0/pin/ls":
                return Pins.Contains(Arg()) ? Json(new { Keys = new Dictionary<string, object> { [Arg()] = new { Type = "recursive" } } })
                    : Error("not pinned or pinned indirectly");
            case "/api/v0/key/list":
                return Json(new { Keys = Keys.Select(k => new { Name = k.Key, Id = k.Value }).ToArray() });
            case "/api/v0/key/gen":
                Keys[Arg()] = "peer-publishing-test";
                return Json(new { Name = Arg(), Id = Keys[Arg()] });
            case "/api/v0/name/publish":
                Published.Add(Arg().Replace("/ipfs/", "", StringComparison.Ordinal));
                return Json(new { Name = "peer-publishing-test", Value = Arg() });
            case "/api/v0/name/resolve":
                return Json(new { Path = "/ipfs/" + ResolvedCid });
            case "/api/v0/cat":
            {
                var segments = Arg().Split('/', 3, StringSplitOptions.RemoveEmptyEntries);
                if (segments.Length != 3 || !Ipfs.TryGetValue(segments[1], out var tree)) return Error("remote DAG is unavailable");
                return tree.TryGetValue(segments[2], out var data) ? Ok(data) : Error("no link named " + segments[2]);
            }
            case "/api/v0/routing/provide":
                return Ok();
            default:
                throw new InvalidOperationException("Unexpected Kubo command: " + request.RequestUri);
        }
    }

    private static async Task<string> ReadFilePartAsync(HttpContent content, CancellationToken ct)
    {
        if (content is MultipartFormDataContent multipart) return await multipart.First().ReadAsStringAsync(ct);
        var header = MediaTypeHeaderValue.Parse(content.Headers.ContentType!.ToString());
        if (!header.MediaType.Value!.StartsWith("multipart/", StringComparison.Ordinal)) return await content.ReadAsStringAsync(ct);
        var boundary = HeaderUtilities.RemoveQuotes(header.Boundary).Value!;
        var reader = new MultipartReader(boundary, await content.ReadAsStreamAsync(ct));
        var part = await reader.ReadNextSectionAsync(ct) ?? throw new InvalidOperationException("Missing multipart file.");
        using var stream = new StreamReader(part.Body, Encoding.UTF8);
        return await stream.ReadToEndAsync(ct);
    }

    private static HttpResponseMessage Json(object value) => new(HttpStatusCode.OK)
    { Content = new StringContent(JsonSerializer.Serialize(value), Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Ok(string body = "") => new(HttpStatusCode.OK) { Content = new StringContent(body) };
    private static HttpResponseMessage Error(string message) => new(HttpStatusCode.InternalServerError) { Content = new StringContent(message) };
    private static HttpResponseMessage Missing() => Error("file does not exist");
}
