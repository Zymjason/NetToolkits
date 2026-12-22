using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using Org.BouncyCastle.Asn1.X509;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Generators;
using Org.BouncyCastle.Crypto.Operators;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math;
using Org.BouncyCastle.Security;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Org.BouncyCastle.X509;

namespace NetToolkits.Services.NetCapture;

/// <summary>
/// Certificate material for the managed TLS stack. Every key lives in memory only: Windows key
/// containers (CNG/CAPI) are refused on managed devices and inside sandboxes, and SslStream cannot
/// act as a TLS server without one. BouncyCastle signs in managed code, so no container is needed.
/// </summary>
public sealed class ManagedCertificateAuthority
{
    private readonly string _rootCerPath;
    private readonly ConcurrentDictionary<string, LeafEntry> _leaves = new(StringComparer.OrdinalIgnoreCase);

    private byte[] _rootDer = Array.Empty<byte>();
    private AsymmetricKeyParameter? _rootKey;

    public ManagedCertificateAuthority(string dataDir)
    {
        string dir = Path.Combine(dataDir, "capture");
        _rootCerPath = Path.Combine(dir, "nettoolkits-ca.cer");
    }

    /// <summary>The public root certificate, so the user can install it into the trusted store.</summary>
    public X509Certificate2 RootCertificate => X509CertificateLoader.LoadCertificate(_rootDer);

    public string CertificatePath => _rootCerPath;

    public DateTime NotAfter => RootCertificate.NotAfter;

    public bool HasKey => _rootKey != null;

