using NetCrypto;

namespace DidComm.TestSupport;

/// <summary>
/// A NetCrypto key store for tests that forwards every call to a real store, counts the calls a
/// key-store adapter makes, and lets a test change what one operation does: throw, replace the key
/// first, or alter the signature the store hands back. It saves each test from writing a whole store.
/// </summary>
/// <remarks>
/// By default <see cref="CreateSignerAsync"/> returns the real store's signer, exactly as production
/// would. Set <see cref="SignThroughThisStore"/> to get a NetCrypto <see cref="KeyInstanceSigner"/> over
/// this wrapper instead, so that signing passes through <see cref="SignAsync"/> and its hooks.
/// </remarks>
public sealed class DelegatingKeyStore : ICapableKeyStore
{
    private readonly ICapableKeyStore _inner;
    private int _getInfoCalls;
    private int _listKeysCalls;
    private int _createSignerCalls;
    private int _signCalls;
    private int _deriveCalls;

    /// <summary>Wrap <paramref name="inner"/>.</summary>
    public DelegatingKeyStore(ICapableKeyStore inner)
    {
        ArgumentNullException.ThrowIfNull(inner);
        _inner = inner;
    }

    /// <summary>A wrapper over a fresh in-memory store with NetCrypto's default generator and provider.</summary>
    public static DelegatingKeyStore OverNewInMemoryStore()
        => new(new CapableInMemoryKeyStore(new DefaultKeyGenerator(), new DefaultCryptoProvider()));

    /// <summary>Calls to either <c>GetInfoAsync</c> overload.</summary>
    public int GetInfoCalls => Volatile.Read(ref _getInfoCalls);

    /// <summary>Calls to <see cref="ListKeysAsync"/>.</summary>
    public int ListKeysCalls => Volatile.Read(ref _listKeysCalls);

    /// <summary>Calls to <see cref="CreateSignerAsync"/>.</summary>
    public int CreateSignerCalls => Volatile.Read(ref _createSignerCalls);

    /// <summary>Calls to <see cref="SignAsync"/> (only signers created with <see cref="SignThroughThisStore"/> reach it).</summary>
    public int SignCalls => Volatile.Read(ref _signCalls);

    /// <summary>Calls to <see cref="DeriveSharedSecretAsync"/>.</summary>
    public int DeriveCalls => Volatile.Read(ref _deriveCalls);

    /// <summary>When set, <see cref="CreateSignerAsync"/> returns a signer that signs through this wrapper.</summary>
    public bool SignThroughThisStore { get; set; }

    /// <summary>Runs before a key agreement is forwarded; may throw, or replace the key.</summary>
    public Func<KeyAgreementRequest, CancellationToken, Task>? BeforeDerive { get; set; }

    /// <summary>
    /// Runs after the real store has derived the shared secret and before it is handed back; may
    /// replace the key, so that the key under the alias is different by the time the message decrypts.
    /// </summary>
    public Func<KeyAgreementRequest, CancellationToken, Task>? AfterDerive { get; set; }

    /// <summary>
    /// When set, <see cref="DeriveSharedSecretAsync"/> throws it before returning a task, as a store
    /// whose method is not <c>async</c> does. <see cref="BeforeDerive"/> faults the returned task instead.
    /// </summary>
    public Exception? DeriveThrowsSynchronously { get; set; }

    /// <summary>Runs before <c>GetInfoAsync(alias)</c> is forwarded, with the alias; may throw, or replace the key.</summary>
    public Func<string, CancellationToken, Task>? BeforeGetInfo { get; set; }

    /// <summary>Runs before a signature is forwarded; may throw, or replace the key.</summary>
    public Func<KeySignRequest, CancellationToken, Task>? BeforeSign { get; set; }

    /// <summary>Runs after <see cref="CreateSignerAsync"/> has created the signer and before it is returned; may replace the key.</summary>
    public Func<string, CancellationToken, Task>? AfterCreateSigner { get; set; }

    /// <summary>Changes the signature bytes the real store returned before they are handed back.</summary>
    public Func<byte[], byte[]>? AlterSignature { get; set; }

    /// <summary>Generate a key under <paramref name="alias"/> in the real store and return its info.</summary>
    public async Task<StoredKeyInfo> GenerateAsync(string alias, KeyType keyType)
        => (await _inner.GenerateAsync(new KeyGenerateRequest(NewOperationId(), alias, keyType)).ConfigureAwait(false)).Info;

    /// <summary>Import <paramref name="pair"/> under <paramref name="alias"/> in the real store and return its info.</summary>
    public async Task<StoredKeyInfo> ImportAsync(string alias, KeyPair pair)
    {
        using var material = TransferableKeyMaterial.FromKeyPair(pair);
        return (await _inner.ImportAsync(new KeyImportRequest(NewOperationId(), alias, material)).ConfigureAwait(false)).Info;
    }

    /// <summary>
    /// Delete the key <paramref name="alias"/> holds and create a new one of the same type under the
    /// same alias, as a key rotation does. Returns the new key's info. The calls go straight to the
    /// real store and are not counted.
    /// </summary>
    public async Task<StoredKeyInfo> ReplaceKeyAsync(string alias)
    {
        var current = await _inner.GetInfoAsync(alias).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No key under '{alias}' to replace.");
        var deleted = await _inner.DeleteAsync(new KeyDeleteRequest(NewOperationId(), alias, current.InstanceId)).ConfigureAwait(false);
        if (!deleted.Deleted)
            throw new InvalidOperationException($"The key under '{alias}' was not deleted.");
        var created = await _inner.GenerateAsync(new KeyGenerateRequest(NewOperationId(), alias, current.KeyType)).ConfigureAwait(false);
        return created.Info;
    }

