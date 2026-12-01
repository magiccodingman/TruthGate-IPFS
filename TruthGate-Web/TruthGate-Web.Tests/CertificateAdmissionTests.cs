using System.Collections.Concurrent;
using System.Security.Cryptography.X509Certificates;
using TruthGate_Web.Configuration;
using TruthGate_Web.Models;
using Xunit;

namespace TruthGate_Web.Tests;

public sealed class CertificateAdmissionTests : IDisposable
{
    private readonly TlsTestDirectory _files = new();

    [Fact]
    public async Task ExplicitManagementHost_IsIssuedWithoutCreatingAContentMapping()
    {
        const string host = "admin.example";
        using var chain = TestCertificateChain.Create(host);
        var config = MutableTlsConfig.ForHosts();
        var issuer = new TestBundleIssuer((_, _) => Task.FromResult<CertificateBundle?>(chain.Bundle));
        var live = _files.CreateProvider(config, new FileCertStore(_files.Path), issuer,
            managementHosts: ["ADMIN.EXAMPLE."]);

        Assert.Equal(SslDecisionKind.RealIfPresent, live.DecideForHostIncludingStarish(host).Kind);
        Assert.Equal<string>([host], live.EnumerateDesiredHosts());
        Assert.Equal(SslDecisionKind.SelfSigned, live.DecideForHostIncludingStarish("unconfigured.admin.example").Kind);
        Assert.False(live.TryQueueIssueIfMissing("unconfigured.admin.example"));
        await live.ReconcileAsync(host);

        Assert.Equal(1, issuer.CallCount);
        Assert.Equal(chain.Bundle.Certificate.Thumbprint, live.GetServerCertificateContext(host).TargetCertificate.Thumbprint);
        Assert.Empty(config.Get().Domains);
    }

    [Fact]
    public async Task NestedAndDisabledIpnsNames_DoNotAllocateIssuanceState()
    {
        var config = new MutableTlsConfig(new Config
        {
            IpnsWildCardSubDomain = new IpnsWildCardSubDomain { WildCardSubDomain = "ipns.example", UseSSL = "true" },
            Domains =
            [
                new EdgeDomain { Domain = "site.example", UseSSL = "true", IpnsKeyName = "site-key", IpnsPeerId = "k51authorized" },
                new EdgeDomain { Domain = "disabled.example", UseSSL = "false", IpnsKeyName = "disabled-key" }
            ]
        });
        var issuer = new TestBundleIssuer((_, _) => Task.FromResult<CertificateBundle?>(null));
        var live = _files.CreateProvider(config, new EmptyCertificateStore(), issuer);

        Assert.Equal(SslDecisionKind.RealIfPresent, live.DecideForHostIncludingStarish("site-key.IPNS.EXAMPLE.").Kind);
        Assert.Equal(SslDecisionKind.RealIfPresent, live.DecideForHostIncludingStarish("k51authorized.ipns.example").Kind);
        Assert.Equal(SslDecisionKind.SelfSigned, live.DecideForHostIncludingStarish("disabled-key.ipns.example").Kind);
        Assert.Equal(SslDecisionKind.NoneFailTls, live.DecideForHostIncludingStarish("disabled.example").Kind);
        for (var index = 0; index < 1000; index++)
        {
            var nested = $"site-key.unconfigured-{index}.ipns.example";
            Assert.Equal(SslDecisionKind.SelfSigned, live.DecideForHostIncludingStarish(nested).Kind);
            Assert.False(live.TryQueueIssueIfMissing(nested));
            Assert.Equal(live.GetSelfSigned().Thumbprint, live.GetServerCertificateContext(nested).TargetCertificate.Thumbprint);
        }
        Assert.Equal(0, issuer.CallCount);
        Assert.Equal(0, live.PendingIssuanceCount);
        Assert.Empty(live.GetStatusSnapshot());
        Assert.Equal(1, config.ReadCount);

        // A new committed configuration invalidates the index once, including
        // canonical IPNS names derived from a domain whose TLS was disabled.
        await config.UpdateAsync(value => value.Domains[0].UseSSL = "false");
        Assert.False(live.TryQueueIssueIfMissing("site-key.ipns.example"));
        Assert.Empty(live.EnumerateDesiredHosts());
        Assert.Equal(2, config.ReadCount);
    }

