using DidComm.Adapters.NetDid;
using DidComm.Protocols.Rotation;
using DidComm.TestSupport;
using DataProofsDotnet.Jose.Encryption;
using AwesomeAssertions;
using NetCrypto;
using Xunit;
using JoseCryptoProvider = DataProofsDotnet.Jose.JoseCryptoProvider;
using JwkConversion = DataProofsDotnet.Jose.JwkConversion;
using JwsSigner = DataProofsDotnet.Jose.Signing.JwsSigner;

namespace DidComm.Tests.Secrets;

public sealed class NetDidKeyStoreSecretsResolverTests
{
    private static CapableInMemoryKeyStore NewStore(IKeyGenerator? keyGen = null)
        => new(keyGen ?? new DefaultKeyGenerator(), new DefaultCryptoProvider());

    private static KeyOperationId NewOperationId() => new(Guid.NewGuid().ToString("N"));

    private static Task GenerateAsync(ICapableKeyStore store, string alias, KeyType keyType)
        => store.GenerateAsync(new KeyGenerateRequest(NewOperationId(), alias, keyType));

    private static async Task ImportAsync(ICapableKeyStore store, string alias, KeyPair pair)
    {
        using var material = TransferableKeyMaterial.FromKeyPair(pair);
        await store.ImportAsync(new KeyImportRequest(NewOperationId(), alias, material));
    }

    [Fact]
    public async Task FindAsync_ReturnsPublicJwkForAlias()
    {
        var store = NewStore();
        await GenerateAsync(store, "alice-key-1", KeyType.Ed25519);
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var jwk = await resolver.FindAsync("alice-key-1");

        jwk.Should().NotBeNull();
        jwk!.Kid.Should().Be("alice-key-1");
        jwk.Kty.Should().Be("OKP");
        jwk.Crv.Should().Be("Ed25519");
        jwk.X.Should().NotBeNullOrEmpty();
        jwk.D.Should().BeNull("a key store never exposes private bytes");
    }

    [Fact]
    public async Task FindAsync_ReturnsNullForUnknownAlias()
    {
        var store = NewStore();
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var jwk = await resolver.FindAsync("nope");

        jwk.Should().BeNull();
    }

    [Fact]
    public async Task FindPresentAsync_ReturnsHeldSubset()
    {
        var store = NewStore();
        await GenerateAsync(store, "a", KeyType.Ed25519);
        await GenerateAsync(store, "b", KeyType.X25519);
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var present = await resolver.FindPresentAsync(new[] { "a", "b", "c" });

        present.Should().BeEquivalentTo(new[] { "a", "b" });
    }

    [Fact]
    public async Task ResolveSignerAsync_ReturnsNullForUnknownKid()
    {
        var store = NewStore();
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        (await resolver.ResolveSignerAsync("nope")).Should().BeNull();
        (await resolver.ResolveKeyAgreementAsync("nope")).Should().BeNull();
    }

    [Fact]
    public async Task ResolveKeyAgreementAsync_derives_the_same_Z_as_the_in_process_path()
    {
        // KAT-style equivalence (FR-SEC-06): the opaque keystore ECDH and the extractable RawEcdhKey
        // over the SAME private key must produce a byte-identical shared secret — so an envelope packed
        // for either path decrypts on the other. (We hold an in-process copy of the scalar ONLY to build
        // the comparison baseline; the keystore handle never exposes it.)
        var keyGen = new DefaultKeyGenerator();
        var crypto = new DefaultCryptoProvider();
        var local = keyGen.Generate(KeyType.X25519);
        var peer = keyGen.Generate(KeyType.X25519);

        var store = new CapableInMemoryKeyStore(keyGen, crypto);
        await ImportAsync(store, "did:example:alice#x", local);
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var opaque = await resolver.ResolveKeyAgreementAsync("did:example:alice#x");
        opaque.Should().NotBeNull();
        opaque!.Crv.Should().Be("X25519");

        var inProcess = new RawEcdhKey("X25519", local.PrivateKey, new JoseCryptoProvider());

        var zOpaque = await opaque.DeriveAsync(peer.PublicKey);
        var zInProcess = await inProcess.DeriveAsync(peer.PublicKey);

        zOpaque.Should().Equal(zInProcess);
    }

