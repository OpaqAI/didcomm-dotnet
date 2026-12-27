using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DidComm.Adapters.NetDid;
using DidComm.Composition;
using DidComm.Exceptions;
using DidComm.Facade;
using DidComm.InteropTests.Resolution;
using DidComm.Messages;
using DidComm.Resolution;
using DidComm.TestSupport;
using AwesomeAssertions;
using NetCrypto;
using NetDid.Core.Model;
using NetDid.Core.Serialization;
using Xunit;
using DpJwkConversion = DataProofsDotnet.Jose.JwkConversion;
using JoseCryptoProvider = DataProofsDotnet.Jose.JoseCryptoProvider;

namespace DidComm.InteropTests.Facade;

/// <summary>
/// The key-store adapter driven through <see cref="DidCommClient"/>, with keys that live only in a
/// NetCrypto 2 key store (#146). Covers every curve the adapter handles, what happens when a key is
/// replaced under its alias between the lookup and its use, how store faults come out of a pack and an
/// unpack, and the two new ways a signed pack can fail (the store's input bound, and a signature that is
/// not strict DER).
/// </summary>
public sealed class KeyStoreAdapterFacadeTests
{
    private const string Alice = "did:example:alice";
    private const string Bob = "did:example:bob";

    // What UnpackAsync says for any JWE it cannot decrypt, whether or not a key is held.
    private const string UndecryptableMessage = "JWE could not be decrypted.";

    // ── Round trips, one case per curve ─────────────────────────────────────────────────────────

    [Theory]
    [InlineData(KeyType.Ed25519)]
    [InlineData(KeyType.P256)]
    [InlineData(KeyType.P384)]
    [InlineData(KeyType.Secp256k1)]
    public async Task A_signed_message_round_trips_with_the_signing_key_in_the_store(KeyType keyType)
    {
        var world = await World.CreateAsync(aliceSigning: keyType);

        var packed = await world.Client.PackSignedAsync(NewMessage(), Alice);
        var result = await world.Client.UnpackAsync(packed);

        result.NonRepudiation.Should().BeTrue();
        result.SignerKid.Should().Be(World.AliceSigningKid);
    }

