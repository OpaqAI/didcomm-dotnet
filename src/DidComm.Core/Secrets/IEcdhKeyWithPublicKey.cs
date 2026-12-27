using DataProofsDotnet.Jose.Encryption;

namespace DidComm.Secrets;

/// <summary>
/// A key-agreement handle that also says which public key it derives with. When a message has been
/// decrypted, the library checks that the key our own DID document lists for the recipient kid is the
/// key that actually decrypted it, and only then reports a recipient key binding. A handle that
/// implements this interface answers that check itself, from the key it was built for, so the binding
/// always names the key that did the decryption, even if a different key has taken its place in the
/// store by then.
/// </summary>
/// <remarks>
/// <para>
/// Implement it on the handle your <see cref="IOpaqueKeyResolver.ResolveKeyAgreementAsync"/> returns
/// when you know the handle's public key at the point you build it (a key store's lookup usually
/// returns it alongside the key's type). The shipped key-store adapter in
/// <c>DidComm.Adapters.NetDid</c> implements it. Keys your <see cref="ISecretsResolver"/> returns as
/// private JWKs need nothing: the library's own handle for them answers from the JWK it was built
/// from, and a JWK without its public half (no <c>x</c>) gets no recipient key binding.
/// </para>
/// <para>
/// A handle that does not implement it keeps the earlier behavior: after decryption the library asks
/// the <see cref="ISecretsResolver"/> again for the kid's public key (one more lookup) and compares
/// that. If the resolver's key for that kid changed in between, the binding can then describe the new
/// key rather than the one that decrypted.
/// </para>
/// <para>
/// The answer is used only on a message that has already been decrypted with this handle, so it adds
/// no work, and no difference between a held and an unheld key, before decryption (FR-SEC-06,
/// FR-CONSIST-10).
/// </para>
/// </remarks>
/// <example>
/// Implemented by the mock KMS's ECDH handle in <c>samples/08-Extensibility</c>.
/// </example>
public interface IEcdhKeyWithPublicKey : IEcdhKey
{
    /// <summary>
    /// The public half of the key this handle derives with, as a public JWK: <c>kty</c>, <c>crv</c>,
    /// <c>x</c> (and <c>y</c> for an EC key), never <c>d</c>. It must describe the same key
    /// <see cref="IEcdhKey.DeriveAsync"/> uses; a handle that cannot say which key that is should not
    /// implement this interface. If reading it throws, the message still opens, with no recipient key
    /// binding, and the library does not ask the resolver instead.
    /// </summary>
    Jwk PublicKey { get; }
}
