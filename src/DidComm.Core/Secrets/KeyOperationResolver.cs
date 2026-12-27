using DataProofsDotnet.Jose;
using DataProofsDotnet.Jose.Encryption;
using DataProofsDotnet.Jose.Signing;
using DidComm.Jose.Signing;
using JoseCryptoProvider = DataProofsDotnet.Jose.JoseCryptoProvider;

namespace DidComm.Secrets;

/// <summary>
/// Turns a kid into a DataProofsDotnet.Jose <em>operation handle</em> — a <see cref="JwsSigner"/> for
/// signing or an <see cref="IEcdhKey"/> for ECDH key agreement — preferring the opaque
/// (non-extractable) path when the registered <see cref="ISecretsResolver"/> also implements
/// <see cref="IOpaqueKeyResolver"/>, and otherwise building the handle from an extractable private
/// <see cref="Jwk"/>. It is the one place the facade / envelope layer resolves "something that can
/// sign or derive" for a kid (FR-SEC-06): on the opaque side no private scalar is ever materialized
/// here; on the extractable side the behavior reproduces the pre-1.1.0 path byte-for-byte.
/// </summary>
internal sealed class KeyOperationResolver
{
    private readonly ISecretsResolver _secrets;
    private readonly IOpaqueKeyResolver? _opaque;
    private readonly JoseCryptoProvider _crypto;

    public KeyOperationResolver(ISecretsResolver secrets, IOpaqueKeyResolver? opaque, JoseCryptoProvider crypto)
    {
        ArgumentNullException.ThrowIfNull(secrets);
        ArgumentNullException.ThrowIfNull(crypto);
        _secrets = secrets;
        _opaque = opaque;
        _crypto = crypto;
    }

    /// <summary>Whether an opaque key resolver is wired in (selects the constant-work receive path).</summary>
    public bool HasOpaqueResolver => _opaque is not null;

    /// <summary>Which of <paramref name="kids"/> the agent holds a usable private key for. Held-ness is
    /// answered by the resolver (a keystore answers from its alias list), so opaque keys count without
    /// exposing material.</summary>
    public Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
        => _secrets.FindPresentAsync(kids, ct);

    /// <summary>
    /// The <em>public</em> identity of a locally-held key: the resolver's JWK for
    /// <paramref name="kid"/> with any private member dropped, or <c>null</c> when the key is not
    /// held or the resolver exposes no usable public coordinates.
    /// </summary>
    /// <remarks>
    /// The fallback for proving that a key resolved from a DID document is the key this agent actually
    /// decrypted with (#56). It is used only for a custom opaque handle that does not implement
    /// <see cref="IEcdhKeyWithPublicKey"/>. The shipped key-store adapter's handles state their key,
    /// and an extractable handle built here (<see cref="ExtractableEcdhKey"/>) carries the public half
    /// of the JWK it was built from, or says it has none; neither is looked up again. This lookup reads
    /// the key the kid names now, which can differ from the one that decrypted if the key changed in
    /// between. A resolver that returns nothing here yields no recipient provenance, which is the
    /// honest outcome.
    /// </remarks>
    public async Task<Jwk?> TryGetPublicIdentityAsync(string kid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(kid);
        var jwk = await _secrets.FindAsync(kid, ct).ConfigureAwait(false);
        return jwk is null ? null : PublicPartOf(jwk);
    }

    /// <summary>
    /// Build a JWS signer for <paramref name="kid"/> — opaque if the resolver holds it that way, else
    /// from the extractable private JWK — or <c>null</c> when no signing key is held.
    /// </summary>
    public async Task<JwsSigner?> ResolveSignerAsync(string kid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(kid);

        if (_opaque is not null)
        {
            var signer = await _opaque.ResolveSignerAsync(kid, ct).ConfigureAwait(false);
            if (signer is not null)
                return new JwsSigner(signer, kid);
        }

        var jwk = await _secrets.FindAsync(kid, ct).ConfigureAwait(false);
        return jwk is null ? null : JwsSignerFactory.FromPrivateJwk(jwk);
    }

    /// <summary>
    /// Build an ECDH key-agreement handle for <paramref name="kid"/> — opaque if held that way, else a
    /// <see cref="RawEcdhKey"/> over the extractable private scalar — or <c>null</c> when no
    /// key-agreement key is held. The curve is discovered from the resolver's JWK for the kid (a
    /// keystore surfaces a public JWK that still carries <c>crv</c>).
    /// </summary>
    public async Task<IEcdhKey?> ResolveKeyAgreementAsync(string kid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(kid);

        // Opaque first — the handle is self-describing (carries its own crv), so the held opaque path
        // needs no extra crv pre-fetch (one backing lookup, not two). Only when the kid is NOT held
        // opaquely do we consult the extractable resolver and build a RawEcdhKey from the private scalar.
        if (_opaque is not null)
        {
            var handle = await _opaque.ResolveKeyAgreementAsync(kid, ct).ConfigureAwait(false);
            if (handle is not null)
                return handle;
        }

        var jwk = await _secrets.FindAsync(kid, ct).ConfigureAwait(false);
        if (jwk is null || string.IsNullOrEmpty(jwk.D) || string.IsNullOrEmpty(jwk.Crv))
            return null;

        var priv = Base64Url.Decode(jwk.D);
        try
        {
            // RawEcdhKey copies the scalar internally, so the decoded buffer can be wiped immediately.
            var raw = new RawEcdhKey(jwk.Crv, priv, _crypto);
            // The JWK just read is the only evidence of which key this handle derives with, so the
            // handle carries its public half for the recipient provenance check. A JWK without its
            // public members carries none, and then there is no binding: asking the resolver again
            // after decryption would read whatever key the kid names by then, which need not be this one.
            return new ExtractableEcdhKey(raw, PublicPartOf(jwk));
        }
        finally
        {
            CryptographicOperations.ZeroMemory(priv);
        }
    }

    /// <summary>
    /// The public members of <paramref name="jwk"/> (never <c>d</c>), or <c>null</c> when it lacks
    /// <c>kty</c>, <c>crv</c> or <c>x</c>.
    /// </summary>
    private static Jwk? PublicPartOf(Jwk jwk)
    {
        if (string.IsNullOrEmpty(jwk.Kty) || string.IsNullOrEmpty(jwk.Crv) || string.IsNullOrEmpty(jwk.X))
            return null;

        return new Jwk
        {
            Kty = jwk.Kty,
            Crv = jwk.Crv,
            X = jwk.X,
            Y = jwk.Y,
            Kid = jwk.Kid,
            Alg = jwk.Alg,
            Use = jwk.Use,
        };
    }

    /// <summary>
    /// The ECDH handle for an extractable key, with the public half of the private JWK it was built
    /// from. The recipient provenance check reads <see cref="PublicKey"/> and never looks the kid up
    /// again, so the binding can only describe the key that derives.
    /// </summary>
    internal sealed class ExtractableEcdhKey : IEcdhKey
    {
        private readonly RawEcdhKey _inner;

        public ExtractableEcdhKey(RawEcdhKey inner, Jwk? publicKey)
        {
            _inner = inner;
            PublicKey = publicKey;
        }

        public string Crv => _inner.Crv;

        /// <summary>
        /// The public members of the private JWK this handle was built from, or <c>null</c> when that
        /// JWK lacked <c>kty</c>, <c>crv</c> or <c>x</c>: then nothing proves which key derives, and
        /// the message carries no recipient binding.
        /// </summary>
        public Jwk? PublicKey { get; }

        public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
            => _inner.DeriveAsync(peerPublicKey, ct);
    }
}