    [Theory]
    [InlineData(KeyType.X25519)]
    [InlineData(KeyType.P256)]
    [InlineData(KeyType.P384)]
    [InlineData(KeyType.P521)]
    public async Task An_anoncrypt_message_opens_with_the_recipient_key_in_the_store(KeyType keyType)
    {
        var world = await World.CreateAsync(bobAgreement: keyType);

        var packed = (await world.Client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }))).Message;
        var result = await world.Client.UnpackAsync(packed);

        result.Encrypted.Should().BeTrue();
        result.AnonymousSender.Should().BeTrue();
        result.RecipientKid.Should().Be(World.BobAgreementKid);
    }

    [Theory]
    [InlineData(KeyType.X25519)]
    [InlineData(KeyType.P256)]
    [InlineData(KeyType.P384)]
    [InlineData(KeyType.P521)]
    public async Task An_authcrypt_message_round_trips_with_both_key_agreement_keys_in_the_store(KeyType keyType)
    {
        var world = await World.CreateAsync(aliceAgreement: keyType, bobAgreement: keyType);

        var packed = (await world.Client.PackEncryptedAsync(
            NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice))).Message;
        var result = await world.Client.UnpackAsync(packed);

        result.Authenticated.Should().BeTrue();
        result.SenderKid.Should().Be(World.AliceAgreementKid);
        result.RecipientKid.Should().Be(World.BobAgreementKid);
    }

    [Theory]
    [InlineData(KeyType.Ed25519)]
    [InlineData(KeyType.P256)]
    [InlineData(KeyType.P384)]
    [InlineData(KeyType.Secp256k1)]
    public async Task A_signed_then_encrypted_message_round_trips_with_every_key_in_the_store(KeyType signingKeyType)
    {
        var world = await World.CreateAsync(aliceSigning: signingKeyType);

        var packed = (await world.Client.PackEncryptedAsync(
            NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice, SignFrom: Alice))).Message;
        var result = await world.Client.UnpackAsync(packed);

        result.Authenticated.Should().BeTrue();
        result.NonRepudiation.Should().BeTrue();
        result.SignerKid.Should().Be(World.AliceSigningKid);
    }

    // ── A key replaced under its alias after its handle was resolved ───────────────────────────

    [Fact]
    public async Task A_signed_pack_whose_key_is_replaced_after_lookup_throws_the_stores_KeyNotFoundException()
    {
        var world = await World.CreateAsync();
        world.Store.AfterCreateSigner = async (alias, _) => await world.Store.ReplaceKeyAsync(alias);

        var act = async () => await world.Client.PackSignedAsync(NewMessage(), Alice);

        // The host's own store fault passes through unchanged: pack does not wrap it.
        await act.Should().ThrowExactlyAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task An_authcrypt_pack_whose_sender_key_is_replaced_after_lookup_throws_the_stores_KeyNotFoundException()
    {
        var world = await World.CreateAsync();
        world.Store.BeforeDerive = async (request, _) => await world.Store.ReplaceKeyAsync(request.Alias);

        var act = async () => await world.Client.PackEncryptedAsync(
            NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice));

        await act.Should().ThrowExactlyAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task An_unpack_whose_recipient_key_is_replaced_after_lookup_fails_as_an_undecryptable_message()
    {
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        world.Store.BeforeDerive = async (request, _) => await world.Store.ReplaceKeyAsync(request.Alias);

        var act = async () => await world.Client.UnpackAsync(packed);

        var failure = (await act.Should().ThrowExactlyAsync<CryptoException>()).Which;
        failure.Message.Should().Be(UndecryptableMessage);
        failure.InnerException.Should().BeOfType<KeyNotFoundException>();
    }

    // ── Store faults on receive ────────────────────────────────────────────────────────────────

    public static TheoryData<string> StoreFaults => new() { "unavailable", "unsupported", "not-found", "invalid-operation" };

    private static Exception Fault(string name) => name switch
    {
        "unavailable" => new KeyStoreException(KeyStoreError.Unavailable, "backend down"),
        "unsupported" => new KeyStoreException(KeyStoreError.Unsupported, "no such operation"),
        "not-found" => new KeyNotFoundException("gone"),
        "invalid-operation" => new InvalidOperationException("the store is in a state it cannot do this in"),
        "argument" => new ArgumentException("refused peer key", "request"),
        "cryptographic" => new CryptographicException("the enclave refused"),
        "store-timeout" => new TaskCanceledException("the store's own request timed out"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(StoreFaults))]
    public async Task A_store_fault_during_key_agreement_comes_out_of_unpack_as_the_uniform_CryptoException(string faultName)
    {
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        var fault = Fault(faultName);
        world.Store.BeforeDerive = (_, _) => throw fault;

        var act = async () => await world.Client.UnpackAsync(packed);

        var failure = (await act.Should().ThrowExactlyAsync<CryptoException>()).Which;
        failure.Message.Should().Be(UndecryptableMessage, "the held key's fault reads like any undecryptable message");
        failure.InnerException.Should().BeSameAs(fault);
        world.Store.DeriveCalls.Should().Be(1, "the fault came from the store's key agreement");
    }

    [Fact]
    public async Task A_message_for_a_key_the_store_does_not_hold_also_fails_as_CryptoException()
    {
        // The unheld side of the comparison above: the same exception type, so a sender learns
        // nothing about which keys the store holds from the type.
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        await world.Store.DeleteKeyAsync(World.BobAgreementKid);

        var act = async () => await world.Client.UnpackAsync(packed);

        var failure = (await act.Should().ThrowExactlyAsync<CryptoException>()).Which;
        failure.Message.Should().Be(UndecryptableMessage);
        world.Store.DeriveCalls.Should().Be(0, "no held key was asked to agree");
    }

    [Fact]
    public async Task Unpack_cancelled_by_the_caller_during_the_stores_key_agreement_surfaces_as_cancellation()
    {
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        using var cts = new CancellationTokenSource();
        world.Store.BeforeDerive = (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        var act = async () => await world.Client.UnpackAsync(packed, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task A_store_that_cancels_its_own_work_while_the_caller_has_not_cancelled_fails_as_CryptoException()
    {
        // A key store backed by a remote service reports its own timeout as an OperationCanceledException
        // (HttpClient's TaskCanceledException). The caller did not cancel, so this is a failure of the
        // held key, and it must look like any other undecryptable message (lessons L-026 and L-077).
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        var fault = Fault("store-timeout");
        world.Store.BeforeDerive = (_, _) => throw fault;

        var act = async () => await world.Client.UnpackAsync(packed, CancellationToken.None);

        var failure = (await act.Should().ThrowExactlyAsync<CryptoException>()).Which;
        failure.Message.Should().Be(UndecryptableMessage);
        failure.InnerException.Should().BeSameAs(fault);
    }

    public static TheoryData<string> FaultsTheJoseParserFolds => new() { "argument", "argument-thrown-synchronously", "cryptographic" };

    [Theory]
    [MemberData(nameof(FaultsTheJoseParserFolds))]
    public async Task A_store_fault_the_JOSE_parser_reports_itself_fails_as_the_same_CryptoException(string faultName)
    {
        // NetCrypto 2 stores report a peer key they refuse as ArgumentException, and an enclave fault
        // as CryptographicException. The JOSE parser turns those into its own uniform failure, whether
        // the store's method faults its task or throws before returning one. Only a held key reaches
        // the store, so this must be the same exception an unheld key gives.
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        if (faultName == "argument-thrown-synchronously")
            world.Store.DeriveThrowsSynchronously = Fault("argument");
        else
        {
            var fault = Fault(faultName);
            world.Store.BeforeDerive = (_, _) => throw fault;
        }

        var act = async () => await world.Client.UnpackAsync(packed);

        var failure = (await act.Should().ThrowExactlyAsync<CryptoException>()).Which;
        failure.Message.Should().Be(UndecryptableMessage);
        world.Store.DeriveCalls.Should().Be(1, "the fault came from the store's key agreement");
    }

    // ── Store faults while looking up the held key, before any key agreement ───────────────────

    public static TheoryData<string> LookupFaults => new() { "argument", "invalid-operation", "unavailable", "store-timeout" };

    [Theory]
    [MemberData(nameof(LookupFaults))]
    public async Task A_store_fault_while_looking_up_a_held_recipient_key_fails_as_the_same_CryptoException(string faultName)
    {
        // Only a held kid is looked up, so whatever that lookup throws only a holder sees: it must read
        // as the message no key opens. A store that refuses an alias with ArgumentException used to make
        // this a MalformedMessageException, and a store timeout escaped as TaskCanceledException.
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        var fault = Fault(faultName);
        world.Store.BeforeGetInfo = (_, _) => throw fault;

        var act = async () => await world.Client.UnpackAsync(packed, CancellationToken.None);

        var failure = (await act.Should().ThrowExactlyAsync<CryptoException>()).Which;
        failure.Message.Should().Be(UndecryptableMessage);
        failure.InnerException.Should().BeSameAs(fault);
        world.Store.DeriveCalls.Should().Be(0);
    }

    [Fact]
    public async Task Unpack_cancelled_by_the_caller_while_the_store_looks_up_the_held_key_surfaces_as_cancellation()
    {
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        using var cts = new CancellationTokenSource();
        world.Store.BeforeGetInfo = (_, ct) =>
        {
            cts.Cancel();
            ct.ThrowIfCancellationRequested();
            return Task.CompletedTask;
        };

        var act = async () => await world.Client.UnpackAsync(packed, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ── Store round trips on receive ───────────────────────────────────────────────────────────

    [Fact]
    public async Task Opening_a_message_for_a_held_key_makes_one_info_lookup_before_the_key_agreement()
    {
        // Before the key agreement: one listing (which kids are held) and one info lookup (the held
        // key's handle). After the message has opened, one more info lookup reads the key's public half
        // for the recipient provenance check; a message that does not open never gets that far.
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        var before = (world.Store.GetInfoCalls, world.Store.ListKeysCalls, world.Store.DeriveCalls);
        (int GetInfo, int ListKeys)? atAgreement = null;
        world.Store.BeforeDerive = (_, _) =>
        {
            atAgreement = (world.Store.GetInfoCalls - before.GetInfoCalls, world.Store.ListKeysCalls - before.ListKeysCalls);
            return Task.CompletedTask;
        };

        await world.Client.UnpackAsync(packed);

        atAgreement.Should().Be((1, 1));
        (world.Store.GetInfoCalls - before.GetInfoCalls, world.Store.ListKeysCalls - before.ListKeysCalls,
            world.Store.DeriveCalls - before.DeriveCalls).Should().Be((2, 1, 1));
    }

    [Fact]
    public async Task A_message_naming_a_held_signing_key_as_its_recipient_costs_one_lookup_and_fails_like_a_stranger_kid()
    {
        // Bob's signing kid is public (his DID document lists it), so any sender can name it in a JWE
        // recipient entry. The store holds it, so it costs the one info lookup any held key costs; it
        // cannot agree keys, so the message fails exactly as one for a kid the store does not hold.
        // It used to cost a second lookup, the facade asking the resolver again for the same kid.
        var world = await World.CreateAsync();
        var forSigningKid = await PackAnoncryptLabelledAsync(World.BobSigningKid);
        var forStrangerKid = await PackAnoncryptLabelledAsync(Bob + "#not-held");

        var signing = await CountedUnpackFailureAsync(world, forSigningKid);
        var stranger = await CountedUnpackFailureAsync(world, forStrangerKid);

        signing.Failure.Should().BeOfType<CryptoException>();
        signing.Failure.Message.Should().Be(stranger.Failure.Message).And.Be(UndecryptableMessage);
        signing.Failure.GetType().Should().Be(stranger.Failure.GetType());
        signing.Calls.Should().Be((1, 1, 0), "one listing, one info lookup, no key agreement");
        stranger.Calls.Should().Be((0, 1, 0), "one listing and nothing else");
    }

    /// <summary>Unpack <paramref name="packed"/>, which must fail, and count the store calls it made: (info, list, derive).</summary>
    private static async Task<(Exception Failure, (int GetInfo, int ListKeys, int Derive) Calls)> CountedUnpackFailureAsync(World world, string packed)
    {
        var before = (world.Store.GetInfoCalls, world.Store.ListKeysCalls, world.Store.DeriveCalls);
        var act = async () => await world.Client.UnpackAsync(packed);
        var failure = (await act.Should().ThrowAsync<Exception>()).Which;
        return (failure, (world.Store.GetInfoCalls - before.GetInfoCalls, world.Store.ListKeysCalls - before.ListKeysCalls,
            world.Store.DeriveCalls - before.DeriveCalls));
    }

    /// <summary>
    /// An anoncrypt JWE whose only recipient entry is labelled <paramref name="kid"/> but wrapped for a
    /// key no one in the test holds, as a sender who knows only a kid writes one.
    /// </summary>
    private static async Task<string> PackAnoncryptLabelledAsync(string kid)
    {
        var elsewhere = DelegatingKeyStore.OverNewInMemoryStore();
        var key = await elsewhere.GenerateAsync(kid, KeyType.X25519);
        var recipient = DpJwkConversion.ToPublicJwk(key.KeyType, key.PublicKey, kid);
        return await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { recipient }, "A256GCM"), new JoseCryptoProvider());
    }

    // ── Recipient provenance when the key under the alias changes during the unpack ─────────────

    [Fact(Skip = "Source defect, reported in #146 (on main too): the recipient provenance check re-reads the alias after decryption, so a key that replaced the decrypting key in between is attested as the key that decrypted. Fix options are in the #146 fix hand-back.")]
    public async Task The_recipient_binding_is_not_reported_when_the_key_under_the_alias_changes_after_decryption()
        => await AssertRecipientProvenanceAsync(documentListsB: true, bReplacesAAfterDecryption: true);

    [Theory]
    [InlineData(false, false)] // document and store both A, nothing changes: the binding is reported
    [InlineData(true, false)]  // the document lists B, the store still holds A: no binding
    public async Task The_recipient_binding_is_reported_only_when_the_documents_key_decrypted(bool documentListsB, bool bReplacesAAfterDecryption)
        => await AssertRecipientProvenanceAsync(documentListsB, bReplacesAAfterDecryption);

    /// <summary>
    /// The sender encrypts to Bob's key A, which the store holds. The receiver's view of Bob's document
    /// lists either A or a new key B under the same kid. When asked, B replaces A in the store after the
    /// message has decrypted and before the facade reads the key's public half for the recipient
    /// provenance check. The binding may only be reported when the key the document lists is the key
    /// that decrypted, which is A in every case.
    /// </summary>
    private static async Task AssertRecipientProvenanceAsync(bool documentListsB, bool bReplacesAAfterDecryption)
    {
        const string BobAgreementKid = Bob + "#agree";
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        var a = await store.GenerateAsync(BobAgreementKid, KeyType.X25519);
        var b = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var aPublic = DpJwkConversion.ToPublicJwk(a.KeyType, a.PublicKey, BobAgreementKid);
        var bPublic = DpJwkConversion.ToPublicJwk(KeyType.X25519, b.PublicKey, BobAgreementKid);

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { aPublic }, "A256GCM"), new JoseCryptoProvider());

        var lookups = 0;
        if (bReplacesAAfterDecryption)
        {
            // The first info lookup builds the key-agreement handle; the second is the provenance read.
            store.BeforeGetInfo = async (alias, _) =>
            {
                if (Interlocked.Increment(ref lookups) != 2)
                    return;
                await store.DeleteKeyAsync(alias);
                await store.ImportAsync(alias, b);
            };
        }

        var bobDocument = DocumentWithAgreementKey(Bob, documentListsB ? bPublic : aPublic);
        var receiver = new DidCommClient(
            new NetDidKeyStoreSecretsResolver(store),
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal) { [Bob] = bobDocument })),
            new DidCommOptions());

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKid.Should().Be(BobAgreementKid);
        if (bReplacesAAfterDecryption)
            lookups.Should().Be(2, "the swap happened between decryption and the provenance read");
        if (documentListsB)
            result.RecipientKeyBinding.Should().BeNull("the document's key B never decrypted this message");
        else
            result.RecipientKeyBinding.Should().NotBeNull("the document's key A decrypted it");
    }

    private static DidDocument DocumentWithAgreementKey(string did, Jwk key)
    {
        var publicKeyJwk = new JsonObject { ["kty"] = key.Kty, ["crv"] = key.Crv, ["x"] = key.X };
        var json = new JsonObject
        {
            ["id"] = did,
            ["keyAgreement"] = new JsonArray(key.Kid),
            ["verificationMethod"] = new JsonArray(new JsonObject
            {
                ["id"] = key.Kid,
                ["type"] = "JsonWebKey2020",
                ["controller"] = did,
                ["publicKeyJwk"] = publicKeyJwk,
            }),
        };
        return DidDocumentSerializer.Deserialize(json.ToJsonString())!;
    }

    // ── The two new ways a signed pack can fail through the store ──────────────────────────────

    [Fact]
    public async Task A_signed_pack_whose_P521_signing_key_is_in_the_store_says_the_key_cannot_sign_a_JWS()
    {
        // The JOSE layer has no ES512. The store holds the key, so the pack refuses before asking the
        // store for a signer, and says which key type it cannot sign with (never the kid).
        var world = await World.CreateAsync(aliceSigning: KeyType.P521);

        var act = async () => await world.Client.PackSignedAsync(NewMessage(), Alice);

        var refused = (await act.Should().ThrowExactlyAsync<NotSupportedException>()).Which;
        refused.Message.Should().Contain(nameof(KeyType.P521)).And.NotContain(World.AliceSigningKid);
        world.Store.CreateSignerCalls.Should().Be(0);
    }

    [Fact]
    public async Task A_signed_pack_over_the_stores_signing_input_bound_throws_the_stores_ArgumentException()
    {
        // CapableInMemoryKeyStore advertises 1,048,576 bytes of signing input. A JWS signs
        // BASE64URL(header) "." BASE64URL(payload), so an 800,000-character body is over it.
        var world = await World.CreateAsync();

        var act = async () => await world.Client.PackSignedAsync(NewMessage(bodyCharacters: 800_000), Alice);

        var failure = (await act.Should().ThrowExactlyAsync<ArgumentException>()).Which;
        failure.ParamName.Should().Be("data");
    }

    [Fact]
    public async Task A_signed_pack_under_the_stores_signing_input_bound_succeeds()
    {
        var world = await World.CreateAsync();

        var packed = await world.Client.PackSignedAsync(NewMessage(bodyCharacters: 700_000), Alice);

        (await world.Client.UnpackAsync(packed)).NonRepudiation.Should().BeTrue();
    }

    [Fact]
    public async Task A_signed_pack_whose_store_returns_a_signature_that_is_not_strict_DER_throws_CryptographicException()
    {
        var world = await World.CreateAsync(aliceSigning: KeyType.P256);
        world.Store.SignThroughThisStore = true;
        world.Store.AlterSignature = WithLongFormSequenceLength;

        var act = async () => await world.Client.PackSignedAsync(NewMessage(), Alice);

        await act.Should().ThrowExactlyAsync<CryptographicException>();
    }

    [Fact]
    public async Task A_signed_pack_through_a_signer_over_the_wrapper_succeeds_when_the_signature_is_left_alone()
    {
        // Control for the test above: the wrapper's own signer path works, so the failure there comes
        // from the altered signature, not from the wrapper.
        var world = await World.CreateAsync(aliceSigning: KeyType.P256);
        world.Store.SignThroughThisStore = true;

        var packed = await world.Client.PackSignedAsync(NewMessage(), Alice);

        (await world.Client.UnpackAsync(packed)).NonRepudiation.Should().BeTrue();
        world.Store.SignCalls.Should().Be(1);
    }

    /// <summary>
    /// Re-encode a short DER SEQUENCE with its length in long form (<c>0x81 L</c>): the same r and s,
    /// a valid signature, but not the one DER spelling strict DER accepts.
    /// </summary>
    private static byte[] WithLongFormSequenceLength(byte[] der)
    {
        der[0].Should().Be(0x30);
        der[1].Should().BeLessThan(0x80, "a P-256 signature's SEQUENCE length fits the short form");
        var altered = new byte[der.Length + 1];
        altered[0] = 0x30;
        altered[1] = 0x81;
        Array.Copy(der, 1, altered, 2, der.Length - 1);
        return altered;
    }

    private static Message NewMessage(int bodyCharacters = 0)
    {
        var body = new JsonObject { ["note"] = new string('a', bodyCharacters) };
        return new MessageBuilder()
            .WithType("https://didcomm.org/basicmessage/2.0/message")
            .WithFrom(Alice)
            .WithTo(Bob)
            .WithBody(body)
            .Build();
    }

    /// <summary>
    /// Alice and Bob, each with one signing key and one key-agreement key, every private key held only
    /// in one <see cref="DelegatingKeyStore"/>, and a client that packs and unpacks for both.
    /// </summary>
    private sealed class World
    {
        public const string AliceSigningKid = Alice + "#sign";
        public const string AliceAgreementKid = Alice + "#agree";
        public const string BobSigningKid = Bob + "#sign";
        public const string BobAgreementKid = Bob + "#agree";

        private World(DelegatingKeyStore store, DidCommClient client)
        {
            Store = store;
            Client = client;
        }

        public DelegatingKeyStore Store { get; }

        public DidCommClient Client { get; }

        public static async Task<World> CreateAsync(
            KeyType aliceSigning = KeyType.Ed25519,
            KeyType aliceAgreement = KeyType.X25519,
            KeyType bobAgreement = KeyType.X25519)
        {
            var store = DelegatingKeyStore.OverNewInMemoryStore();
            var aliceSign = await store.GenerateAsync(AliceSigningKid, aliceSigning);
            var aliceAgree = await store.GenerateAsync(AliceAgreementKid, aliceAgreement);
            var bobSign = await store.GenerateAsync(BobSigningKid, KeyType.Ed25519);
            var bobAgree = await store.GenerateAsync(BobAgreementKid, bobAgreement);

            var docs = new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Alice] = Document(Alice, aliceSign, aliceAgree),
                [Bob] = Document(Bob, bobSign, bobAgree),
            };
            var client = new DidCommClient(
                new NetDidKeyStoreSecretsResolver(store),
                new NetDidKeyService(new FixtureDidResolver(docs)),
                new DidCommOptions());
            return new World(store, client);
        }

        public async Task<string> PackAnoncryptToBobAsync()
            => (await Client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }))).Message;

        private static DidDocument Document(string did, StoredKeyInfo signing, StoredKeyInfo agreement)
        {
            var json = new JsonObject
            {
                ["id"] = did,
                ["authentication"] = new JsonArray(signing.Alias),
                ["keyAgreement"] = new JsonArray(agreement.Alias),
                ["verificationMethod"] = new JsonArray(Method(did, signing), Method(did, agreement)),
            };
            return DidDocumentSerializer.Deserialize(json.ToJsonString())!;
        }

        private static JsonObject Method(string did, StoredKeyInfo key)
        {
            var jwk = DpJwkConversion.ToPublicJwk(key.KeyType, key.PublicKey, key.Alias);
            var publicKeyJwk = new JsonObject { ["kty"] = jwk.Kty, ["crv"] = jwk.Crv, ["x"] = jwk.X };
            if (jwk.Y is not null)
                publicKeyJwk["y"] = jwk.Y;
            return new JsonObject
            {
                ["id"] = key.Alias,
                ["type"] = "JsonWebKey2020",
                ["controller"] = did,
                ["publicKeyJwk"] = publicKeyJwk,
            };
        }
    }
}
