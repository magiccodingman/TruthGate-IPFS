using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using Certes;
using Certes.Acme;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Https;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using TruthGate_Web.Configuration;
using TruthGate_Web.Models;
using TruthGate_Web.Services;
using Xunit;

namespace TruthGate_Web.Tests;

public sealed class CertificateChainTests : IDisposable
{
    private readonly TlsTestDirectory _files = new();

    [Fact]
    public void CachedIssuerValidityTransitionsEvenWhenLeafRemainsValid()
    {
        const string host = "issuer-window.example";
        using var material = TestCertificateChain.Create(host, daysRemaining: 250, includeRoot: false,
            issuerDaysRemaining: 150, allowLeafBeyondIssuer: true);
        var expiry = new DateTimeOffset(material.Intermediate.NotAfter.ToUniversalTime());
        var begins = new DateTimeOffset(material.Intermediate.NotBefore.ToUniversalTime());
        var window = TimeSpan.FromDays(14);
        Assert.Equal(CertificateState.NotYetValid,
            CertificateInspector.InspectBundle(material.Bundle, host, begins.AddMinutes(-1), window).State);
        Assert.Equal(CertificateState.Fresh,
            CertificateInspector.InspectBundle(material.Bundle, host, expiry.AddDays(-20), window).State);
        Assert.Equal(CertificateState.RenewalDue,
            CertificateInspector.InspectBundle(material.Bundle, host, expiry.AddDays(-1), window).State);
        Assert.Equal(CertificateState.Expired,
            CertificateInspector.InspectBundle(material.Bundle, host, expiry, window).State);
    }

    [Fact]
    public async Task CertesBundle_PreservesBothIssuersAndPrivateKeyThroughFileStore()
    {
        using var chain = TestCertificateChain.Create("site.example");
        Assert.Equal(2, chain.Bundle.Issuers.Count);
        Assert.True(chain.Bundle.Certificate.HasPrivateKey);
        Assert.True(chain.Bundle.HasCompleteChain);

        var store = new FileCertStore(_files.Path);
        await store.SaveBundleAsync("site.example", chain.Bundle, CancellationToken.None);
        using var loaded = await store.LoadBundleAsync("site.example", CancellationToken.None);
        Assert.NotNull(loaded);
        Assert.Equal(chain.Bundle.Certificate.Thumbprint, loaded.Certificate.Thumbprint);
        Assert.Equal(chain.Bundle.Issuers.Select(issuer => issuer.Thumbprint).Order(), loaded.Issuers.Select(issuer => issuer.Thumbprint).Order());
        Assert.True(loaded.Certificate.HasPrivateKey);
        Assert.True(loaded.HasCompleteChain);
        Assert.Contains(loaded.Context.IntermediateCertificates, certificate => certificate.Thumbprint == chain.Intermediate.Thumbprint);
        Assert.Empty(Directory.EnumerateFiles(_files.Path, "*.tmp"));
    }

    [Fact]
    public async Task DynamicSni_SendsEachHostsOwnIntermediateToRootOnlyClients()
    {
        using var first = TestCertificateChain.Create("first.example");
        using var second = TestCertificateChain.Create("second.example");
        AssertMissingIntermediateFails(first);
        AssertMissingIntermediateFails(second);
        var store = new FileCertStore(_files.Path);
        await store.SaveBundleAsync("first.example", first.Bundle, CancellationToken.None);
        await store.SaveBundleAsync("second.example", second.Bundle, CancellationToken.None);
        var config = new MutableTlsConfig(new Config
        {
            Domains = [new EdgeDomain { Domain = "first.example", UseSSL = "true" }, new EdgeDomain { Domain = "second.example", UseSSL = "true" }]
        });
        var live = _files.CreateProvider(config, store, new TestBundleIssuer((_, _) => throw new InvalidOperationException("Fresh certificates must not be reissued.")));
        await live.WarmCacheAsync("first.example");
        await live.WarmCacheAsync("second.example");

        await WithServer(live, async port =>
        {
            await VerifyHandshake(port, "first.example", first);
            await VerifyHandshake(port, "second.example", second);
        });
    }

    [Fact]
    public async Task AcmeChainWithoutRoot_IsServableWhenServerDoesNotTrustThePrivateRoot()
    {
        const string host = "staging.example";
        using var material = TestCertificateChain.Create(host, includeRoot: false);
        Assert.Single(material.Bundle.Issuers);
        Assert.True(material.Bundle.HasCompleteChain);
        var store = new FileCertStore(_files.Path, staging: true);
        await store.SaveBundleAsync(host, material.Bundle, CancellationToken.None);
        var live = _files.CreateProvider(MutableTlsConfig.ForHosts(host), store,
            new TestBundleIssuer((_, _) => throw new InvalidOperationException("A supplied intermediate must not require a trusted root on the server.")));
        await live.WarmCacheAsync(host);
        await WithServer(live, port => VerifyHandshake(port, host, material));
    }

