using DidComm.Secrets;
using NetCrypto;
using DpJwkConversion = DataProofsDotnet.Jose.JwkConversion;
using IEcdhKey = DataProofsDotnet.Jose.Encryption.IEcdhKey;
using Jwk = DataProofsDotnet.Jose.Jwk;
using JoseAlgorithms = DataProofsDotnet.Jose.JoseAlgorithms;

namespace DidComm.Adapters.NetDid;

/// <summary>
/// Lets an application whose keys live in a NetCrypto key store (<see cref="ICapableKeyStore"/>) use
/// the DIDComm facade without copying those keys anywhere. It is both the facade's secrets resolver
/// and its opaque-key resolver: the facade learns which keys are held and their public halves from
/// it, and signs and does key agreement through handles that run inside the store, so a private key
/// never leaves it (HSM, cloud KMS, OS keychain, MPC).
/// </summary>
/// <remarks>
/// <para>
/// <strong>How it works.</strong> A key store never hands out private-key bytes. So
/// <see cref="FindAsync"/> returns only the <em>public</em> JWK (no <c>d</c>), which is enough for
/// the facade to select keys and learn their curves. Signing goes through
/// <see cref="ICapableKeyStore.CreateSignerAsync"/>, an <see cref="ISigner"/> that signs inside the
/// store, and key agreement through an <see cref="IEcdhKey"/> over
/// <see cref="ICapableKeyStore.DeriveSharedSecretAsync"/>. The facade prefers these handles whenever
/// the registered resolver implements <see cref="IOpaqueKeyResolver"/>, so this adapter is enough on
/// its own for an agent whose keys are all in the store: it can sign, anoncrypt and authcrypt on send
/// and unpack on receive with no private key leaving the store (FR-SEC-04, FR-SEC-06).
/// </para>
/// <para>
/// <strong>kid → alias.</strong> By default a DID-URL <c>kid</c> is used as the store alias
/// unchanged, so a store that keys by DID URL needs nothing more. A store that keys differently passes
/// a <c>kidToAlias</c> mapping to the constructor.
/// </para>
/// <para>
/// <strong>Each handle is tied to one key.</strong> Every resolution reads the alias's current key
/// once (<see cref="ICapableKeyStore.GetInfoAsync(string, CancellationToken)"/>) and binds the signer
/// or key-agreement handle to that key's instance id. If the key is deleted and a new one created
/// under the same alias after the handle was resolved, the handle fails with
/// <see cref="KeyNotFoundException"/> instead of using the new key.
/// </para>
/// <para>
/// <strong>Algorithms.</strong> A store operation names its algorithm. This adapter picks it from the
/// key's type:
/// </para>
/// <list type="table">
///   <listheader><term>Key type</term><description>Signing / key agreement</description></listheader>
///   <item><term>Ed25519</term><description><c>ed25519</c> / none</description></item>
///   <item><term>X25519</term><description>none / <c>ecdh-x25519</c></description></item>
///   <item><term>P-256</term><description><c>es256-der</c> / <c>ecdh-p256</c></description></item>
///   <item><term>P-384</term><description><c>es384-der</c> / <c>ecdh-p384</c></description></item>
///   <item><term>P-521</term><description><c>es512-der</c> / <c>ecdh-p521</c></description></item>
///   <item><term>secp256k1</term><description><c>es256k</c> / none</description></item>
/// </list>
/// <para>
/// The NIST curves sign in DER, the encoding NetCrypto's earlier key-store signer returned; the JOSE
/// layer converts it to the fixed-width form a JWS carries. For a key whose type has no algorithm in
/// a column, the matching resolve method returns <c>null</c>: the key is not held for that operation.
/// A store that does not support the algorithm for a key fails the operation with its own
/// <see cref="KeyStoreException"/>.
/// </para>
/// <para>
/// <strong>Failures on send.</strong> The facade's pack methods pass the store's exceptions through
/// unchanged, so the store's <see cref="KeyStoreException.Error"/> and
/// <see cref="KeyStoreException.RetryAfter"/> stay readable. Two to expect: a key replaced after its
/// handle was resolved (<see cref="KeyNotFoundException"/>, above), and a message whose JWS signing
/// input is longer than the store advertises for the key's Sign capability
/// (<see cref="ArgumentException"/> with <see cref="ArgumentException.ParamName"/> <c>data</c>).
/// <see cref="CapableInMemoryKeyStore"/> advertises 1,048,576 bytes, which a signed message reaches at
/// a payload of about 786 KB. On receive, a <see cref="KeyStoreException"/> or
/// <see cref="KeyNotFoundException"/> from the store surfaces from <c>UnpackAsync</c> as the same
/// <c>CryptoException</c> that a message which cannot be decrypted gives, with the store's exception
/// as its inner exception.
/// </para>
/// </remarks>
/// <example>
/// The key-store bridge is wired in <c>samples/08-Extensibility</c> and <c>samples/02-Cookbook</c> (section Y).
/// </example>
public sealed class NetDidKeyStoreSecretsResolver : ISecretsResolver, IOpaqueKeyResolver
{
    private readonly ICapableKeyStore _keyStore;
    private readonly Func<string, string> _kidToAlias;

