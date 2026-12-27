using System.Security.Cryptography;
using System.Text.Json.Nodes;
using DidComm.Adapters.NetDid;
using DidComm.Composition;
using DidComm.Exceptions;
using DidComm.Facade;
using DidComm.InteropTests.Resolution;
using DidComm.Messages;
using DidComm.Resolution;
using DidComm.Secrets;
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
        // A hostile peer key makes the decoy's key agreement fail the same way, so even the inner
        // exception is the parser's own failure, as a stranger's is.
        failure.InnerException.Should().BeOfType<DataProofsDotnet.Jose.JoseCryptoException>();
        world.Store.DeriveCalls.Should().Be(1, "the fault came from the store's key agreement");
    }

    // ── A store that throws one of didcomm's own exceptions ────────────────────────────────────
    //
    // A store (or a custom handle over one) may throw a DidComm exception of its own while it agrees
    // keys, such as CryptoException("key unavailable"). Only a holder reaches the store, so whatever it
    // throws must come out as the failure a stranger gets: the same type and the same message, with
    // the store's exception inside.

    public static TheoryData<string, bool> DidCommFaultsDuringKeyAgreement()
    {
        var data = new TheoryData<string, bool>();
        foreach (var fault in new[] { "consistency", "crypto", "malformed" })
        {
            data.Add(fault, false);
            data.Add(fault, true);
        }
        return data;
    }

    private static Exception DidCommFault(string name) => name switch
    {
        "consistency" => new ConsistencyException("the store's own consistency check failed"),
        "crypto" => new CryptoException("key unavailable"),
        "malformed" => new MalformedMessageException("the store refused the peer key"),
        "invalid-operation" => new InvalidOperationException("the handle has no curve yet"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [MemberData(nameof(DidCommFaultsDuringKeyAgreement))]
    public async Task A_stores_own_DidComm_exception_during_key_agreement_comes_out_as_the_strangers_failure(string faultName, bool authcrypt)
    {
        var world = await World.CreateAsync();
        var packed = authcrypt
            ? (await world.Client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice))).Message
            : await world.PackAnoncryptToBobAsync();
        var forStranger = await PackAnoncryptLabelledAsync(Bob + "#not-held");
        var stranger = (await CountedUnpackFailureAsync(world, forStranger)).Failure;
        var fault = DidCommFault(faultName);
        var derivesBefore = world.Store.DeriveCalls;
        world.Store.BeforeDerive = (_, _) => throw fault;

        var act = async () => await world.Client.UnpackAsync(packed);

        var failure = (await act.Should().ThrowExactlyAsync<CryptoException>()).Which;
        failure.Message.Should().Be(UndecryptableMessage).And.Be(stranger.Message);
        failure.GetType().Should().Be(stranger.GetType());
        failure.InnerException.Should().BeSameAs(fault, "the store's exception stays readable for diagnosis");
        (world.Store.DeriveCalls - derivesBefore).Should().Be(1, "the fault came from the store's key agreement");
    }

    // ── The same envelope fails the same way whatever state the held key is in ──────────────────
    //
    // Only a receiver that holds the key reaches its store or its handle, so nothing a sender sees may
    // depend on whether that lookup, the handle's curve or its key agreement failed. Each row unpacks
    // one envelope with the key in one state, then deletes the key and unpacks the same envelope again,
    // as a receiver without the key would. Both must throw the same type with the same message, after
    // the same number of DID resolutions. A malformed envelope, or one the parser refuses from its
    // header, keeps the parser's rejection; a well-formed one fails as the uniform decryption failure,
    // with the key's fault inside for diagnosis. Found in the second review on PR #148: a lookup or
    // curve fault used to end the unpack before the parser checked the rest of the envelope. On the
    // NIST curves a handle whose curve fails only after the first read used to fail the parser's curve
    // checks; the curve is now read once, so such a key decrypts.

    public static TheoryData<KeyType, string, string> EnvelopesByKeyState()
    {
        var data = new TheoryData<KeyType, string, string>();
        foreach (var curve in new[] { KeyType.X25519, KeyType.P256 })
        {
            foreach (var envelope in new[] { "anoncrypt", "authcrypt", "apu-not-base64url", "crit", "apv-mismatch", "authcrypt-apu-not-skid" })
            {
                foreach (var keyState in new[] { "held", "lookup-timeout", "lookup-unavailable", "curve-invalid-operation", "curve-malformed", "curve-fails-after-first-read", "derive-unavailable" })
                    data.Add(curve, envelope, keyState);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EnvelopesByKeyState))]
    public async Task An_envelope_fails_with_the_strangers_exception_whatever_state_the_held_key_is_in(KeyType curve, string envelope, string keyState)
    {
        var world = await World.CreateAsync(aliceAgreement: curve, bobAgreement: curve);
        var packed = await EnvelopeAsync(world, envelope);
        var (receiver, fault) = ReceiverWithKeyIn(world, keyState);

        var held = await UnpackOutcomeAsync(world, receiver, packed);
        world.Store.BeforeGetInfo = null;
        world.Store.BeforeDerive = null;
        await world.Store.DeleteKeyAsync(World.BobAgreementKid);
        var stranger = await UnpackOutcomeAsync(world, world.Client, packed);

        // What a receiver without the key gets, so each row compares against a known failure.
        var expected = StrangersFailure(envelope);
        stranger.Failure.Should().BeOfType(expected.Type);
        if (expected.MessagePrefix is null)
            stranger.Failure!.Message.Should().Be(UndecryptableMessage);
        else
            stranger.Failure!.Message.Should().StartWith(expected.MessagePrefix);

        if (keyState is "held" or "curve-fails-after-first-read" && envelope is "anoncrypt" or "authcrypt")
        {
            held.Failure.Should().BeNull("the working key decrypts a well-formed message, and its curve is read once");
            return;
        }
        held.Failure.Should().NotBeNull();
        held.Failure!.GetType().Should().Be(stranger.Failure.GetType());
        held.Failure.Message.Should().Be(stranger.Failure.Message);
        held.DidResolutions.Should().Be(stranger.DidResolutions, "an authcrypt sender is looked up as for a stranger");
        if (keyState is "lookup-timeout" or "lookup-unavailable" or "curve-invalid-operation" or "curve-malformed")
            held.Derives.Should().Be(0, "a key that failed before the key agreement is never asked to agree");

        if (fault is null)
            return;
        if (expected.MessagePrefix is null)
            held.Failure.InnerException.Should().BeSameAs(fault, "the key's fault stays readable for diagnosis");
        else
            held.Failure.InnerException!.GetType().Should().Be(stranger.Failure.InnerException!.GetType(),
                "the envelope is refused for its own fault, as for a stranger");
    }

    /// <summary>The exception a receiver without the key gets for <paramref name="envelope"/>; a null prefix means the uniform message.</summary>
    private static (Type Type, string? MessagePrefix) StrangersFailure(string envelope) => envelope switch
    {
        "anoncrypt" or "authcrypt" => (typeof(CryptoException), null),
        "apu-not-base64url" => (typeof(MalformedMessageException), "JWE member 'apu' is not valid base64url."),
        "crit" => (typeof(MalformedMessageException), "JWE protected header marks an unsupported extension critical ('crit')."),
        "apv-mismatch" => (typeof(CryptoException), "JWE 'apv' mismatch (FR-ENC-13)."),
        "authcrypt-apu-not-skid" => (typeof(CryptoException), "ECDH-1PU 'apu' does not match base64url(skid) (FR-ENC-14)."),
        _ => throw new ArgumentOutOfRangeException(nameof(envelope)),
    };

    /// <summary>A message to Bob, sent anoncrypted or authcrypted by Alice, with its protected header changed as <paramref name="envelope"/> names.</summary>
    private static async Task<string> EnvelopeAsync(World world, string envelope)
    {
        var authcrypt = envelope.StartsWith("authcrypt", StringComparison.Ordinal);
        var packed = authcrypt
            ? (await world.Client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice))).Message
            : await world.PackAnoncryptToBobAsync();
        return envelope switch
        {
            "anoncrypt" or "authcrypt" => packed,
            "apu-not-base64url" => WithProtectedHeader(packed, header => header["apu"] = "not base64url!"),
            "crit" => WithProtectedHeader(packed, header => header["crit"] = new JsonArray("exp")),
            "apv-mismatch" => WithProtectedHeader(packed, header => header["apv"] = System.Buffers.Text.Base64Url.EncodeToString(new byte[32])),
            "authcrypt-apu-not-skid" => WithProtectedHeader(packed, header =>
                header["apu"] = System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes("did:example:mallory#agree"))),
            _ => throw new ArgumentOutOfRangeException(nameof(envelope)),
        };
    }

    private static string WithProtectedHeader(string packed, Action<JsonObject> change)
    {
        var jwe = JsonNode.Parse(packed)!.AsObject();
        var header = JsonNode.Parse(System.Buffers.Text.Base64Url.DecodeFromChars(jwe["protected"]!.GetValue<string>()))!.AsObject();
        change(header);
        jwe["protected"] = System.Buffers.Text.Base64Url.EncodeToString(System.Text.Encoding.UTF8.GetBytes(header.ToJsonString()));
        return jwe.ToJsonString();
    }

    /// <summary>A receiver of <paramref name="world"/>'s messages to Bob, with Bob's key in <paramref name="keyState"/>, and the fault it raises.</summary>
    private static (DidCommClient Receiver, Exception? Fault) ReceiverWithKeyIn(World world, string keyState)
    {
        switch (keyState)
        {
            case "held":
                return (world.Client, null);
            case "lookup-timeout":
            case "lookup-unavailable":
            {
                var fault = Fault(keyState == "lookup-timeout" ? "store-timeout" : "unavailable");
                world.Store.BeforeGetInfo = (_, _) => throw fault;
                return (world.Client, fault);
            }
            case "curve-invalid-operation":
            case "curve-malformed":
            {
                var fault = DidCommFault(keyState == "curve-malformed" ? "malformed" : "invalid-operation");
                return (world.ReceiverReadingCurve(() => throw fault), fault);
            }
            case "curve-fails-after-first-read":
            {
                var fault = DidCommFault("invalid-operation");
                var reads = 0;
                return (world.ReceiverReadingCurve(() =>
                {
                    if (Interlocked.Increment(ref reads) > 1)
                        throw fault;
                }), fault);
            }
            case "derive-unavailable":
            {
                var fault = Fault("unavailable");
                world.Store.BeforeDerive = (_, _) => throw fault;
                return (world.Client, fault);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(keyState));
        }
    }

    /// <summary>Unpack <paramref name="packed"/> and report how it ended: its failure (null on success), DID resolutions and store key agreements.</summary>
    private static async Task<(Exception? Failure, int DidResolutions, int Derives)> UnpackOutcomeAsync(World world, DidCommClient receiver, string packed)
    {
        var (resolutionsBefore, derivesBefore) = (world.DidResolutions, world.Store.DeriveCalls);
        Exception? failure = null;
        try
        {
            await receiver.UnpackAsync(packed, CancellationToken.None);
        }
        catch (Exception ex)
        {
            failure = ex;
        }
        return (failure, world.DidResolutions - resolutionsBefore, world.Store.DeriveCalls - derivesBefore);
    }

    [Theory]
    [InlineData("anoncrypt")]
    [InlineData("authcrypt")]
    public async Task A_message_to_two_held_keys_opens_with_the_second_when_the_store_cannot_hand_over_the_first(string kind)
    {
        // Bob publishes two agreement keys, so a message to him is encrypted to both (FR-ENC-19). When the
        // store's lookup of the first key fails, unpack decrypts once with the second, as a receiver that
        // does not hold the first would (PR #148 review round 2, decided by the owner).
        var world = await World.CreateAsync(bobHasSecondAgreementKey: true);
        var k2 = await world.PublicJwkAsync(World.BobSecondAgreementKid);
        var packed = kind == "authcrypt"
            ? (await world.Client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice))).Message
            : await world.PackAnoncryptToBobAsync();
        var lookedUp = new List<string>();
        world.Store.BeforeGetInfo = (alias, _) =>
        {
            lookedUp.Add(alias);
            return alias == World.BobAgreementKid ? throw Fault("store-timeout") : Task.CompletedTask;
        };
        var derivesBefore = world.Store.DeriveCalls;

        var opened = await world.Client.UnpackAsync(packed, CancellationToken.None);

        opened.AllRecipientKids.Should().Equal(World.BobAgreementKid, World.BobSecondAgreementKid);
        lookedUp.Should().Equal(World.BobAgreementKid, World.BobSecondAgreementKid);
        (world.Store.DeriveCalls - derivesBefore).Should().Be(kind == "authcrypt" ? 2 : 1,
            "one key agreement with the second key (authcrypt agrees twice: with the ephemeral and the sender key)");
        opened.RecipientKid.Should().Be(World.BobSecondAgreementKid);
        AssertBoundTo(opened, k2);
    }

    [Theory]
    [InlineData(true)]  // k1's first lookup fails, and a second one would hand over the key
    [InlineData(false)] // every lookup of k1 fails
    public async Task A_held_kid_the_message_names_twice_is_looked_up_once_even_after_its_lookup_failed(bool k1FailsOnlyOnce)
    {
        // The recipient list is the sender's, so it can name a kid more than once. Each distinct held kid
        // is looked up once, in the list's order: a repeat of a kid whose lookup failed costs no second
        // call to the store (PR #148 review round 3).
        var world = await World.CreateAsync(bobHasSecondAgreementKey: true);
        var k1 = await world.PublicJwkAsync(World.BobAgreementKid);
        var k2 = await world.PublicJwkAsync(World.BobSecondAgreementKid);
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { k1, k1, k2 }, "A256GCM"), new JoseCryptoProvider());
        var lookedUp = new List<string>();
        var k1Lookups = 0;
        world.Store.BeforeGetInfo = (alias, _) =>
        {
            lookedUp.Add(alias);
            if (alias == World.BobAgreementKid && (++k1Lookups == 1 || !k1FailsOnlyOnce))
                throw Fault("store-timeout");
            return Task.CompletedTask;
        };
        var derivesBefore = world.Store.DeriveCalls;

        var opened = await world.Client.UnpackAsync(packed, CancellationToken.None);

        lookedUp.Should().Equal(World.BobAgreementKid, World.BobSecondAgreementKid);
        (world.Store.DeriveCalls - derivesBefore).Should().Be(1);
        opened.RecipientKid.Should().Be(World.BobSecondAgreementKid);
        AssertBoundTo(opened, k2);
        opened.AllRecipientKids.Should().Equal(World.BobAgreementKid, World.BobAgreementKid, World.BobSecondAgreementKid);
    }

    /// <summary>The recipient binding names <paramref name="key"/>: its kid and the thumbprint of its public key.</summary>
    private static void AssertBoundTo(DidComm.Facade.UnpackResult opened, Jwk key)
    {
        opened.RecipientKeyBinding.Should().NotBeNull("the DID document lists the key that decrypted");
        opened.RecipientKeyBinding!.Kid.Should().Be(key.Kid);
        opened.RecipientKeyBinding.PublicKeyThumbprint.Should().Be(DataProofsDotnet.Jose.JwkThumbprint.ComputeBase64Url(key));
    }

    [Fact]
    public async Task Unpack_cancelled_by_the_caller_while_a_handle_reads_its_curve_surfaces_as_cancellation()
    {
        var world = await World.CreateAsync();
        var packed = await world.PackAnoncryptToBobAsync();
        using var cts = new CancellationTokenSource();
        var receiver = world.ReceiverReadingCurve(() =>
        {
            cts.Cancel();
            cts.Token.ThrowIfCancellationRequested();
        });

        var act = async () => await receiver.UnpackAsync(packed, cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Unpack_of_a_malformed_envelope_cancelled_by_the_caller_while_the_store_looks_up_the_held_key_surfaces_as_cancellation()
    {
        // The caller's cancellation is not a fault of the key: it ends the unpack where it happens,
        // before the parser would have refused the envelope.
        var world = await World.CreateAsync();
        var packed = await EnvelopeAsync(world, "apu-not-base64url");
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

    [Theory]
    [InlineData("consistency")]
    [InlineData("crypto")]
    [InlineData("malformed")]
    [InlineData("invalid-operation")]
    public async Task A_custom_handle_whose_curve_cannot_be_read_fails_as_the_strangers_failure(string faultName)
    {
        // The JOSE layer reads the handle's curve before it agrees keys, and only a holder has a handle.
        const string BobAgreementKid = Bob + "#agree";
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        var held = await store.GenerateAsync(BobAgreementKid, KeyType.X25519);
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { DpJwkConversion.ToPublicJwk(held.KeyType, held.PublicKey, BobAgreementKid) }, "A256GCM"),
            new JoseCryptoProvider());
        var fault = DidCommFault(faultName);
        var receiver = new DidCommClient(
            new PlainHandleResolver(new NetDidKeyStoreSecretsResolver(store)) { OnCurveRead = () => throw fault },
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal))),
            new DidCommOptions());

        var act = async () => await receiver.UnpackAsync(packed);

        var failure = (await act.Should().ThrowExactlyAsync<CryptoException>()).Which;
        failure.Message.Should().Be(UndecryptableMessage);
        failure.InnerException.Should().BeSameAs(fault);
        store.DeriveCalls.Should().Be(0, "the curve could not be read, so no key agreement ran");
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
        // key's handle). Nothing after the message has opened: the handle carries the public key the
        // recipient provenance check compares, so the store is not asked again.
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
            world.Store.DeriveCalls - before.DeriveCalls).Should().Be((1, 1, 1));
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

    [Fact]
    public async Task The_recipient_binding_is_not_reported_when_the_key_under_the_alias_changes_after_decryption()
        => await AssertRecipientProvenanceAsync(documentListsB: true, bReplacesAAfterDecryption: true);

    [Fact]
    public async Task The_recipient_binding_is_still_reported_for_the_key_that_decrypted_when_the_alias_changes_afterwards()
        => await AssertRecipientProvenanceAsync(documentListsB: false, bReplacesAAfterDecryption: true);

    [Theory]
    [InlineData(false, false)] // document and store both A, nothing changes: the binding is reported
    [InlineData(true, false)]  // the document lists B, the store still holds A: no binding
    public async Task The_recipient_binding_is_reported_only_when_the_documents_key_decrypted(bool documentListsB, bool bReplacesAAfterDecryption)
        => await AssertRecipientProvenanceAsync(documentListsB, bReplacesAAfterDecryption);

    /// <summary>
    /// The sender encrypts to Bob's key A, which the store holds. The receiver's view of Bob's document
    /// lists either A or a new key B under the same kid. When asked, B replaces A in the store right
    /// after the store has derived with A, so the message decrypts with A while the alias already
    /// names B. The binding is reported exactly when the key the document lists is A, the key that
    /// decrypted, and the facade asks the store nothing after the key agreement.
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

        var swaps = 0;
        if (bReplacesAAfterDecryption)
        {
            store.AfterDerive = async (request, _) =>
            {
                if (Interlocked.Increment(ref swaps) != 1)
                    return;
                await store.DeleteKeyAsync(request.Alias);
                await store.ImportAsync(request.Alias, b);
            };
        }

        var bobDocument = DocumentWithAgreementKey(Bob, documentListsB ? bPublic : aPublic);
        var receiver = new DidCommClient(
            new NetDidKeyStoreSecretsResolver(store),
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal) { [Bob] = bobDocument })),
            new DidCommOptions());
        var lookupsBefore = store.GetInfoCalls;

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKid.Should().Be(BobAgreementKid);
        if (bReplacesAAfterDecryption)
            swaps.Should().Be(1, "B replaced A once, after A had derived");
        if (documentListsB)
            result.RecipientKeyBinding.Should().BeNull("the document's key B never decrypted this message");
        else
            result.RecipientKeyBinding.Should().NotBeNull("the document's key A decrypted it");
        store.GetInfoCalls.Should().Be(lookupsBefore + 1, "one lookup builds the key-agreement handle, and nothing is read again after decryption");
    }

    // ── A handle that cannot state its public key keeps the lookup after decryption ────────────

    [Theory]
    [InlineData(false)] // the document lists the key the store holds: the binding is reported
    [InlineData(true)]  // the document lists another key: no binding
    public async Task A_custom_handle_without_its_public_key_is_checked_by_asking_the_resolver_again(bool documentListsOtherKey)
    {
        const string BobAgreementKid = Bob + "#agree";
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        var held = await store.GenerateAsync(BobAgreementKid, KeyType.X25519);
        var other = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var heldPublic = DpJwkConversion.ToPublicJwk(held.KeyType, held.PublicKey, BobAgreementKid);
        var otherPublic = DpJwkConversion.ToPublicJwk(KeyType.X25519, other.PublicKey, BobAgreementKid);
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { heldPublic }, "A256GCM"), new JoseCryptoProvider());

        var resolver = new PlainHandleResolver(new NetDidKeyStoreSecretsResolver(store));
        var receiver = new DidCommClient(
            resolver,
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Bob] = DocumentWithAgreementKey(Bob, documentListsOtherKey ? otherPublic : heldPublic),
            })),
            new DidCommOptions());

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKid.Should().Be(BobAgreementKid);
        resolver.FindCalls.Should().Be(1, "a handle that does not state its key makes the facade ask the resolver once, after decryption");
        if (documentListsOtherKey)
            result.RecipientKeyBinding.Should().BeNull();
        else
            result.RecipientKeyBinding.Should().NotBeNull();
    }

    // ── Extractable keys: the handle states its key too ─────────────────────────────────────────

    [Fact]
    public async Task An_extractable_recipient_key_gets_the_binding_from_the_one_lookup_that_built_its_handle()
    {
        const string BobAgreementKid = Bob + "#agree";
        var pair = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var resolver = new CountingExtractableResolver(DpJwkConversion.ToPrivateJwk(pair, BobAgreementKid));
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { DpJwkConversion.ToPublicJwk(KeyType.X25519, pair.PublicKey, BobAgreementKid) }, "A256GCM"),
            new JoseCryptoProvider());
        var receiver = new DidCommClient(
            resolver,
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Bob] = DocumentWithAgreementKey(Bob, DpJwkConversion.ToPublicJwk(KeyType.X25519, pair.PublicKey, BobAgreementKid)),
            })),
            new DidCommOptions());

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKeyBinding.Should().NotBeNull("the document lists the key that decrypted");
        resolver.FindCalls.Should().Be(1, "the lookup that built the handle also gave its public key");
    }

    [Fact]
    public async Task An_extractable_recipient_key_replaced_after_its_handle_was_built_gets_no_binding_for_the_new_key()
    {
        const string BobAgreementKid = Bob + "#agree";
        var a = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var b = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var resolver = new CountingExtractableResolver(DpJwkConversion.ToPrivateJwk(a, BobAgreementKid))
        {
            // Once the handle has been built from A, the resolver names B for the kid.
            AfterFind = r => r.Replace(DpJwkConversion.ToPrivateJwk(b, BobAgreementKid)),
        };
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { DpJwkConversion.ToPublicJwk(KeyType.X25519, a.PublicKey, BobAgreementKid) }, "A256GCM"),
            new JoseCryptoProvider());
        var receiver = new DidCommClient(
            resolver,
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Bob] = DocumentWithAgreementKey(Bob, DpJwkConversion.ToPublicJwk(KeyType.X25519, b.PublicKey, BobAgreementKid)),
            })),
            new DidCommOptions());

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKid.Should().Be(BobAgreementKid);
        result.RecipientKeyBinding.Should().BeNull("A decrypted; the document lists B");
    }

    // ── Extractable keys without their public half: the lookup that built the handle decides ────
    //
    // A private JWK can carry 'crv' and 'd' without 'x'. Its handle decrypts, but the lookup that
    // built it gave no public key, so nothing proves which key decrypted. The facade must not ask
    // the resolver again by kid: by then the kid can name another key.

    [Fact]
    public async Task An_extractable_recipient_key_without_its_public_half_replaced_after_its_handle_was_built_gets_no_binding()
    {
        const string BobAgreementKid = Bob + "#agree";
        var a = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var b = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var resolver = new CountingExtractableResolver(WithoutPublicHalf(DpJwkConversion.ToPrivateJwk(a, BobAgreementKid)))
        {
            // Once the handle has been built from A, the resolver names B, with its public half, for the kid.
            AfterFind = r => r.Replace(DpJwkConversion.ToPrivateJwk(b, BobAgreementKid)),
        };
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { DpJwkConversion.ToPublicJwk(KeyType.X25519, a.PublicKey, BobAgreementKid) }, "A256GCM"),
            new JoseCryptoProvider());
        var receiver = new DidCommClient(
            resolver,
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Bob] = DocumentWithAgreementKey(Bob, DpJwkConversion.ToPublicJwk(KeyType.X25519, b.PublicKey, BobAgreementKid)),
            })),
            new DidCommOptions());

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKid.Should().Be(BobAgreementKid);
        result.RecipientKeyBinding.Should().BeNull("A decrypted; the document lists B");
        resolver.FindCalls.Should().Be(1, "the lookup that built the handle is the only one; the kid is not looked up again after decryption");
    }

    [Fact]
    public async Task An_extractable_recipient_key_without_its_public_half_gets_no_binding_and_no_second_lookup()
    {
        const string BobAgreementKid = Bob + "#agree";
        var a = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var resolver = new CountingExtractableResolver(WithoutPublicHalf(DpJwkConversion.ToPrivateJwk(a, BobAgreementKid)));
        var aPublic = DpJwkConversion.ToPublicJwk(KeyType.X25519, a.PublicKey, BobAgreementKid);
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { aPublic }, "A256GCM"), new JoseCryptoProvider());
        var receiver = new DidCommClient(
            resolver,
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Bob] = DocumentWithAgreementKey(Bob, aPublic),
            })),
            new DidCommOptions());

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKid.Should().Be(BobAgreementKid);
        result.RecipientKeyBinding.Should().BeNull("the key read before decryption gave no public key to compare with the document");
        resolver.FindCalls.Should().Be(1, "the lookup that built the handle is the only one");
    }

    /// <summary>A copy of a private JWK with <c>kty</c>, <c>crv</c>, <c>d</c> and <c>kid</c> only: no <c>x</c> or <c>y</c>.</summary>
    private static Jwk WithoutPublicHalf(Jwk privateJwk) => new()
    {
        Kty = privateJwk.Kty,
        Crv = privateJwk.Crv,
        D = privateJwk.D,
        Kid = privateJwk.Kid,
    };

    [Fact]
    public async Task A_message_no_held_key_opens_never_reads_a_handles_public_key()
    {
        // The decoy that stands in for a missing key never decrypts, so the provenance check, the only
        // reader of a handle's public key, is never reached for it.
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        await store.GenerateAsync(Bob + "#agree", KeyType.X25519);
        var resolver = new PlainHandleResolver(new NetDidKeyStoreSecretsResolver(store), statePublicKey: true);
        var receiver = new DidCommClient(
            resolver,
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal))),
            new DidCommOptions());
        var forStranger = await PackAnoncryptLabelledAsync(Bob + "#not-held");
        var wrappedForUs = await PackAnoncryptLabelledAsync(Bob + "#agree");

        var stranger = async () => await receiver.UnpackAsync(forStranger);
        var heldButNotOurs = async () => await receiver.UnpackAsync(wrappedForUs);

        await stranger.Should().ThrowAsync<CryptoException>();
        await heldButNotOurs.Should().ThrowAsync<CryptoException>();
        resolver.PublicKeyReads.Should().Be(0);
    }

    // ── A fault reading the local key after decryption: the message opens, with no binding ────────
    //
    // Once a message has decrypted, reading the local key that decrypted it only gathers evidence for
    // RecipientKeyBinding. Unproven means no binding, not a rejection, so a fault there must not
    // escape UnpackAsync (FR-API-07): the message opens as it would without provenance. Only the
    // caller's own cancellation still cancels. In each world the document lists the key that
    // decrypts, so without the fault the binding would be reported (the "none" rows).

    [Theory]
    [InlineData("none")]
    [InlineData("invalid-operation")]
    [InlineData("http")]
    [InlineData("own-timeout")]
    public async Task A_handle_whose_public_key_throws_opens_the_message_without_a_recipient_binding(string fault)
    {
        var (packed, receiver, resolver) = await PostDecryptionReceiverAsync(
            statePublicKey: true, onPublicKeyRead: fault == "none" ? null : () => throw PostDecryptionFault(fault));

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKid.Should().Be(Bob + "#agree");
        if (fault == "none")
            result.RecipientKeyBinding.Should().NotBeNull("the document lists the key that decrypted");
        else
            result.RecipientKeyBinding.Should().BeNull("the key that decrypted could not be read, so nothing is proven");
        resolver.PublicKeyReads.Should().Be(1);
        resolver.FindCalls.Should().Be(0, "a handle that states its key is not asked for again by kid, even when stating it fails");
    }

    [Theory]
    [InlineData("none")]
    [InlineData("invalid-operation")]
    [InlineData("http")]
    [InlineData("own-timeout")]
    public async Task A_resolver_whose_lookup_after_decryption_throws_opens_the_message_without_a_recipient_binding(string fault)
    {
        var (packed, receiver, resolver) = await PostDecryptionReceiverAsync(
            statePublicKey: false, onFind: fault == "none" ? null : _ => throw PostDecryptionFault(fault));

        var result = await receiver.UnpackAsync(packed);

        result.RecipientKid.Should().Be(Bob + "#agree");
        if (fault == "none")
            result.RecipientKeyBinding.Should().NotBeNull("the document lists the key that decrypted");
        else
            result.RecipientKeyBinding.Should().BeNull("the resolver could not say which key it holds, so nothing is proven");
        resolver.FindCalls.Should().Be(1, "the lookup after decryption is the only one this resolver gets");
    }

    [Theory]
    [InlineData(true)]  // the handle states its key: the cancellation comes from reading it
    [InlineData(false)] // the handle does not: the cancellation comes from the lookup by kid
    public async Task The_callers_own_cancellation_while_the_local_key_is_read_after_decryption_still_cancels(bool statePublicKey)
    {
        using var cts = new CancellationTokenSource();
        void CancelAndThrow()
        {
            cts.Cancel();
            throw new OperationCanceledException(cts.Token);
        }

        // Only the hook this handle reaches runs.
        var (packed, receiver, resolver) = await PostDecryptionReceiverAsync(
            statePublicKey, onFind: _ => CancelAndThrow(), onPublicKeyRead: CancelAndThrow);

        var unpack = async () => await receiver.UnpackAsync(packed, cts.Token);

        await unpack.Should().ThrowAsync<OperationCanceledException>();
        (statePublicKey ? resolver.PublicKeyReads : resolver.FindCalls).Should().Be(1, "the cancellation happened at the recipient check");
    }

    /// <summary>
    /// Bob holds one X25519 key in a store behind <see cref="PlainHandleResolver"/>; a message is packed
    /// to it, and Bob's document lists that same key. <paramref name="onFind"/> and
    /// <paramref name="onPublicKeyRead"/> run where the recipient check reads the local key.
    /// </summary>
    private static async Task<(string Packed, DidCommClient Receiver, PlainHandleResolver Resolver)> PostDecryptionReceiverAsync(
        bool statePublicKey, Action<CancellationToken>? onFind = null, Action? onPublicKeyRead = null)
    {
        const string BobAgreementKid = Bob + "#agree";
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        var held = await store.GenerateAsync(BobAgreementKid, KeyType.X25519);
        var heldPublic = DpJwkConversion.ToPublicJwk(held.KeyType, held.PublicKey, BobAgreementKid);
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(NewMessage(), new[] { heldPublic }, "A256GCM"), new JoseCryptoProvider());

        var resolver = new PlainHandleResolver(new NetDidKeyStoreSecretsResolver(store), statePublicKey)
        {
            OnFind = onFind,
            OnPublicKeyRead = onPublicKeyRead,
        };
        var receiver = new DidCommClient(
            resolver,
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Bob] = DocumentWithAgreementKey(Bob, heldPublic),
            })),
            new DidCommOptions());
        return (packed, receiver, resolver);
    }

    /// <summary>A fault a key store or key service can raise; <c>own-timeout</c> leaves the caller's token live.</summary>
    private static Exception PostDecryptionFault(string kind) => kind switch
    {
        "invalid-operation" => new InvalidOperationException("The key store is unavailable."),
        "http" => new HttpRequestException("The key service did not answer."),
        "own-timeout" => new TaskCanceledException("The key service timed out."),
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, null),
    };

    /// <summary>
    /// A custom opaque resolver over the key-store adapter. Its key-agreement handles either hide the
    /// adapter's public key (a plain <see cref="DataProofsDotnet.Jose.Encryption.IEcdhKey"/>) or
    /// state it while counting the reads. Counts <see cref="ISecretsResolver.FindAsync"/> calls. On
    /// receive this resolver's <see cref="FindAsync"/> runs only after decryption, so
    /// <see cref="OnFind"/> and <see cref="OnPublicKeyRead"/> (either may throw) act at the recipient
    /// check alone.
    /// </summary>
    private sealed class PlainHandleResolver : ISecretsResolver, IOpaqueKeyResolver
    {
        private readonly NetDidKeyStoreSecretsResolver _inner;
        private readonly bool _statePublicKey;
        private int _findCalls;
        private int _publicKeyReads;

        public PlainHandleResolver(NetDidKeyStoreSecretsResolver inner, bool statePublicKey = false)
        {
            _inner = inner;
            _statePublicKey = statePublicKey;
        }

        public int FindCalls => Volatile.Read(ref _findCalls);

        public int PublicKeyReads => Volatile.Read(ref _publicKeyReads);

        /// <summary>Runs in each <see cref="FindAsync"/>, with its token, before the adapter is asked.</summary>
        public Action<CancellationToken>? OnFind { get; init; }

        /// <summary>Runs in each read of a plain handle's curve, before the curve is returned.</summary>
        public Action? OnCurveRead { get; init; }

        /// <summary>Runs in each read of a stating handle's public key, before the key is returned.</summary>
        public Action? OnPublicKeyRead { get; init; }

        public Task<Jwk?> FindAsync(string kid, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _findCalls);
            OnFind?.Invoke(ct);
            return _inner.FindAsync(kid, ct);
        }

        public Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
            => _inner.FindPresentAsync(kids, ct);

        public Task<NetCrypto.ISigner?> ResolveSignerAsync(string kid, CancellationToken ct = default)
            => _inner.ResolveSignerAsync(kid, ct);

        public async Task<DataProofsDotnet.Jose.Encryption.IEcdhKey?> ResolveKeyAgreementAsync(string kid, CancellationToken ct = default)
        {
            var handle = await _inner.ResolveKeyAgreementAsync(kid, ct);
            if (handle is null)
                return null;
            return _statePublicKey && handle is IEcdhKeyWithPublicKey stating
                ? new CountingStatingHandle(stating, () =>
                {
                    Interlocked.Increment(ref _publicKeyReads);
                    OnPublicKeyRead?.Invoke();
                })
                : new PlainHandle(handle, OnCurveRead);
        }

        private sealed class PlainHandle(DataProofsDotnet.Jose.Encryption.IEcdhKey inner, Action? onCurveRead) : DataProofsDotnet.Jose.Encryption.IEcdhKey
        {
            public string Crv
            {
                get
                {
                    onCurveRead?.Invoke();
                    return inner.Crv;
                }
            }

            public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
                => inner.DeriveAsync(peerPublicKey, ct);
        }

        private sealed class CountingStatingHandle(IEcdhKeyWithPublicKey inner, Action onRead) : IEcdhKeyWithPublicKey
        {
            public string Crv => inner.Crv;

            public Jwk PublicKey
            {
                get
                {
                    onRead();
                    return inner.PublicKey;
                }
            }

            public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
                => inner.DeriveAsync(peerPublicKey, ct);
        }
    }

    /// <summary>
    /// An extractable resolver holding one private JWK, counting <see cref="FindAsync"/> calls, with a
    /// hook that runs after each lookup.
    /// </summary>
    private sealed class CountingExtractableResolver : ISecretsResolver
    {
        private Jwk _jwk;
        private int _findCalls;

        public CountingExtractableResolver(Jwk privateJwk) => _jwk = privateJwk;

        public Action<CountingExtractableResolver>? AfterFind { get; init; }

        public int FindCalls => Volatile.Read(ref _findCalls);

        public void Replace(Jwk privateJwk) => Volatile.Write(ref _jwk, privateJwk);

        public Task<Jwk?> FindAsync(string kid, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _findCalls);
            var current = Volatile.Read(ref _jwk);
            var found = string.Equals(current.Kid, kid, StringComparison.Ordinal) ? current : null;
            AfterFind?.Invoke(this);
            return Task.FromResult(found);
        }

        public Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
        {
            var kid = Volatile.Read(ref _jwk).Kid;
            return Task.FromResult<IReadOnlyList<string>>(kids.Where(k => string.Equals(k, kid, StringComparison.Ordinal)).ToArray());
        }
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

    // ── A kid longer than the store accepts as an alias ────────────────────────────────────────
    //
    // CapableInMemoryKeyStore refuses an alias longer than it advertises for Generate and Import,
    // while a DIDComm kid may run to 4,096 characters. With the kid as the alias (the default), such
    // a key cannot even be stored; a stable, short kidToAlias mapping, here a hash of the kid, fixes
    // that for every operation.

    private static string HashAlias(string kid)
        => Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(kid)));

    private static string LongKid(string did, string name) => did + "#" + name + "-" + new string('k', 600);

    [Fact]
    public async Task The_in_memory_store_refuses_a_kid_over_its_alias_limit_as_the_alias()
    {
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        var limit = (await store.GetCapabilitiesAsync()).Find(KeyType.X25519, KeyStoreOperation.Generate, null)!.MaxInputBytes;
        var kid = LongKid(Bob, "agree");

        var act = async () => await store.GenerateAsync(kid, KeyType.X25519);

        limit.Should().Be(512);
        System.Text.Encoding.UTF8.GetByteCount(kid).Should().BeGreaterThan(limit);
        await act.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task A_kid_over_the_stores_alias_limit_signs_encrypts_and_opens_through_a_hash_alias_mapping()
    {
        var aliceSigningKid = LongKid(Alice, "sign");
        var aliceAgreementKid = LongKid(Alice, "agree");
        var bobAgreementKid = LongKid(Bob, "agree");
        var store = DelegatingKeyStore.OverNewInMemoryStore();
        var aliceSigning = await store.GenerateAsync(HashAlias(aliceSigningKid), KeyType.Ed25519);
        var aliceAgreement = await store.GenerateAsync(HashAlias(aliceAgreementKid), KeyType.X25519);
        var bobAgreement = await store.GenerateAsync(HashAlias(bobAgreementKid), KeyType.X25519);
        var client = new DidCommClient(
            new NetDidKeyStoreSecretsResolver(store, HashAlias),
            new NetDidKeyService(new FixtureDidResolver(new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Alice] = DocumentWithKeys(Alice,
                    authentication: DpJwkConversion.ToPublicJwk(aliceSigning.KeyType, aliceSigning.PublicKey, aliceSigningKid),
                    keyAgreement: DpJwkConversion.ToPublicJwk(aliceAgreement.KeyType, aliceAgreement.PublicKey, aliceAgreementKid)),
                [Bob] = DocumentWithKeys(Bob,
                    authentication: null,
                    keyAgreement: DpJwkConversion.ToPublicJwk(bobAgreement.KeyType, bobAgreement.PublicKey, bobAgreementKid)),
            })),
            new DidCommOptions());

        var packed = (await client.PackEncryptedAsync(
            NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice, SignFrom: Alice))).Message;
        var result = await client.UnpackAsync(packed);

        result.SignerKid.Should().Be(aliceSigningKid);
        result.SenderKid.Should().Be(aliceAgreementKid);
        result.RecipientKid.Should().Be(bobAgreementKid);
        result.RecipientKeyBinding.Should().NotBeNull("the store's key under the mapped alias is the key Bob's document lists");
    }

    private static DidDocument DocumentWithKeys(string did, Jwk? authentication, Jwk keyAgreement)
    {
        static JsonObject Method(string did, Jwk key)
        {
            var publicKeyJwk = new JsonObject { ["kty"] = key.Kty, ["crv"] = key.Crv, ["x"] = key.X };
            if (key.Y is not null)
                publicKeyJwk["y"] = key.Y;
            return new JsonObject
            {
                ["id"] = key.Kid,
                ["type"] = "JsonWebKey2020",
                ["controller"] = did,
                ["publicKeyJwk"] = publicKeyJwk,
            };
        }

        var methods = new JsonArray(Method(did, keyAgreement));
        var json = new JsonObject
        {
            ["id"] = did,
            ["keyAgreement"] = new JsonArray(keyAgreement.Kid),
        };
        if (authentication is not null)
        {
            methods.Add(Method(did, authentication));
            json["authentication"] = new JsonArray(authentication.Kid);
        }
        json["verificationMethod"] = methods;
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
        public const string BobSecondAgreementKid = Bob + "#agree-2";

        private readonly CountingDidResolver _didResolver;

        private World(DelegatingKeyStore store, CountingDidResolver didResolver)
        {
            Store = store;
            _didResolver = didResolver;
            Client = new DidCommClient(
                new NetDidKeyStoreSecretsResolver(store),
                new NetDidKeyService(didResolver),
                new DidCommOptions());
        }

        public DelegatingKeyStore Store { get; }

        public DidCommClient Client { get; }

        /// <summary>How many DID resolutions this world's clients have made.</summary>
        public int DidResolutions => _didResolver.Resolutions;

        /// <summary>The public JWK of the store's key under <paramref name="alias"/>, read through the store (one info lookup).</summary>
        public async Task<Jwk> PublicJwkAsync(string alias)
        {
            var info = await Store.GetInfoAsync(alias) ?? throw new InvalidOperationException($"No key under {alias}.");
            return DpJwkConversion.ToPublicJwk(info.KeyType, info.PublicKey, alias);
        }

        /// <summary>
        /// A second receiver over the same store and DID documents, whose key-agreement handles run
        /// <paramref name="onCurveRead"/> (which may throw) each time their curve is read.
        /// </summary>
        public DidCommClient ReceiverReadingCurve(Action onCurveRead)
            => new(
                new PlainHandleResolver(new NetDidKeyStoreSecretsResolver(Store)) { OnCurveRead = onCurveRead },
                new NetDidKeyService(_didResolver),
                new DidCommOptions());

        public static async Task<World> CreateAsync(
            KeyType aliceSigning = KeyType.Ed25519,
            KeyType aliceAgreement = KeyType.X25519,
            KeyType bobAgreement = KeyType.X25519,
            bool bobHasSecondAgreementKey = false)
        {
            var store = DelegatingKeyStore.OverNewInMemoryStore();
            var aliceSign = await store.GenerateAsync(AliceSigningKid, aliceSigning);
            var aliceAgree = await store.GenerateAsync(AliceAgreementKid, aliceAgreement);
            var bobSign = await store.GenerateAsync(BobSigningKid, KeyType.Ed25519);
            var bobAgree = new List<StoredKeyInfo> { await store.GenerateAsync(BobAgreementKid, bobAgreement) };
            if (bobHasSecondAgreementKey)
                bobAgree.Add(await store.GenerateAsync(BobSecondAgreementKid, bobAgreement));

            var docs = new Dictionary<string, DidDocument>(StringComparer.Ordinal)
            {
                [Alice] = Document(Alice, aliceSign, aliceAgree),
                [Bob] = Document(Bob, bobSign, bobAgree.ToArray()),
            };
            return new World(store, new CountingDidResolver(new FixtureDidResolver(docs)));
        }

        public async Task<string> PackAnoncryptToBobAsync()
            => (await Client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }))).Message;

        private static DidDocument Document(string did, StoredKeyInfo signing, params StoredKeyInfo[] agreements)
        {
            var methods = new JsonArray(Method(did, signing));
            var keyAgreement = new JsonArray();
            foreach (var agreement in agreements)
            {
                methods.Add(Method(did, agreement));
                keyAgreement.Add(agreement.Alias);
            }
            var json = new JsonObject
            {
                ["id"] = did,
                ["authentication"] = new JsonArray(signing.Alias),
                ["keyAgreement"] = keyAgreement,
                ["verificationMethod"] = methods,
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

    /// <summary>A DID resolver that counts the resolutions it is asked for.</summary>
    private sealed class CountingDidResolver(NetDid.Core.IDidResolver inner) : NetDid.Core.IDidResolver
    {
        private int _resolutions;

        public int Resolutions => Volatile.Read(ref _resolutions);

        public bool CanResolve(string did) => inner.CanResolve(did);

        public Task<DidResolutionResult> ResolveAsync(string did, DidResolutionOptions? options = null, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _resolutions);
            return inner.ResolveAsync(did, options, ct);
        }
    }
}