    [Fact]
    public async Task FromPrior_opaque_eddsa_signer_matches_the_extractable_jwt()
    {
        // EdDSA is deterministic, so signing the same claims with the same Ed25519 key opaquely
        // (keystore ISigner) and extractably (private JWK) MUST yield byte-identical from_prior JWTs —
        // proving the opaque signing overload is a drop-in, and that the rotation JWT can be minted
        // without the prior DID's signing scalar leaving custody (FR-SEC-06 / issue #45 table).
        var keyGen = new DefaultKeyGenerator();
        var pair = keyGen.Generate(KeyType.Ed25519);
        const string kid = "did:example:alice#auth";
        var claims = new FromPriorClaims(Sub: "did:example:alice", Iss: "did:example:alice-prior", Iat: 1_700_000_000);

        var privJwk = JwkConversion.ToPrivateJwk(pair, kid);
        var extractableJwt = await FromPriorBuilder.BuildAsync(claims, privJwk);

        var store = NewStore(keyGen);
        await ImportAsync(store, kid, pair);
        var resolver = new NetDidKeyStoreSecretsResolver(store);
        var signer = await resolver.ResolveSignerAsync(kid);
        signer.Should().NotBeNull();

        var opaqueJwt = await FromPriorBuilder.BuildAsync(claims, new JwsSigner(signer!, kid));

        opaqueJwt.Should().Be(extractableJwt);
    }

    // ── What each key type is held for ────────────────────────────────────────────────────────────

    [Theory]
    [InlineData(KeyType.X25519)]
    [InlineData(KeyType.P521)]
    [InlineData(KeyType.Bls12381G1)]
    [InlineData(KeyType.Bls12381G2)]
    public async Task ResolveSignerAsync_refuses_a_held_key_that_cannot_sign_a_DIDComm_message(KeyType keyType)
    {
        // X25519 only agrees keys, a BLS key signs only BBS, and the JOSE layer has no ES512 for P-521.
        // The key is held, so "not held" (null) would be wrong: the facade would look the kid up again
        // and report its public JWK as a key missing its 'd'. The message names the type, not the kid.
        const string Kid = "did:example:alice#key-1";
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        await store.GenerateAsync(Kid, keyType);
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var resolve = () => resolver.ResolveSignerAsync(Kid);

        var refused = (await resolve.Should().ThrowExactlyAsync<NotSupportedException>()).Which;
        refused.Message.Should().Contain(keyType.ToString()).And.NotContain(Kid);
        (store.GetInfoCalls, store.CreateSignerCalls).Should().Be((1, 0));
    }

    [Theory]
    [InlineData(KeyType.Ed25519, "Ed25519")]
    [InlineData(KeyType.Secp256k1, "secp256k1")]
    [InlineData(KeyType.Bls12381G1, "BLS12381G1")]
    [InlineData(KeyType.Bls12381G2, "BLS12381G2")]
    public async Task ResolveKeyAgreementAsync_gives_a_held_key_that_cannot_agree_keys_a_handle_on_its_own_curve_that_never_derives(
        KeyType keyType, string crv)
    {
        // No envelope agrees keys on these curves, so the JOSE parser runs its decoy for this handle
        // and never calls it. Returning null instead would make the facade look the kid up a second
        // time, which only a held kid costs.
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        await store.GenerateAsync("sign", keyType);
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var handle = await resolver.ResolveKeyAgreementAsync("sign");

        handle.Should().NotBeNull();
        handle!.Crv.Should().Be(crv);
        var derive = async () => await handle.DeriveAsync(new byte[32]);
        (await derive.Should().ThrowExactlyAsync<KeyStoreException>()).Which.Error.Should().Be(KeyStoreError.Unsupported);
        (store.GetInfoCalls, store.DeriveCalls).Should().Be((1, 0));
    }

    // ── Signing and key agreement, one case per curve ────────────────────────────────────────────

    [Theory]
    [InlineData(KeyType.Ed25519)]
    [InlineData(KeyType.P256)]
    [InlineData(KeyType.P384)]
    [InlineData(KeyType.Secp256k1)]
    public async Task The_store_signer_signs_with_the_held_key_for_each_signing_curve(KeyType keyType)
    {
        // NetCrypto's four-argument Verify reads a NIST-curve signature as DER, so this also pins that
        // the P-256 / P-384 signers return DER, the encoding NetCrypto 1.x's store signer
        // returned (the JOSE layer converts it to the JWS form).
        var store = NewStore();
        await GenerateAsync(store, "k", keyType);
        var info = (await store.GetInfoAsync("k"))!;
        var resolver = new NetDidKeyStoreSecretsResolver(store);
        var data = "signed by a key that never leaves the store"u8.ToArray();

        var signer = await resolver.ResolveSignerAsync("k");
        var signature = await signer!.SignAsync(data);

        signer.PublicKey.ToArray().Should().Equal(info.PublicKey);
        new DefaultCryptoProvider().Verify(keyType, info.PublicKey, data, signature).Should().BeTrue();
    }