    /// <summary>Delete the key <paramref name="alias"/> holds, straight from the real store (not counted).</summary>
    public async Task DeleteKeyAsync(string alias)
    {
        var current = await _inner.GetInfoAsync(alias).ConfigureAwait(false)
            ?? throw new InvalidOperationException($"No key under '{alias}' to delete.");
        var deleted = await _inner.DeleteAsync(new KeyDeleteRequest(NewOperationId(), alias, current.InstanceId)).ConfigureAwait(false);
        if (!deleted.Deleted)
            throw new InvalidOperationException($"The key under '{alias}' was not deleted.");
    }

    private static KeyOperationId NewOperationId() => new(Guid.NewGuid().ToString("N"));

    /// <inheritdoc />
    public KeyStoreNamespaceId NamespaceId => _inner.NamespaceId;

    /// <inheritdoc />
    public Task<KeyStoreCapabilitySet> GetCapabilitiesAsync(CancellationToken ct = default) => _inner.GetCapabilitiesAsync(ct);

    /// <inheritdoc />
    public Task<KeyMutationResult> GenerateAsync(KeyGenerateRequest request, CancellationToken ct = default) => _inner.GenerateAsync(request, ct);

    /// <inheritdoc />
    public Task<KeyMutationResult> ImportAsync(KeyImportRequest request, CancellationToken ct = default) => _inner.ImportAsync(request, ct);

    /// <inheritdoc />
    public Task<KeyDeleteResult> DeleteAsync(KeyDeleteRequest request, CancellationToken ct = default) => _inner.DeleteAsync(request, ct);

    /// <inheritdoc />
    public Task<KeyMutationOutcome?> GetMutationOutcomeAsync(KeyMutationKind kind, KeyOperationId operationId, CancellationToken ct = default)
        => _inner.GetMutationOutcomeAsync(kind, operationId, ct);

    /// <inheritdoc />
    public async Task<StoredKeyInfo?> GetInfoAsync(string alias, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _getInfoCalls);
        if (BeforeGetInfo is { } before)
            await before(alias, ct).ConfigureAwait(false);
        return await _inner.GetInfoAsync(alias, ct).ConfigureAwait(false);
    }

    /// <inheritdoc />
    public Task<StoredKeyInfo?> GetInfoAsync(string alias, KeyInstanceId instanceId, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _getInfoCalls);
        return _inner.GetInfoAsync(alias, instanceId, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<StoredKeyInfo>> ListKeysAsync(CancellationToken ct = default)
    {
        Interlocked.Increment(ref _listKeysCalls);
        return _inner.ListKeysAsync(ct);
    }

    /// <inheritdoc />
    public async Task<byte[]> SignAsync(KeySignRequest request, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _signCalls);
        if (BeforeSign is { } before)
            await before(request, ct).ConfigureAwait(false);
        var signature = await _inner.SignAsync(request, ct).ConfigureAwait(false);
        return AlterSignature is { } alter ? alter(signature) : signature;
    }

    /// <inheritdoc />
    public Task<RecoverableSignature> SignDigestAsync(KeySignDigestRequest request, CancellationToken ct = default) => _inner.SignDigestAsync(request, ct);

    /// <inheritdoc />
    public async Task<ISigner> CreateSignerAsync(string alias, KeyInstanceId instanceId, KeyStoreAlgorithmId algorithm, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _createSignerCalls);
        if (!SignThroughThisStore)
        {
            var signer = await _inner.CreateSignerAsync(alias, instanceId, algorithm, ct).ConfigureAwait(false);
            if (AfterCreateSigner is { } after)
                await after(alias, ct).ConfigureAwait(false);
            return signer;
        }

        var info = await _inner.GetInfoAsync(alias, instanceId, ct).ConfigureAwait(false)
            ?? throw new KeyNotFoundException($"No key '{alias}' with that instance id.");
        var capabilities = await _inner.GetCapabilitiesAsync(ct).ConfigureAwait(false);
        var capability = capabilities.Find(info.KeyType, KeyStoreOperation.Sign, algorithm)
            ?? throw new KeyStoreException(KeyStoreError.Unsupported, $"The store cannot sign with '{algorithm.Value}' for {info.KeyType}.");
        return new KeyInstanceSigner(this, info, capability);
    }

    /// <inheritdoc />
    public Task<byte[]> SignBbsAsync(KeyBbsSignRequest request, CancellationToken ct = default) => _inner.SignBbsAsync(request, ct);

    /// <inheritdoc />
    public Task<byte[]> DeriveSharedSecretAsync(KeyAgreementRequest request, CancellationToken ct = default)
    {
        Interlocked.Increment(ref _deriveCalls);
        if (DeriveThrowsSynchronously is { } fault)
            throw fault;
        return DeriveAfterHookAsync(request, ct);
    }

    private async Task<byte[]> DeriveAfterHookAsync(KeyAgreementRequest request, CancellationToken ct)
    {
        if (BeforeDerive is { } before)
            await before(request, ct).ConfigureAwait(false);
        var secret = await _inner.DeriveSharedSecretAsync(request, ct).ConfigureAwait(false);
        if (AfterDerive is { } after)
            await after(request, ct).ConfigureAwait(false);
        return secret;
    }
}