    [Fact]
    public async Task PendingAndRunningWork_IsBoundedUnderConcurrentAdmission()
    {
        var hosts = Enumerable.Range(0, 100).Select(index => $"site-{index}.example").ToArray();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var active = 0;
        var peak = 0;
        var issuer = new TestBundleIssuer(async (_, ct) =>
        {
            var running = Interlocked.Increment(ref active);
            int observed;
            do { observed = Volatile.Read(ref peak); }
            while (running > observed && Interlocked.CompareExchange(ref peak, running, observed) != observed);
            try { await release.Task.WaitAsync(ct); return null; }
            finally { Interlocked.Decrement(ref active); }
        });
        var live = _files.CreateProvider(MutableTlsConfig.ForHosts(hosts), new EmptyCertificateStore(), issuer, maxPending: 8);
        var accepted = 0;
        Task[] completions;
        try
        {
            Parallel.ForEach(hosts, host =>
            {
                if (live.TryQueueIssueIfMissing(host))
                    Interlocked.Increment(ref accepted);
            });
            Assert.Equal(8, accepted);
            Assert.Equal(8, live.PendingIssuanceCount);
            Assert.Equal(2, issuer.CallCount);
            completions = hosts.Select(host => live.ReconcileAsync(host)).ToArray();
            Assert.Equal(8, live.PendingIssuanceCount);
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(completions).WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(0, live.PendingIssuanceCount);
        Assert.InRange(peak, 1, 2);
        Assert.Equal(8, issuer.CallCount);
    }

    [Fact]
    public async Task RemovedQueuedHost_IsCancelledBeforeAnAcmeOrderStarts()
    {
        var config = MutableTlsConfig.ForHosts("one.example", "two.example", "removed.example");
        var started = new ConcurrentBag<string>();
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issuer = new TestBundleIssuer(async (host, ct) =>
        {
            started.Add(host);
            await release.Task.WaitAsync(ct);
            return null;
        });
        var live = _files.CreateProvider(config, new EmptyCertificateStore(), issuer, maxPending: 4);
        var first = live.ReconcileAsync("one.example");
        var second = live.ReconcileAsync("two.example");
        var queued = live.ReconcileAsync("removed.example");
        try
        {
            Assert.Equal(3, live.PendingIssuanceCount);
            Assert.Equal(2, issuer.CallCount);
            await config.UpdateAsync(value => value.Domains.RemoveAll(domain => domain.Domain == "removed.example"));
            Assert.DoesNotContain("removed.example", live.EnumerateDesiredHosts());
            await queued.WaitAsync(TimeSpan.FromSeconds(5));
            Assert.Equal(2, live.PendingIssuanceCount);
            Assert.DoesNotContain("removed.example", started);
            Assert.DoesNotContain(live.GetStatusSnapshot(), status => status.Host == "removed.example");
        }
        finally { release.TrySetResult(); }
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(2, issuer.CallCount);
    }

    [Fact]
    public async Task RemovedActiveHost_CannotInstallALateIssuerResult()
    {
        const string host = "removed.example";
        using var chain = TestCertificateChain.Create(host);
        var config = MutableTlsConfig.ForHosts(host);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var issuer = new TestBundleIssuer(async (_, _) =>
        {
            entered.TrySetResult();
            // Simulate a CA request that has already been sent and ignores cancellation.
            await release.Task;
            return chain.Bundle;
        });
        var store = new FileCertStore(_files.Path);
        var live = _files.CreateProvider(config, store, issuer);
        var issuing = live.ReconcileAsync(host);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5));
        try
        {
            await config.UpdateAsync(value => value.Domains.Clear());
            Assert.Empty(live.EnumerateDesiredHosts());
        }
        finally { release.TrySetResult(); }
        await issuing.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Null(await store.LoadBundleAsync(host, CancellationToken.None));
        Assert.Null(live.TryLoadIssuedBundle(host));
        Assert.Empty(live.GetStatusSnapshot());
        Assert.Equal(0, live.PendingIssuanceCount);
    }

    private sealed class EmptyCertificateStore : ICertificateStore
    {
        public Task<X509Certificate2?> LoadAsync(string host, CancellationToken ct) => Task.FromResult<X509Certificate2?>(null);
        public Task SaveAsync(string host, X509Certificate2 certificate, CancellationToken ct) => Task.CompletedTask;
    }

    public void Dispose() => _files.Dispose();
}
