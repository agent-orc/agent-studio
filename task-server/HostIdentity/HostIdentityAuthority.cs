using System.Formats.Asn1;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using AgentStudio.CliHosting.Security;
using AgentStudio.TaskServer.Contracts;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.AspNetCore.Server.Kestrel.Https;

namespace AgentStudio.TaskServer.HostIdentity;

public sealed class HostIdentityAuthority(string? authorityFile, string dataDirectory, TimeProvider clock, string? publicHostName = null) : IDisposable
{
    private const string SubjectAlternativeNameOid = "2.5.29.17";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";
    // Installation-local grant locator. The URI SAN still has to match the live host binding.
    private const string GrantOid = "2.25.75110501371745896485694181451172556847";
    private static readonly Asn1Tag UriTag = new(TagClass.ContextSpecific, 6);
    private readonly object _rootGate = new();
    private X509Certificate2? _root;
    public string? PublicTrustDomain { get; } = HostCertificateProtocol.PublicTrustDomain(publicHostName);
    public bool Enabled => !string.IsNullOrWhiteSpace(authorityFile);

    public static void ConfigureTransport(IServiceCollection services)
        => services.AddOptions<KestrelServerOptions>().Configure<HostIdentityAuthority>((options, authority) =>
        {
            if (!authority.Enabled) return;
            options.ConfigureHttpsDefaults(https =>
            {
                https.ClientCertificateMode = ClientCertificateMode.AllowCertificate;
                https.ClientCertificateValidation = (certificate, _, _) => authority.Read(certificate) is not null;
            });
        });

    public HostCertificateIssue? Issue(string? csrPem, string trustDomain, string hostId, string grantId)
    {
        if (csrPem is not { Length: > 0 and <= 4096 }) return null;
        CertificateRequest request;
        try
        {
            // Validate the PKCS#10 signature and use only its public key. The server
            // supplies the subject and all extensions, regardless of CSR contents.
            var csr = CertificateRequest.LoadSigningRequestPem(csrPem, HashAlgorithmName.SHA256);
            using var publicKey = csr.PublicKey.GetECDsaPublicKey();
            if (publicKey?.ExportParameters(false).Curve.Oid.Value != ECCurve.NamedCurves.nistP256.Oid.Value)
                return null;
            request = new CertificateRequest(new X500DistinguishedName(new byte[] { 0x30, 0x00 }),
                csr.PublicKey, HashAlgorithmName.SHA256);
        }
        catch (Exception exception) when (exception is CryptographicException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        var subject = HostCertificateProtocol.Subject(trustDomain, hostId);
        var san = new SubjectAlternativeNameBuilder();
        san.AddUri(new Uri(subject));
        request.CertificateExtensions.Add(san.Build(critical: true));
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
        request.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension(new OidCollection { new(ClientAuthOid) }, false));
        var grant = new AsnWriter(AsnEncodingRules.DER);
        grant.WriteCharacterString(UniversalTagNumber.UTF8String, grantId);
        request.CertificateExtensions.Add(new X509Extension(GrantOid, grant.Encode(), false));

        var start = DateTimeOffset.FromUnixTimeSeconds(clock.GetUtcNow().ToUnixTimeSeconds());
        var end = start + HostCertificateProtocol.Lifetime;
        var root = Root(create: true) ?? throw new InvalidOperationException("The host certificate authority is disabled.");
        request.CertificateExtensions.Add(X509AuthorityKeyIdentifierExtension.CreateFromCertificate(root, true, false));
        using var certificate = request.Create(root, start, end, RandomNumberGenerator.GetBytes(16));
        return new(new(certificate.ExportCertificatePem()), subject, end, certificate.SerialNumber);
    }

    public HostCertificateIdentity? Read(X509Certificate2 certificate)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var start = certificate.NotBefore.ToUniversalTime();
        var end = certificate.NotAfter.ToUniversalTime();
        if (!Enabled || now < start || now >= end || end - start > HostCertificateProtocol.Lifetime)
            return null;
        try
        {
            if (certificate.Extensions[SubjectAlternativeNameOid] is not { } san
                || certificate.Extensions[GrantOid] is not { } grant
                || Root(create: false) is not { } root) return null;
            var names = new AsnReader(san.RawData, AsnEncodingRules.DER);
            var uri = names.ReadSequence();
            names.ThrowIfNotEmpty();
            var subject = uri.ReadCharacterString(UniversalTagNumber.IA5String, UriTag);
            uri.ThrowIfNotEmpty();
            var binding = new AsnReader(grant.RawData, AsnEncodingRules.DER);
            var grantId = binding.ReadCharacterString(UniversalTagNumber.UTF8String);
            binding.ThrowIfNotEmpty();

            using var chain = new X509Chain();
            chain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            chain.ChainPolicy.CustomTrustStore.Add(root);
            chain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            chain.ChainPolicy.DisableCertificateDownloads = true;
            chain.ChainPolicy.VerificationTime = now;
            chain.ChainPolicy.ApplicationPolicy.Add(new Oid(ClientAuthOid));
            return chain.Build(certificate) && chain.ChainElements.Count == 2
                ? new(subject, grantId, certificate.NotAfter.ToUniversalTime()) : null;
        }
        catch (Exception exception) when (exception is CryptographicException or AsnContentException
                                             or IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private X509Certificate2? Root(bool create)
    {
        lock (_rootGate)
        {
            if (_root is not null || !Enabled) return _root;
            if (!Path.IsPathFullyQualified(authorityFile!))
                throw new IOException("HostCertificates:AuthorityFile must be an absolute path outside application data.");
            var path = Path.GetFullPath(authorityFile!);
            var root = Path.GetFullPath(dataDirectory);
            if (!string.Equals(path, ProtectedLocalFile.CanonicalPath(path), StringComparison.Ordinal)
                || ProtectedLocalFile.IsInside(path, root)
                || ProtectedLocalFile.IsInside(path, ProtectedLocalFile.CanonicalPath(root)))
                throw new IOException("HostCertificates:AuthorityFile must be canonical and outside application data.");
            if (!File.Exists(path))
            {
                if (!create) return null;
                CreateRoot(path);
            }
            ProtectedLocalFile.RejectForeignAccess(path);
            return _root = X509Certificate2.CreateFromPemFile(path);
        }
    }

    private void CreateRoot(string path)
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=Studio host identity authority", key, HashAlgorithmName.SHA256);
        request.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, true, 0, true));
        request.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.KeyCertSign, true));
        request.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(request.PublicKey, false));
        var now = clock.GetUtcNow();
        using var root = request.CreateSelfSigned(now.AddDays(-1), now.AddYears(10));
        try
        {
            ProtectedLocalFile.WriteAtomically(path, root.ExportCertificatePem() + "\n" + key.ExportPkcs8PrivateKeyPem(),
                overwrite: false);
        }
        catch (IOException) when (File.Exists(path))
        {
            // A concurrent process created the authority. The caller loads the winning file.
        }
    }

    public void Dispose()
    {
        lock (_rootGate) _root?.Dispose();
    }
}

public sealed record HostCertificateIdentity(string Subject, string GrantId, DateTime ExpiresAt)
{
    public bool Matches(string trustDomain, string hostId)
        => string.Equals(Subject, HostCertificateProtocol.Subject(trustDomain, hostId), StringComparison.Ordinal);
}

public sealed record HostCertificateIssue(HostSvidResponse Response, string Subject, DateTimeOffset ExpiresAt, string Serial);
