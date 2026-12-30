using System.Security.Cryptography;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Math.EC.Rfc8032;
using Org.BouncyCastle.Tls;
using Org.BouncyCastle.Tls.Crypto;
using Org.BouncyCastle.Tls.Crypto.Impl.BC;
using Org.BouncyCastle.X509;

namespace Sunder.Companions;

// The key belongs to one Host or one device profile. Storage is platform specific.
internal sealed class CompanionKey
{
    private readonly Ed25519PrivateKeyParameters _secret;

    internal CompanionKey(ReadOnlySpan<byte> seed)
    {
        if (seed.Length != 32) throw new ArgumentException("Invalid companion key length.", nameof(seed));
        _secret = new Ed25519PrivateKeyParameters(seed);
        Fingerprint = FingerprintOf(_secret.GeneratePublicKey());
    }

    internal string Fingerprint { get; }

    internal static string FingerprintOf(Ed25519PublicKeyParameters key)
        => Convert.ToHexStringLower(SHA256.HashData(key.GetEncoded()));

    internal TlsCredentialedSigner Signer(TlsContext context)
    {
        var crypto = (BcTlsCrypto)context.Crypto;
        var info = SubjectPublicKeyInfoFactory.CreateSubjectPublicKeyInfo(_secret.GeneratePublicKey());
        var certificate = new Certificate(CertificateType.RawPublicKey, [],
            [new CertificateEntry(new BcTlsRawKeyCertificate(crypto, info), null)]);
        return new BcDefaultTlsCredentialedSigner(new TlsCryptoParameters(context), crypto, _secret,
            certificate, SignatureAndHashAlgorithm.ed25519);
    }
}

// The relay terminates outer HTTPS. Only these peers terminate the inner TLS
// connection. No PKI lookup, session tickets, PSKs, early data or TLS fallback.
internal static class CompanionTls
{
    private static readonly ProtocolName Protocol = ProtocolName.AsUtf8Encoding("sunder-companion/1");

    // A certificate callback runs BEFORE proof of possession. Only expose the
    // verified identity once CertificateVerify and Finished have both succeeded.
    internal sealed class Handshake
    {
        private string? _identity;

        internal string Identity => _identity ?? throw new InvalidOperationException("Incomplete companion handshake.");

        internal void Complete(TlsContext context, string? peer)
        {
            var security = context.SecurityParameters;
            if (peer is null || !Protocol.Equals(security.ApplicationProtocol)
                || !ProtocolVersion.TLSv13.Equals(context.ServerVersion) || security.IsResumedSession
                || security.ClientCertificateType != CertificateType.RawPublicKey
                || security.ServerCertificateType != CertificateType.RawPublicKey)
                throw new TlsFatalAlert(AlertDescription.handshake_failure);
            _identity = peer;
        }
    }

    private static string Identify(Certificate certificate)
    {
        if (certificate.CertificateType != CertificateType.RawPublicKey || certificate.Length != 1
            || certificate.GetCertificateAt(0) is not BcTlsRawKeyCertificate raw)
            throw new TlsFatalAlert(AlertDescription.bad_certificate);
        var publicKey = raw.GetPubKeyEd25519();
        if (!Ed25519.ValidatePublicKeyFull(publicKey.GetEncoded(), 0))
            throw new TlsFatalAlert(AlertDescription.bad_certificate);
        return CompanionKey.FingerprintOf(publicKey);
    }

    internal sealed class Host(CompanionKey key, Handshake handshake) : DefaultTlsServer(new BcTlsCrypto())
    {
        private string? _device;

        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv13];
        protected override IList<ProtocolName> GetProtocolNames() => [Protocol];
        protected override short[] GetAllowedClientCertificateTypes() => [CertificateType.RawPublicKey];
        protected override bool AllowCertificateStatus() => false;
        protected override bool AllowMultiCertStatus() => false;
        public override int GetMaxHandshakeMessageSize() => 16384;
        public override int GetMaxCertificateChainLength() => 1;
        public override TlsCredentials GetCredentials() => key.Signer(m_context);
        public override CertificateRequest GetCertificateRequest()
            => new(Array.Empty<byte>(), [SignatureAndHashAlgorithm.ed25519], null, null);

        // An unknown key may request pairing. Authorization is a separate step.
        public override void NotifyClientCertificate(Certificate clientCertificate)
            => _device = Identify(clientCertificate);

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            handshake.Complete(m_context, _device);
        }
    }

    internal sealed class Device(CompanionKey key, Func<string, bool> isPinned, Handshake handshake)
        : DefaultTlsClient(new BcTlsCrypto()), TlsAuthentication
    {
        private string? _host;
        private bool _credentialsRequested;

        protected override ProtocolVersion[] GetSupportedVersions() => [ProtocolVersion.TLSv13];
        protected override IList<ProtocolName> GetProtocolNames() => [Protocol];
        protected override short[] GetAllowedClientCertificateTypes() => [CertificateType.RawPublicKey];
        protected override short[] GetAllowedServerCertificateTypes() => [CertificateType.RawPublicKey];
        protected override IList<SignatureAndHashAlgorithm> GetSupportedSignatureAlgorithms()
            => [SignatureAndHashAlgorithm.ed25519];
        protected override CertificateStatusRequest? GetCertificateStatusRequest() => null;
        protected override IList<CertificateStatusRequestItemV2>? GetMultiCertStatusRequest() => null;
        public override int GetMaxHandshakeMessageSize() => 16384;
        public override int GetMaxCertificateChainLength() => 1;
        public override TlsAuthentication GetAuthentication() => this;

        public void NotifyServerCertificate(TlsServerCertificate serverCertificate)
        {
            var actual = Identify(serverCertificate.Certificate);
            if (!isPinned(actual))
                throw new TlsFatalAlert(AlertDescription.bad_certificate);
            _host = actual;
        }

        public TlsCredentials GetClientCredentials(CertificateRequest certificateRequest)
        {
            if (_host is null || m_context.SecurityParameters.ClientCertificateType != CertificateType.RawPublicKey
                || !certificateRequest.SupportedSignatureAlgorithms.Contains(SignatureAndHashAlgorithm.ed25519))
                throw new TlsFatalAlert(AlertDescription.handshake_failure);
            _credentialsRequested = true;
            return key.Signer(m_context);
        }

        public override void NotifyHandshakeComplete()
        {
            base.NotifyHandshakeComplete();
            handshake.Complete(m_context, _credentialsRequested ? _host : null);
        }
    }
}