    /// <summary>Initialise the adapter.</summary>
    /// <param name="keyStore">The NetCrypto key store that holds the keys.</param>
    /// <param name="kidToAlias">Optional map from a DID-URL <c>kid</c> to its store alias. Defaults to identity (the kid IS the alias).</param>
    public NetDidKeyStoreSecretsResolver(ICapableKeyStore keyStore, Func<string, string>? kidToAlias = null)
    {
        ArgumentNullException.ThrowIfNull(keyStore);
        _keyStore = keyStore;
        _kidToAlias = kidToAlias ?? (static kid => kid);
    }

    /// <inheritdoc />
    public async Task<Jwk?> FindAsync(string kid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(kid);
        var info = await _keyStore.GetInfoAsync(_kidToAlias(kid), ct).ConfigureAwait(false);
        if (info is null) return null;
        return DpJwkConversion.ToPublicJwk(info.KeyType, info.PublicKey, kid);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(kids);
        var keys = await _keyStore.ListKeysAsync(ct).ConfigureAwait(false);
        var aliases = new HashSet<string>(keys.Select(static key => key.Alias), StringComparer.Ordinal);
        return kids.Where(kid => aliases.Contains(_kidToAlias(kid))).ToArray();
    }

    /// <inheritdoc />
    public async Task<ISigner?> ResolveSignerAsync(string kid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(kid);
        var alias = _kidToAlias(kid);
        // One lookup gives held-ness, the key type and the instance id. An unheld kid returns null, so
        // the facade falls through to any extractable resolver instead of failing.
        var info = await _keyStore.GetInfoAsync(alias, ct).ConfigureAwait(false);
        if (info is null) return null;
        if (SigningAlgorithm(info.KeyType) is not { } algorithm) return null;
        // Bound to the instance just read: a key that replaces it under the alias is never used.
        return await _keyStore.CreateSignerAsync(alias, info.InstanceId, algorithm, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public async Task<IEcdhKey?> ResolveKeyAgreementAsync(string kid, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrEmpty(kid);
        var alias = _kidToAlias(kid);
        // A held key costs exactly one store round trip on this path: the lookup gives held-ness, the
        // curve, the algorithm and the instance id together. A second lookup would make a held kid
        // slower than an unheld one, which a sender can time.
        var info = await _keyStore.GetInfoAsync(alias, ct).ConfigureAwait(false);
        if (info is null) return null;
        if (KeyAgreement(info.KeyType) is not var (crv, algorithm)) return null;
        return new KeyStoreEcdhKey(_keyStore, alias, info.InstanceId, algorithm, crv);
    }

    /// <summary>The store algorithm this adapter signs with for <paramref name="keyType"/>, or <c>null</c> when DIDComm has no signing algorithm for it.</summary>
    private static KeyStoreAlgorithmId? SigningAlgorithm(KeyType keyType) => keyType switch
    {
        KeyType.Ed25519 => KeyStoreAlgorithms.Ed25519,
        KeyType.P256 => KeyStoreAlgorithms.Es256Der,
        KeyType.P384 => KeyStoreAlgorithms.Es384Der,
        KeyType.P521 => KeyStoreAlgorithms.Es512Der,
        KeyType.Secp256k1 => KeyStoreAlgorithms.Es256K,
        _ => null,
    };

    /// <summary>The JWK curve and store algorithm for key agreement with <paramref name="keyType"/>, or <c>null</c> when DIDComm has no key agreement for it.</summary>
    private static (string Crv, KeyStoreAlgorithmId Algorithm)? KeyAgreement(KeyType keyType) => keyType switch
    {
        KeyType.X25519 => (JoseAlgorithms.CrvX25519, KeyStoreAlgorithms.EcdhX25519),
        KeyType.P256 => (JoseAlgorithms.CrvP256, KeyStoreAlgorithms.EcdhP256),
        KeyType.P384 => (JoseAlgorithms.CrvP384, KeyStoreAlgorithms.EcdhP384),
        KeyType.P521 => (JoseAlgorithms.CrvP521, KeyStoreAlgorithms.EcdhP521),
        _ => null,
    };
}
