using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

namespace TruthGate_Web.Configuration;

/// <summary>
/// The leaf/private key and its issuer certificates travel together from issuance
/// through persistence to the per-host TLS context. Published bundles must remain
/// alive for any connections using their context; do not dispose a cached bundle.
/// </summary>
public sealed class CertificateBundle : IDisposable
{
    private readonly Lazy<SslStreamCertificateContext> _context;
    private readonly Lazy<(DateTimeOffset NotBefore, DateTimeOffset NotAfter)?> _issuerValidity;

    public X509Certificate2 Certificate { get; }
    public IReadOnlyList<X509Certificate2> Issuers { get; }
    public SslStreamCertificateContext Context => _context.Value;
    public bool HasCompleteChain => _issuerValidity.Value.HasValue;
    internal (DateTimeOffset NotBefore, DateTimeOffset NotAfter)? IssuerValidity => _issuerValidity.Value;

    public CertificateBundle(X509Certificate2 certificate, IEnumerable<X509Certificate2>? issuers = null)
    {
        ArgumentNullException.ThrowIfNull(certificate);
        Certificate = certificate;
        Issuers = Array.AsReadOnly((issuers ?? [])
            .Where(issuer => !issuer.RawData.AsSpan().SequenceEqual(certificate.RawData))
            .DistinctBy(issuer => issuer.Thumbprint, StringComparer.OrdinalIgnoreCase)
            .ToArray());
        _context = new Lazy<SslStreamCertificateContext>(() =>
            SslStreamCertificateContext.Create(Certificate, IssuerCollection(), offline: true));
        _issuerValidity = new Lazy<(DateTimeOffset, DateTimeOffset)?>(GetIssuerValidity);
    }

    public static CertificateBundle FromPkcs12(ReadOnlySpan<byte> bytes)
    {
        var certificates = X509CertificateLoader.LoadPkcs12Collection(
            bytes, ReadOnlySpan<char>.Empty,
            X509KeyStorageFlags.EphemeralKeySet | X509KeyStorageFlags.Exportable);
        try
        {
            var leaves = certificates.Cast<X509Certificate2>().Where(certificate => certificate.HasPrivateKey).ToArray();
            if (leaves.Length != 1)
                throw new CryptographicException("A server certificate bundle must contain exactly one private key.");
            return new CertificateBundle(leaves[0], certificates.Cast<X509Certificate2>().Where(certificate => !ReferenceEquals(certificate, leaves[0])));
        }
        catch
        {
            foreach (var certificate in certificates)
                certificate.Dispose();
            throw;
        }
    }

    public byte[] ExportPkcs12()
    {
        if (!Certificate.HasPrivateKey)
            throw new InvalidOperationException("A server certificate bundle must contain its private key.");
        var certificates = new X509Certificate2Collection(Certificate);
        certificates.AddRange(IssuerCollection());
        return certificates.Export(X509ContentType.Pkcs12)
            ?? throw new CryptographicException("The server certificate bundle could not be exported.");
    }

    private X509Certificate2Collection IssuerCollection() => new(Issuers.ToArray());

    private (DateTimeOffset NotBefore, DateTimeOffset NotAfter)? GetIssuerValidity()
    {
        using var chain = new X509Chain();
        chain.ChainPolicy.ExtraStore.AddRange(IssuerCollection());
        chain.ChainPolicy.DisableCertificateDownloads = true;
        chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
        chain.ChainPolicy.VerificationFlags = X509VerificationFlags.AllowUnknownCertificateAuthority |
            X509VerificationFlags.IgnoreNotTimeValid;
        _ = chain.Build(Certificate);
        // ACME chains normally omit their root, and staging/private roots need
        // not exist in this machine's trust store. An unknown root above supplied
        // issuers is acceptable; a non-self-signed leaf without its issuer is not.
        const X509ChainStatusFlags invalid = X509ChainStatusFlags.NotSignatureValid | X509ChainStatusFlags.InvalidBasicConstraints |
            X509ChainStatusFlags.Cyclic;
        if (chain.ChainStatus.Any(status => (status.Status & invalid) != 0) ||
            (chain.ChainElements.Count <= 1 &&
             chain.ChainStatus.Any(status => status.Status.HasFlag(X509ChainStatusFlags.PartialChain))))
            return null;

        // Cache the validity bounds, not the validity decision. Each selection uses
        // the provider's current clock, without rebuilding a chain on each handshake.
        var notBefore = DateTimeOffset.MinValue;
        var notAfter = DateTimeOffset.MaxValue;
        for (var i = 1; i < chain.ChainElements.Count; i++)
        {
            var issuer = chain.ChainElements[i].Certificate;
            if (i == chain.ChainElements.Count - 1 &&
                issuer.SubjectName.RawData.AsSpan().SequenceEqual(issuer.IssuerName.RawData))
                break; // Trust-anchor time policy belongs to the client.
            var issuerStart = new DateTimeOffset(issuer.NotBefore.ToUniversalTime());
            var issuerEnd = new DateTimeOffset(issuer.NotAfter.ToUniversalTime());
            if (issuerStart > notBefore) notBefore = issuerStart;
            if (issuerEnd < notAfter) notAfter = issuerEnd;
        }
        return (notBefore, notAfter);
    }

    public void Dispose()
    {
        Certificate.Dispose();
        foreach (var issuer in Issuers)
            issuer.Dispose();
    }
}