    [Fact]
    public async Task RenewalAndRestart_KeepCompletePerHostContexts()
    {
        const string host = "renew.example";
        using var oldChain = TestCertificateChain.Create(host, daysRemaining: 10);
        using var replacement = TestCertificateChain.Create(host);
        var store = new FileCertStore(_files.Path);
        await store.SaveBundleAsync(host, oldChain.Bundle, CancellationToken.None);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issuer = new TestBundleIssuer(async (_, ct) =>
        {
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return replacement.Bundle;
        });
        var config = MutableTlsConfig.ForHosts(host);
        var live = _files.CreateProvider(config, store, issuer);
        await live.WarmCacheAsync(host);
        await WithServer(live, async port =>
        {
            var renewing = live.ReconcileAsync(host);
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
            try { await VerifyHandshake(port, host, oldChain); }
            finally { release.TrySetResult(); }
            await renewing;
            await VerifyHandshake(port, host, replacement);
        });

        var restarted = _files.CreateProvider(config, store, issuer);
        await restarted.WarmCacheAsync(host);
        await WithServer(restarted, port => VerifyHandshake(port, host, replacement));
        Assert.Equal(1, issuer.CallCount);
    }

    [Fact]
    public async Task LegacyLeafOnlyPfx_IsRepairedEvenWhenLeafIsFresh()
    {
        const string host = "legacy.example";
        using var chain = TestCertificateChain.Create(host);
        var store = new FileCertStore(_files.Path);
        await store.SaveAsync(host, chain.Bundle.Certificate, CancellationToken.None);
        using (var legacy = await store.LoadBundleAsync(host, CancellationToken.None))
        {
            Assert.NotNull(legacy);
            Assert.Equal(CertificateState.IncompleteChain,
                CertificateInspector.InspectBundle(legacy, host, DateTimeOffset.UtcNow, TimeSpan.FromDays(30)).State);
        }
        var issuer = new TestBundleIssuer((_, _) => Task.FromResult<CertificateBundle?>(chain.Bundle));
        var live = _files.CreateProvider(MutableTlsConfig.ForHosts(host), store, issuer);
        await live.ReconcileAsync(host);
        Assert.Equal(1, issuer.CallCount);
        Assert.Equal(2, live.TryLoadIssuedBundle(host)!.Issuers.Count);
        await WithServer(live, port => VerifyHandshake(port, host, chain));
    }

    [Fact]
    public async Task FailedRenewal_KeepsServingTheExistingCompleteChain()
    {
        const string host = "retry.example";
        using var chain = TestCertificateChain.Create(host, daysRemaining: 10);
        var store = new FileCertStore(_files.Path);
        await store.SaveBundleAsync(host, chain.Bundle, CancellationToken.None);
        var issuer = new TestBundleIssuer((_, _) => throw new IOException("Injected CA outage"));
        var live = _files.CreateProvider(MutableTlsConfig.ForHosts(host), store, issuer);
        await live.WarmCacheAsync(host);
        var context = live.GetServerCertificateContext(host);
        await live.ReconcileAsync(host);
        Assert.Same(context, live.GetServerCertificateContext(host));
        Assert.Equal(1, issuer.CallCount);
        await WithServer(live, port => VerifyHandshake(port, host, chain));
    }

    [Fact]
    public async Task UnchangedPfx_ReusesBundleAndExternalReplacementInvalidatesCache()
    {
        const string host = "cache.example";
        using var first = TestCertificateChain.Create(host);
        using var second = TestCertificateChain.Create(host);
        var disk = new FileCertStore(_files.Path);
        var store = new CountingCertificateStore(disk);
        await disk.SaveBundleAsync(host, first.Bundle, CancellationToken.None);
        var live = _files.CreateProvider(MutableTlsConfig.ForHosts(host), store, new TestBundleIssuer((_, _) => throw new InvalidOperationException("Fresh certificates must not be reissued.")));
        await live.WarmCacheAsync(host);
        var context = live.GetServerCertificateContext(host);
        await live.ReconcileAsync(host);
        await live.ReconcileAsync(host);
        Assert.Equal(1, store.LoadCount);
        Assert.Same(context, live.GetServerCertificateContext(host));

        await disk.SaveBundleAsync(host, second.Bundle, CancellationToken.None);
        File.SetLastWriteTimeUtc(System.IO.Path.Combine(_files.Path, $"{host}.pfx"), DateTime.UtcNow.AddSeconds(2));
        await live.ReconcileAsync(host);
        Assert.Equal(2, store.LoadCount);
        Assert.Equal(second.Bundle.Certificate.Thumbprint, live.GetServerCertificateContext(host).TargetCertificate.Thumbprint);
        Assert.NotSame(context, live.GetServerCertificateContext(host));
    }

