using DataProofsDotnet.Jose.Encryption;
using DidComm.Secrets;
using NetCrypto;
using DpJwkConversion = DataProofsDotnet.Jose.JwkConversion;
using Jwk = DataProofsDotnet.Jose.Jwk;

namespace DidComm.Adapters.NetDid;

/// <summary>
/// An <see cref="IEcdhKey"/> that performs ECDH key agreement <em>inside</em> a NetCrypto
/// <see cref="ICapableKeyStore"/>, so the private scalar never leaves the store and HSM / KMS /
/// keychain custody holds (FR-SEC-06). <see cref="DeriveAsync"/> delegates to
/// <see cref="ICapableKeyStore.DeriveSharedSecretAsync"/> and returns the raw, unhashed shared secret
/// <c>Z</c> that the JOSE layer feeds into the Concat-KDF (everything after <c>Z</c> is public-data
/// math).
/// </summary>
/// <remarks>
/// The handle names one key instance. If the alias's key is deleted and a new one created under the
/// same alias, <see cref="DeriveAsync"/> fails with <see cref="KeyNotFoundException"/> instead of
/// agreeing with the new key. <see cref="PublicKey"/> is that instance's public key, as the lookup
/// that built the handle read it, so the recipient provenance check compares the key that decrypted.
/// </remarks>
internal sealed class KeyStoreEcdhKey : IEcdhKeyWithPublicKey
{
    private readonly ICapableKeyStore _keyStore;
    private readonly string _alias;
    private readonly KeyInstanceId _instanceId;
    private readonly KeyStoreAlgorithmId _algorithm;
    private readonly KeyType _keyType;
    private readonly byte[] _publicKey;
    private readonly string _kid;

    /// <summary>Wrap the key-agreement key instance <paramref name="key"/> names, held under <paramref name="alias"/>.</summary>
    /// <param name="keyStore">The backing NetCrypto key store.</param>
    /// <param name="alias">The store alias of the local key-agreement key.</param>
    /// <param name="key">The key as the store's lookup reported it: its instance id, type and public key.</param>
    /// <param name="kid">The DID-URL kid the handle was resolved for, carried by <see cref="PublicKey"/>.</param>
    /// <param name="algorithm">The store's ECDH algorithm for the key's curve (for example <c>ecdh-x25519</c>).</param>
    /// <param name="crv">The JWK <c>crv</c> the key agrees on (X25519 / P-256 / P-384 / P-521).</param>
    public KeyStoreEcdhKey(
        ICapableKeyStore keyStore, string alias, StoredKeyInfo key, string kid, KeyStoreAlgorithmId algorithm, string crv)
    {
        ArgumentNullException.ThrowIfNull(keyStore);
        ArgumentException.ThrowIfNullOrEmpty(alias);
        ArgumentNullException.ThrowIfNull(key);
        ArgumentException.ThrowIfNullOrEmpty(kid);
        ArgumentException.ThrowIfNullOrEmpty(crv);
        _keyStore = keyStore;
        _alias = alias;
        _instanceId = key.InstanceId;
        _keyType = key.KeyType;
        _publicKey = key.PublicKey;
        _kid = kid;
        _algorithm = algorithm;
        Crv = crv;
    }

    /// <inheritdoc />
    public string Crv { get; }

    /// <inheritdoc />
    /// <remarks>
    /// Built when it is read, which happens only after a message has been decrypted with this handle,
    /// so the receive path does no extra work for it before the key agreement.
    /// </remarks>
    public Jwk PublicKey => DpJwkConversion.ToPublicJwk(_keyType, _publicKey, _kid);

    /// <inheritdoc />
    public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
        // The peer key is already in the curve's canonical encoding the JOSE layer assembled from the
        // JWE epk / sender pub, the same encoding the store's key agreement expects, so it flows
        // straight through. The store returns the raw Z (no KDF).
        => new(_keyStore.DeriveSharedSecretAsync(
            new KeyAgreementRequest(_alias, _instanceId, _algorithm, peerPublicKey), ct));
}
