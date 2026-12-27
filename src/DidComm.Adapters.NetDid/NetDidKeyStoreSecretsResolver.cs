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
/// a <c>kidToAlias</c> mapping to the constructor. A store may also limit the alias length:
/// <see cref="CapableInMemoryKeyStore"/> refuses an alias over 512 UTF-8 bytes when a key is generated
/// or imported, while a DIDComm kid may be up to 4,096 characters. If your kids can be that long, pass
/// a stable, short mapping, such as a hex SHA-256 of the kid, and store each key under its mapped
/// alias. The mapping must give the same alias for a kid every time, or a held key reads as unheld.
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
///   <item><term>P-521</term><description>none / <c>ecdh-p521</c></description></item>
///   <item><term>secp256k1</term><description><c>es256k</c> / none</description></item>
/// </list>
/// <para>
/// P-256 and P-384 sign in DER, the encoding NetCrypto's earlier key-store signer returned; the JOSE
/// layer converts it to the fixed-width form a JWS carries. A P-521 key cannot sign a DIDComm message:
/// the JOSE layer has no ES512. A store that does not support the algorithm for a key fails the
/// operation with its own <see cref="KeyStoreException"/>.
/// </para>
/// <para>
/// <strong>A held key that cannot do the operation.</strong> <see cref="ResolveSignerAsync"/> throws
/// <see cref="NotSupportedException"/> for a held key with no signing algorithm (X25519, P-521, BLS),
/// so a signed pack says what is wrong. <see cref="ResolveKeyAgreementAsync"/> returns, for a held key
/// with no key-agreement algorithm (Ed25519, secp256k1, BLS), a handle that names the key's own curve
/// and never derives. No envelope agrees keys on that curve, so the JOSE layer runs its decoy and the
/// message fails as for a key that is not held, after the same single store lookup. Returning
/// <c>null</c> there would send the facade to <see cref="FindAsync"/> for the same kid: a second
/// lookup that only a held kid costs, which a sender could time.
/// </para>
/// <para>
/// <strong>Failures on send.</strong> The facade's pack methods pass the store's exceptions through
/// unchanged, so the store's <see cref="KeyStoreException.Error"/> and
/// <see cref="KeyStoreException.RetryAfter"/> stay readable. Two to expect: a key replaced after its
/// handle was resolved (<see cref="KeyNotFoundException"/>, above), and a message whose JWS signing
/// input is longer than the store advertises for the key's Sign capability
/// (<see cref="ArgumentException"/> with <see cref="ArgumentException.ParamName"/> <c>data</c>).
/// <see cref="CapableInMemoryKeyStore"/> advertises 1,048,576 bytes, which a signed message reaches at
/// a payload of about 786 KB.
/// </para>
/// <para>
/// <strong>On receive.</strong> Opening a message costs one <see cref="ICapableKeyStore.ListKeysAsync"/>
/// (which of its recipient kids are held; it returns the metadata of every key in the store, so its
/// cost grows with the store's size), then one
/// <see cref="ICapableKeyStore.GetInfoAsync(string, CancellationToken)"/> for each distinct held kid
/// the message names, in the message's order, until one of those lookups succeeds. When the first
/// succeeds, that is a single <c>GetInfoAsync</c>. All of them come before the key agreement, and none
/// after the message opens. The handle also carries the public key that lookup
/// read (<see cref="IEcdhKeyWithPublicKey"/>), so after the message opens the facade checks that key
/// against the recipient's DID document without asking the store again: the check compares the key
/// that decrypted, even if another key has replaced it under the alias by then. A fault of the store
/// while it looks up a held key, including its own timeout reported as
/// <see cref="TaskCanceledException"/>, counts as a key not held: the next distinct held kid is
/// looked up, so a message another held key opens still opens, and a kid the message names twice is
/// looked up once. When no held key is left, or the store fails while it agrees keys,
/// <c>UnpackAsync</c> ends as it does for a receiver without the key: a message no key opens gives
/// the same <c>CryptoException</c> that any message which cannot be decrypted gives, with the
/// store's exception as its inner exception, and a malformed message gives the parser's own error
/// for it. Only the caller's own cancellation surfaces as <see cref="OperationCanceledException"/>.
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
    /// <remarks>
    /// One <see cref="ICapableKeyStore.ListKeysAsync"/> per call, which returns the metadata of every
    /// key in the store. The cost of a call therefore grows with the number of keys the store holds,
    /// not with the number of kids asked about.
    /// </remarks>
    public async Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(kids);
        var keys = await _keyStore.ListKeysAsync(ct).ConfigureAwait(false);
        var aliases = new HashSet<string>(keys.Count, StringComparer.Ordinal);
        foreach (var key in keys)
            aliases.Add(key.Alias);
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
        if (SigningAlgorithm(info.KeyType) is not { } algorithm)
        {
            // Held, but not a key the JOSE layer can sign a JWS with. Saying so beats null, which would
            // send the facade to FindAsync and report the public-only JWK as missing its 'd'.
            throw new NotSupportedException(
                $"A {info.KeyType} key has no DIDComm JWS algorithm, so it cannot sign a DIDComm message.");
        }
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
        if (KeyAgreement(info.KeyType) is var (crv, algorithm))
            return new KeyStoreEcdhKey(_keyStore, alias, info, kid, algorithm, crv);
        // Held, but its type cannot agree keys. A handle on its own curve keeps this to the one lookup
        // above: the JOSE layer runs its decoy for it, as for a key that is not held.
        return new NoKeyAgreementKey(CurveName(info.KeyType));
    }

    /// <summary>The store algorithm this adapter signs with for <paramref name="keyType"/>, or <c>null</c> when the JOSE layer has no JWS algorithm for it.</summary>
    private static KeyStoreAlgorithmId? SigningAlgorithm(KeyType keyType) => keyType switch
    {
        KeyType.Ed25519 => KeyStoreAlgorithms.Ed25519,
        KeyType.P256 => KeyStoreAlgorithms.Es256Der,
        KeyType.P384 => KeyStoreAlgorithms.Es384Der,
        KeyType.Secp256k1 => KeyStoreAlgorithms.Es256K,
        _ => null,
    };

    /// <summary>The curve name a non-agreeing handle reports for <paramref name="keyType"/>: its JWK name where it has one.</summary>
    private static string CurveName(KeyType keyType) => keyType switch
    {
        KeyType.Ed25519 => JoseAlgorithms.CrvEd25519,
        KeyType.Secp256k1 => JoseAlgorithms.CrvSecp256k1,
        KeyType.Bls12381G1 => "BLS12381G1",
        KeyType.Bls12381G2 => "BLS12381G2",
        _ => keyType.ToString(),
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