    private static void AssertMissingIntermediateFails(TestCertificateChain material)
    {
        using var incomplete = new X509Chain();
        incomplete.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
        incomplete.ChainPolicy.CustomTrustStore.Add(material.Root);
        incomplete.ChainPolicy.DisableCertificateDownloads = true;
        incomplete.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        Assert.False(incomplete.Build(material.Bundle.Certificate));
        Assert.Contains(incomplete.ChainStatus, status => status.Status.HasFlag(X509ChainStatusFlags.PartialChain));
    }

    private static async Task WithServer(LiveCertProvider live, Func<int, Task> test)
    {
        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.ConfigureKestrel(options => options.Listen(IPAddress.Loopback, 0, listen =>
            listen.UseHttps(new TlsHandshakeCallbackOptions
            {
                OnConnection = context => new ValueTask<SslServerAuthenticationOptions>(new SslServerAuthenticationOptions
                {
                    ServerCertificateContext = live.GetServerCertificateContext(context.ClientHelloInfo.ServerName),
                    ApplicationProtocols = [SslApplicationProtocol.Http2, SslApplicationProtocol.Http11]
                })
            })));
        await using var app = builder.Build();
        app.MapGet("/", () => "ok");
        await app.StartAsync();
        try { await test(new Uri(app.Urls.Single()).Port); }
        finally { await app.StopAsync(); }
    }

    private static async Task VerifyHandshake(int port, string host, TestCertificateChain expected)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        using var connection = new TcpClient();
        await connection.ConnectAsync(IPAddress.Loopback, port, deadline.Token);
        using var stream = new SslStream(connection.GetStream());
        var policy = new X509ChainPolicy
        {
            TrustMode = X509ChainTrustMode.CustomRootTrust,
            RevocationMode = X509RevocationMode.NoCheck,
            DisableCertificateDownloads = true
        };
        // The client receives no intermediate through policy or the machine store.
        // The server must send it through the dynamically selected TLS context.
        policy.CustomTrustStore.Add(expected.Root);
        await stream.AuthenticateAsClientAsync(new SslClientAuthenticationOptions
        {
            TargetHost = host,
            CertificateChainPolicy = policy,
            ApplicationProtocols = [SslApplicationProtocol.Http11]
        }, deadline.Token);
        Assert.Equal(expected.Bundle.Certificate.Thumbprint, stream.RemoteCertificate?.GetCertHashString());
        Assert.Equal(SslApplicationProtocol.Http11, stream.NegotiatedApplicationProtocol);
    }

    private sealed class CountingCertificateStore(FileCertStore inner) : ICertificateStore, IVersionedCertificateStore
    {
        public int LoadCount { get; private set; }
        public string? GetVersion(string host) => inner.GetVersion(host);
        public Task<X509Certificate2?> LoadAsync(string host, CancellationToken ct) => inner.LoadAsync(host, ct);
        public Task SaveAsync(string host, X509Certificate2 certificate, CancellationToken ct) => inner.SaveAsync(host, certificate, ct);
        public async Task<CertificateBundle?> LoadBundleAsync(string host, CancellationToken ct)
        {
            LoadCount++;
            return await inner.LoadBundleAsync(host, ct);
        }
        public Task SaveBundleAsync(string host, CertificateBundle bundle, CancellationToken ct) => inner.SaveBundleAsync(host, bundle, ct);
    }

    public void Dispose() => _files.Dispose();
}

internal sealed class TestCertificateChain : IDisposable
{
    public required X509Certificate2 Root { get; init; }
    public required X509Certificate2 Intermediate { get; init; }
    public required CertificateBundle Bundle { get; init; }

