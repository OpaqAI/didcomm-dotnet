using DataProofsDotnet.Jose.Encryption;
using NetCrypto;

namespace DidComm.Secrets;

/// <summary>
/// Optional capability an <see cref="ISecretsResolver"/> MAY also implement to perform DIDComm's two
/// private-key operations — JWS signing and ECDH key agreement — WITHOUT ever exposing private key
/// material (FR-SEC-06). This is the seam that lets keys held in a non-extractable boundary — HSM,
/// cloud KMS, OS keychain, MPC, or a <c>NetCrypto.ICapableKeyStore</c> — sign and decrypt DIDComm v2
/// envelopes while the private scalar never leaves custody.
/// </summary>
/// <remarks>
/// <para>
/// When the resolver registered as the <see cref="ISecretsResolver"/> singleton also implements this
/// interface, the facade routes the signature step (signed envelopes, the inner JWS of
/// sign-then-encrypt, and the <c>from_prior</c> JWT) and the ECDH step (authcrypt send,
/// authcrypt / anoncrypt receive) through these <em>operation handles</em> instead of decoding a
/// private <see cref="Jwk"/>. Both methods return <c>null</c> when the <c>kid</c> is not held
/// opaquely, so the facade falls back to the extractable <see cref="ISecretsResolver.FindAsync"/>
/// path for that key. A single wallet may therefore mix opaque (keystore-held) and extractable
/// (in-memory) keys.
/// </para>
/// <para>
/// Selection — which recipient / sender / signer kids the agent holds — still flows through
/// <see cref="ISecretsResolver.FindPresentAsync"/>; a keystore-backed resolver answers it from its
/// alias list, so it need not expose private material to be a sufficient sole resolver. The handles
/// here cover only the secret operation itself; everything downstream (Concat-KDF, A256KW key wrap,
/// AEAD, header assembly, signature normalization) is public-data math the JOSE layer already owns.
/// </para>
/// <para>
/// <strong>Timing note for implementers.</strong> On receive, the JWE decrypt itself is constant-work
/// regardless of which (or whether) recipient key is held: the library always runs the full key
/// agreement, substituting a decoy when nothing is held. However, the library must first <em>resolve</em>
/// the held key (one <see cref="ResolveKeyAgreementAsync"/> call → a backing-store round-trip) only on
/// the held path, before that constant-work step. If your backing store's latency depends on whether a
/// key exists (e.g. a network HSM/KMS), that prologue is a residual held-vs-unheld timing signal this
/// layer cannot mask. Mitigate it where the threat applies — front the receive endpoint with
/// authentication / a rate-limiter, and/or rely on the transport receive-rejection floor (a constant-time
/// reject pad, issue #35). Implementations whose lookup latency is content-independent are unaffected.
/// The public key an <see cref="IEcdhKeyWithPublicKey"/> handle states is read only after a message
/// has decrypted, so it adds nothing to that prologue.
/// </para>
/// </remarks>
/// <example>
/// Implemented by the mock KMS in <c>samples/08-Extensibility</c> — keys that sign/derive without ever surfacing private material.
/// </example>
public interface IOpaqueKeyResolver
{
    /// <summary>
    /// Return an opaque JWS signer for <paramref name="kid"/> (signs inside the secure boundary), or
    /// <c>null</c> when the key is not held opaquely. The returned <see cref="ISigner"/> MAY emit a
    /// raw EdDSA / compact-or-DER ECDSA signature; the JWS layer normalizes it to the JOSE wire form.
    /// A resolver that holds the key but cannot sign a JWS with it (an X25519 key, say) may throw
    /// <see cref="NotSupportedException"/> instead; the facade's pack methods pass it through.
    /// </summary>
    /// <param name="kid">Key identifier — typically a DID URL with a fragment.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<ISigner?> ResolveSignerAsync(string kid, CancellationToken ct = default);

    /// <summary>
    /// Return an opaque ECDH key-agreement handle for <paramref name="kid"/>, or <c>null</c> when the
    /// key is not held opaquely. The handle is self-describing (it carries its own
    /// <c>crv</c> — <c>X25519</c> / <c>P-256</c> / <c>P-384</c> / <c>P-521</c>) and derives the raw
    /// shared secret <c>Z</c> inside the secure boundary; the JWE layer performs all subsequent
    /// (public-data) KDF / key-wrap / AEAD. Implementations SHOULD resolve held-ness and the curve in a
    /// single backing lookup (the facade does not pre-fetch either), so the held receive path stays as
    /// cheap as possible. For a held key that cannot do key agreement (an Ed25519 key, say), return a
    /// handle that names the key's own curve rather than <c>null</c>: <c>null</c> sends the facade to
    /// <see cref="ISecretsResolver.FindAsync"/> for the same kid, a second lookup that only a held kid
    /// costs, while a handle on a curve no envelope agrees on makes the JOSE layer run its decoy, so
    /// the message fails exactly as for a key that is not held.
    /// <para>
    /// Let the handle also implement <see cref="IEcdhKeyWithPublicKey"/>, so it states the public key
    /// it derives with. After a message decrypts, the facade checks that key against the recipient's
    /// DID document before it reports <c>RecipientKeyBinding</c>. With a stating handle it checks
    /// the key that actually decrypted, and makes no further lookup. With a handle that does not state
    /// its key, the facade asks <see cref="ISecretsResolver.FindAsync"/> for the kid again after
    /// decryption. That costs one more lookup, and if the key under that kid changed in between, the
    /// check compares the new key rather than the one that decrypted (FR-CONSIST-10).
    /// </para>
    /// </summary>
    /// <param name="kid">Key identifier — typically a DID URL with a fragment.</param>
    /// <param name="ct">Cancellation token.</param>
    Task<IEcdhKey?> ResolveKeyAgreementAsync(string kid, CancellationToken ct = default);
}