    [Theory]
    [InlineData(KeyType.P256, 32)]
    [InlineData(KeyType.P384, 48)]
    public async Task A_NIST_curve_store_signature_is_DER_not_fixed_width(KeyType keyType, int coordinateBytes)
    {
        var store = NewStore();
        await GenerateAsync(store, "k", keyType);
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var signer = await resolver.ResolveSignerAsync("k");
        var signature = await signer!.SignAsync("x"u8.ToArray());

        // A DER ECDSA signature is a SEQUENCE (0x30) of two INTEGERs (0x02), never exactly the
        // 2 × coordinate width a fixed-width signature always has.
        signature.Length.Should().NotBe(2 * coordinateBytes);
        signature[0].Should().Be(0x30);
        var lengthBytes = signature[1] == 0x81 ? 2 : 1;
        signature[1 + lengthBytes].Should().Be(0x02);
    }

    [Theory]
    [InlineData(KeyType.X25519)]
    [InlineData(KeyType.P256)]
    [InlineData(KeyType.P384)]
    [InlineData(KeyType.P521)]
    public async Task Store_key_agreement_gives_the_same_secret_as_in_process_ECDH_for_each_curve(KeyType keyType)
    {
        var keyGen = new DefaultKeyGenerator();
        using var local = keyGen.Generate(keyType);
        using var peer = keyGen.Generate(keyType);
        var store = NewStore(keyGen);
        await ImportAsync(store, "agree", local);
        var resolver = new NetDidKeyStoreSecretsResolver(store);
        var crv = JwkConversion.ToPublicJwk(keyType, local.PublicKey, "agree").Crv!;

        var opaque = await resolver.ResolveKeyAgreementAsync("agree");
        var inProcess = new RawEcdhKey(crv, local.PrivateKey, new JoseCryptoProvider());

        opaque.Should().NotBeNull();
        opaque!.Crv.Should().Be(crv);
        (await opaque.DeriveAsync(peer.PublicKey)).Should().Equal(await inProcess.DeriveAsync(peer.PublicKey));
    }

    // ── A handle is tied to the key it was resolved for ──────────────────────────────────────────

    [Fact]
    public async Task A_signer_resolved_before_its_key_was_replaced_refuses_instead_of_signing_with_the_new_key()
    {
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        await store.GenerateAsync("k", KeyType.Ed25519);
        var resolver = new NetDidKeyStoreSecretsResolver(store);
        var signer = await resolver.ResolveSignerAsync("k");
        await store.ReplaceKeyAsync("k");

        var act = async () => await signer!.SignAsync("x"u8.ToArray());

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task A_key_agreement_handle_resolved_before_its_key_was_replaced_refuses_instead_of_using_the_new_key()
    {
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        await store.GenerateAsync("k", KeyType.X25519);
        using var peer = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var resolver = new NetDidKeyStoreSecretsResolver(store);
        var handle = await resolver.ResolveKeyAgreementAsync("k");
        await store.ReplaceKeyAsync("k");

        var act = async () => await handle!.DeriveAsync(peer.PublicKey);

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    // ── Store round trips ────────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task Resolving_a_held_key_agreement_key_asks_the_store_once()
    {
        // A second lookup would make a held kid slower to resolve than an unheld one, which a sender
        // can time (lesson L-026). The unheld case makes the same single call.
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        await store.GenerateAsync("held", KeyType.X25519);
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var handle = await resolver.ResolveKeyAgreementAsync("held");
        var heldCalls = (store.GetInfoCalls, store.ListKeysCalls, store.CreateSignerCalls, store.DeriveCalls);
        var none = await resolver.ResolveKeyAgreementAsync("not-held");

        handle.Should().NotBeNull();
        none.Should().BeNull();
        heldCalls.Should().Be((1, 0, 0, 0));
        store.GetInfoCalls.Should().Be(2);
    }

    [Fact]
    public async Task Resolving_a_held_signing_key_asks_the_store_for_its_info_once_and_one_signer()
    {
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        await store.GenerateAsync("held", KeyType.Ed25519);
        var resolver = new NetDidKeyStoreSecretsResolver(store);

        var signer = await resolver.ResolveSignerAsync("held");

        signer.Should().NotBeNull();
        (store.GetInfoCalls, store.ListKeysCalls, store.CreateSignerCalls).Should().Be((1, 0, 1));
    }
}