    public static TestCertificateChain Create(string host, int daysRemaining = 90, bool includeRoot = true,
        int issuerDaysRemaining = 180, bool allowLeafBeyondIssuer = false)
    {
        var now = DateTimeOffset.UtcNow;
        var unique = Guid.NewGuid().ToString("N");
        using var rootKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var root = Request($"root-{unique}", rootKey, ca: true).CreateSelfSigned(now.AddDays(-1), now.AddDays(365));
        using var intermediateKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        using var intermediatePublic = Request($"issuer-{unique}", intermediateKey, ca: true)
            .Create(root, allowLeafBeyondIssuer ? now.AddDays(1) : now.AddDays(-1), now.AddDays(issuerDaysRemaining), RandomNumberGenerator.GetBytes(16));
        using var intermediate = intermediatePublic.CopyWithPrivateKey(intermediateKey);
        using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var leafRequest = Request(host, leafKey, ca: false);
        var san = new SubjectAlternativeNameBuilder();
        san.AddDnsName(host);
        leafRequest.CertificateExtensions.Add(san.Build());
        leafRequest.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new("1.3.6.1.5.5.7.3.1") }, false));
        using var leafPublic = allowLeafBeyondIssuer
            ? leafRequest.Create(intermediate.SubjectName, X509SignatureGenerator.CreateForECDsa(intermediateKey),
                now.AddMinutes(-5), now.AddDays(daysRemaining), RandomNumberGenerator.GetBytes(16))
            : leafRequest.Create(intermediate, now.AddMinutes(-5), now.AddDays(daysRemaining), RandomNumberGenerator.GetBytes(16));
        var pem = string.Join('\n', leafPublic.ExportCertificatePem(), intermediatePublic.ExportCertificatePem());
        if (includeRoot)
            pem += "\n" + root.ExportCertificatePem();
        var downloadedShape = new CertificateChain(pem);
        var bundle = CertesAcmeIssuer.BuildCertificateBundle(downloadedShape, KeyFactory.FromPem(leafKey.ExportPkcs8PrivateKeyPem()));
        return new TestCertificateChain
        {
            Root = X509CertificateLoader.LoadCertificate(root.RawData),
            Intermediate = X509CertificateLoader.LoadCertificate(intermediatePublic.RawData),
            Bundle = bundle
        };
    }

    private static CertificateRequest Request(string name, ECDsa key, bool ca)
    {
        var request = new CertificateRequest($"CN={name}", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(ca, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(ca ? X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign : X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        return request;
    }

    public void Dispose() { Bundle.Dispose(); Intermediate.Dispose(); Root.Dispose(); }
}

internal sealed class TlsTestDirectory : IDisposable
{
    private readonly List<X509Certificate2> _fallbacks = [];
    public string Path { get; } = System.IO.Path.Combine(System.IO.Path.GetTempPath(), $"truthgate-chain-tests-{Guid.NewGuid():N}");

    public TlsTestDirectory() => Directory.CreateDirectory(Path);

    public LiveCertProvider CreateProvider(IConfigService config, ICertificateStore store, IAcmeIssuer issuer,
        int maxPending = 64, IReadOnlyCollection<string>? managementHosts = null)
    {
        var fallback = KestrelExtensions.CreateSelfSignedServerCert(["localhost"]);
        _fallbacks.Add(fallback);
        return new LiveCertProvider(new SelfSignedCertCache(fallback, System.IO.Path.Combine(Path, $"fallback-{Guid.NewGuid():N}.pfx")),
            store, issuer, config, NullLogger<LiveCertProvider>.Instance, maxPendingIssuance: maxPending,
            managementHosts: managementHosts);
    }

    public void Dispose()
    {
        foreach (var fallback in _fallbacks)
            fallback.Dispose();
        Directory.Delete(Path, recursive: true);
    }
}

internal sealed class MutableTlsConfig(Config initial) : IConfigService, IConfigVersionSource
{
    private Config _config = initial;
    private long _version = 1;
    private readonly object _lock = new();
    private int _reads;
    public long Version => Interlocked.Read(ref _version);
    public int ReadCount => Volatile.Read(ref _reads);
    public string ConfigPath => string.Empty;
    public static MutableTlsConfig ForHosts(params string[] hosts) => new(new Config
    {
        Domains = hosts.Select(host => new EdgeDomain { Domain = host, UseSSL = "true" }).ToList()
    });
    public Config Get()
    {
        Interlocked.Increment(ref _reads);
        lock (_lock) return JsonSerializer.Deserialize<Config>(JsonSerializer.SerializeToUtf8Bytes(_config))!;
    }
    public Task SaveAsync(Config config, CancellationToken ct = default)
    {
        lock (_lock) { _config = config; Interlocked.Increment(ref _version); }
        return Task.CompletedTask;
    }
    public Task UpdateAsync(Action<Config> mutator, CancellationToken ct = default)
    {
        lock (_lock) { mutator(_config); Interlocked.Increment(ref _version); }
        return Task.CompletedTask;
    }
}

internal sealed class TestBundleIssuer(Func<string, CancellationToken, Task<CertificateBundle?>> handler) : IAcmeIssuer
{
    private int _calls;
    public int CallCount => Volatile.Read(ref _calls);
    public Task<X509Certificate2?> IssueOrRenewAsync(string host, CancellationToken ct = default)
        => throw new InvalidOperationException("The provider must request the whole bundle.");
    public Task<CertificateBundle?> IssueOrRenewBundleAsync(string host, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _calls);
        return handler(host, ct);
    }
}
