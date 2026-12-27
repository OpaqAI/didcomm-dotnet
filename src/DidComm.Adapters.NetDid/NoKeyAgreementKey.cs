using DataProofsDotnet.Jose.Encryption;
using NetCrypto;

namespace DidComm.Adapters.NetDid;

/// <summary>
/// The key-agreement handle for a key the store holds but whose type cannot do key agreement
/// (Ed25519, secp256k1, BLS12-381). It names the key's own curve, which is never an envelope's
/// key-agreement curve, so the JOSE parser runs its decoy instead of this handle and the message
/// fails exactly as for a key that is not held: same exception, same work, and no further store
/// lookup. <see cref="DeriveAsync"/> is never reached that way; if it is, it refuses with the
/// store's own <see cref="KeyStoreException"/>.
/// </summary>
internal sealed class NoKeyAgreementKey : IEcdhKey
{
    /// <summary>A handle for a held key on <paramref name="crv"/>.</summary>
    /// <param name="crv">The key's own curve name (for example <c>Ed25519</c>).</param>
    public NoKeyAgreementKey(string crv)
    {
        ArgumentException.ThrowIfNullOrEmpty(crv);
        Crv = crv;
    }

    /// <inheritdoc />
    public string Crv { get; }

    /// <inheritdoc />
    public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
        => ValueTask.FromException<byte[]>(
            new KeyStoreException(KeyStoreError.Unsupported, $"A key on curve '{Crv}' cannot do key agreement."));
}