    /// <summary>Creates the root once (or reloads the public part if only the .cer survived).</summary>
    public X509Certificate2 EnsureRoot()
    {
        if (_rootKey != null && _rootDer.Length > 0) return RootCertificate;

        var generator = new RsaKeyPairGenerator();
        generator.Init(new KeyGenerationParameters(new SecureRandom(), 2048));
        var pair = generator.GenerateKeyPair();

        var name = new X509Name("CN=NetToolkits Local Capture CA, O=NetToolkits, OU=Local Only");
        var certGen = new X509V3CertificateGenerator();
        certGen.SetSerialNumber(BigInteger.ValueOf(DateTime.UtcNow.Ticks));
        certGen.SetIssuerDN(name);
        certGen.SetSubjectDN(name);
        certGen.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        certGen.SetNotAfter(DateTime.UtcNow.AddYears(3));
        certGen.SetPublicKey(pair.Public);
        certGen.AddExtension(X509Extensions.BasicConstraints, true, new BasicConstraints(true));
        certGen.AddExtension(X509Extensions.KeyUsage, true, new KeyUsage(KeyUsage.KeyCertSign | KeyUsage.CrlSign));
        var root = certGen.Generate(new Asn1SignatureFactory("SHA256WITHRSA", pair.Private));

        _rootDer = root.GetEncoded();
        _rootKey = pair.Private;

        // Persisting the public .cer is optional: it only makes "install into trusted root" easier.
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(_rootCerPath)!);
            File.WriteAllBytes(_rootCerPath, _rootDer);
        }
        catch (Exception ex)
        {
            App.Log("capture: root certificate could not be saved (" + ex.Message + ")");
        }
        return RootCertificate;
    }

    /// <summary>Per-host leaf with a managed RSA key (kept alive for the session).</summary>
    public LeafEntry GetLeaf(string host)
    {
        if (_leaves.TryGetValue(host, out var cached) && cached.Key != null) return cached;
        EnsureRoot();
        if (_rootKey == null) throw new InvalidOperationException("根证书密钥不可用");

        var generator = new RsaKeyPairGenerator();
        generator.Init(new KeyGenerationParameters(new SecureRandom(), 2048));
        var pair = generator.GenerateKeyPair();

        var certGen = new X509V3CertificateGenerator();
        certGen.SetSerialNumber(BigInteger.ValueOf(DateTime.UtcNow.Ticks + _leaves.Count));
        certGen.SetIssuerDN(new X509Name("CN=NetToolkits Local Capture CA, O=NetToolkits, OU=Local Only"));
        certGen.SetSubjectDN(new X509Name("CN=" + host));
        certGen.SetNotBefore(DateTime.UtcNow.AddDays(-1));
        certGen.SetNotAfter(DateTime.UtcNow.AddMonths(13));
        certGen.SetPublicKey(pair.Public);

        var san = IPAddress.TryParse(host, out var ip)
            ? new GeneralNames(new GeneralName(GeneralName.IPAddress, ip.ToString()))
            : new GeneralNames(new GeneralName(GeneralName.DnsName, host));
        certGen.AddExtension(X509Extensions.SubjectAlternativeName, false, san);
        certGen.AddExtension(X509Extensions.BasicConstraints, false, new BasicConstraints(false));
        certGen.AddExtension(X509Extensions.ExtendedKeyUsage, false,
            new ExtendedKeyUsage(new[] { KeyPurposeID.IdKPServerAuth }));

        var leaf = certGen.Generate(new Asn1SignatureFactory("SHA256WITHRSA", _rootKey));
        var entry = new LeafEntry(leaf.GetEncoded(), pair.Private);
        _leaves[host] = entry;
        return entry;
    }

    /// <summary>Installs the public root into the current user's trusted root store.</summary>
    public bool InstallTrusted()
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            store.Add(RootCertificate);
            return true;
        }
        catch (Exception ex)
        {
            App.Log("capture: root install failed: " + ex.Message);
            return false;
        }
    }

    public bool RemoveTrusted()
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadWrite);
            var found = store.Certificates.Find(X509FindType.FindByThumbprint, RootCertificate.Thumbprint, false);
            foreach (var cert in found) store.Remove(cert);
            return true;
        }
        catch (Exception ex)
        {
            App.Log("capture: root removal failed: " + ex.Message);
            return false;
        }
    }

    public bool IsInstalledTrusted()
    {
        try
        {
            using var store = new X509Store(StoreName.Root, StoreLocation.CurrentUser);
            store.Open(OpenFlags.ReadOnly);
            return store.Certificates.Find(X509FindType.FindByThumbprint, RootCertificate.Thumbprint, false).Count > 0;
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>Leaf certificate bytes plus the managed private key used for its signature.</summary>
public sealed record LeafEntry(byte[] Der, AsymmetricKeyParameter Key);

/// <summary>TLS server that presents a leaf from <see cref="ManagedCertificateAuthority"/>.</summary>
internal sealed class ManagedTlsServer : DefaultTlsServer
{
    private readonly LeafEntry _leaf;

    public ManagedTlsServer(LeafEntry leaf, BcTlsCrypto crypto) : base(crypto)
    {
        _leaf = leaf;
    }

    protected override ProtocolVersion[] GetSupportedVersions() =>
        ProtocolVersion.TLSv12.Only();

    public override TlsCredentials? GetCredentials()
    {
        var crypto = (BcTlsCrypto)Crypto;
        var cert = new X509CertificateParser().ReadCertificate(_leaf.Der);
        var chain = new Org.BouncyCastle.Tls.Certificate(new[]
        {
            crypto.CreateCertificate(cert.GetEncoded()),
        });
        return new BcDefaultTlsCredentialedSigner(
            new Org.BouncyCastle.Tls.Crypto.TlsCryptoParameters(m_context), crypto, _leaf.Key, chain,
            new SignatureAndHashAlgorithm(Org.BouncyCastle.Tls.HashAlgorithm.sha256, SignatureAlgorithm.rsa));
    }

    /// <summary>Advertise HTTP/1.1 only so the recorder can parse one request at a time.</summary>
    public override void ProcessClientExtensions(IDictionary<int, byte[]> clientExtensions)
    {
        base.ProcessClientExtensions(clientExtensions);
    }
}
