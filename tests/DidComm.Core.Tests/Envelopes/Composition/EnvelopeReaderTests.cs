using System.Text;
using DidComm.Composition;
using DidComm.Exceptions;
using DidComm.Jose;
using DidComm.Jose.Signing;
using DidComm.Messages;
using DidComm.Secrets;
using AwesomeAssertions;
using NetCrypto;
using Xunit;
using DpEnc = DataProofsDotnet.Jose.Encryption;
using DpSig = DataProofsDotnet.Jose.Signing;
using JoseCryptoProvider = DataProofsDotnet.Jose.JoseCryptoProvider;

namespace DidComm.Tests.Envelopes.Composition;

public sealed class EnvelopeReaderTests
{
    private static readonly JoseCryptoProvider _crypto = new();

    [Fact]
    public void Plaintext_round_trips_through_writer_and_reader()
    {
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithFrom("did:example:alice")
            .WithTo("did:example:bob")
            .Build();

        var packed = EnvelopeWriter.PackPlaintext(msg);
        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(Array.Empty<Jwk>()),
            senderLookup: null,
            signerLookup: null,
            _crypto);

        unpacked.Encrypted.Should().BeFalse();
        unpacked.Authenticated.Should().BeFalse();
        unpacked.NonRepudiation.Should().BeFalse();
        unpacked.Stack.Should().Equal(EnvelopeKind.Plaintext);
        unpacked.Message.Id.Should().Be(msg.Id);
    }

    [Fact]
    public async Task Signed_round_trips_with_metadata()
    {
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithFrom("did:example:alice")
            .WithTo("did:example:bob")
            .Build();

        var packed = await EnvelopeWriter.PackSignedAsync(
            new PackSignedParameters(msg, new[] { signer.PrivateJwk.ToJwsSigner() }));

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(Array.Empty<Jwk>()),
            senderLookup: null,
            signerLookup: kid => kid == signer.PublicJwk.Kid ? signer.PublicJwk : null,
            _crypto);

        unpacked.NonRepudiation.Should().BeTrue();
        unpacked.SignatureAlgorithm.Should().Be("EdDSA");
        unpacked.SignerKid.Should().Be(signer.PublicJwk.Kid);
        unpacked.Stack.Should().Equal(EnvelopeKind.Signed, EnvelopeKind.Plaintext);
    }

    [Fact]
    public async Task Anoncrypt_round_trips_with_metadata()
    {
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithTo("did:example:bob")
            .Build();

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(msg, new[] { bob.PublicJwk }, "A256GCM"),
            _crypto);

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: null,
            signerLookup: null,
            _crypto);

        unpacked.Encrypted.Should().BeTrue();
        unpacked.AnonymousSender.Should().BeTrue();
        unpacked.Authenticated.Should().BeFalse();
        unpacked.ContentEncryption.Should().Be("A256GCM");
        unpacked.KeyWrap.Should().Be("ECDH-ES+A256KW");
        unpacked.RecipientKid.Should().Be(bob.PublicJwk.Kid);
        unpacked.Stack.Should().Equal(EnvelopeKind.Encrypted, EnvelopeKind.Plaintext);
        unpacked.Message.Id.Should().Be(msg.Id);
    }

    [Fact]
    public async Task Authcrypt_round_trips_with_metadata()
    {
        var alice = TestKeyMaterial.Generate(KeyType.X25519, "did:example:alice#x");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithFrom("did:example:alice")
            .WithTo("did:example:bob")
            .Build();

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(
                msg, new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: alice.PrivateJwk.ToEcdhKey(_crypto),
                Skid: alice.PublicJwk.Kid),
            _crypto);

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: new DictionarySenderKeyLookup(new[] { alice.PublicJwk }),
            signerLookup: null,
            _crypto);

        unpacked.Encrypted.Should().BeTrue();
        unpacked.Authenticated.Should().BeTrue();
        unpacked.AnonymousSender.Should().BeFalse();
        unpacked.NonRepudiation.Should().BeFalse();
        unpacked.SenderKid.Should().Be(alice.PublicJwk.Kid);
        unpacked.KeyWrap.Should().Be("ECDH-1PU+A256KW");
        unpacked.ContentEncryption.Should().Be("A256CBC-HS512");
    }

    [Fact]
    public async Task Anoncrypt_then_sign_unwraps_to_inner_plaintext()
    {
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithFrom("did:example:alice")
            .WithTo("did:example:bob")
            .Build();

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(
                msg, new[] { bob.PublicJwk }, "A256GCM",
                Signers: new[] { signer.PrivateJwk.ToJwsSigner() }),
            _crypto);

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: null,
            signerLookup: _ => signer.PublicJwk,
            _crypto);

        unpacked.Encrypted.Should().BeTrue();
        unpacked.NonRepudiation.Should().BeTrue();
        unpacked.AnonymousSender.Should().BeTrue();
        unpacked.SignerKid.Should().Be(signer.PublicJwk.Kid);
        unpacked.Stack.Should().Equal(EnvelopeKind.Encrypted, EnvelopeKind.Signed, EnvelopeKind.Plaintext);
        unpacked.Message.Id.Should().Be(msg.Id);
    }

    [Fact]
    public async Task Anoncrypt_authcrypt_protect_sender_unwraps_recursively()
    {
        var alice = TestKeyMaterial.Generate(KeyType.X25519, "did:example:alice#x");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithFrom("did:example:alice")
            .WithTo("did:example:bob")
            .Build();

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(
                msg, new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: alice.PrivateJwk.ToEcdhKey(_crypto),
                Skid: alice.PublicJwk.Kid,
                ProtectSender: true),
            _crypto);

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: new DictionarySenderKeyLookup(new[] { alice.PublicJwk }),
            signerLookup: null,
            _crypto);

        unpacked.Stack.Should().Equal(EnvelopeKind.Encrypted, EnvelopeKind.Encrypted, EnvelopeKind.Plaintext);
        unpacked.Authenticated.Should().BeTrue();
        unpacked.Message.Id.Should().Be(msg.Id);
    }

    [Fact]
    public async Task Consistency_check_blocks_recipient_kid_not_in_to_header()
    {
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithTo("did:example:carol") // Bob isn't in the 'to' list
            .Build();

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(msg, new[] { bob.PublicJwk }, "A256GCM"),
            _crypto);

        Action act = () => EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: null,
            signerLookup: null,
            _crypto);

        act.Should().Throw<ConsistencyException>().WithMessage("*FR-CONSIST-02*");
    }

    [Fact]
    public async Task Consistency_check_blocks_authcrypt_skid_not_matching_plaintext_from()
    {
        // FR-CONSIST-01: a self-consistent forged envelope — cryptographically valid authcrypt
        // from Alice, but the inner plaintext claims it came from Carol. The skid authenticates
        // Alice, so the mismatched 'from' MUST be rejected.
        var alice = TestKeyMaterial.Generate(KeyType.X25519, "did:example:alice#x");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithFrom("did:example:carol")
            .WithTo("did:example:bob")
            .Build();

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(
                msg, new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: alice.PrivateJwk.ToEcdhKey(_crypto),
                Skid: alice.PublicJwk.Kid),
            _crypto);

        Action act = () => EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: new DictionarySenderKeyLookup(new[] { alice.PublicJwk }),
            signerLookup: null,
            _crypto);

        act.Should().Throw<ConsistencyException>().WithMessage("*FR-CONSIST-01*");
    }

    [Fact]
    public async Task Consistency_check_blocks_authcrypt_sign_inner_signer_not_matching_skid()
    {
        // FR-CONSIST-05: authcrypt(sign(...)) where the inner signer (Carol) differs from the
        // authcrypt sender (Alice). The inner signature verifies and its 'from' agrees with the
        // signer (so FR-CONSIST-03 passes), but the signer/sender disagreement MUST be rejected.
        var alice = TestKeyMaterial.Generate(KeyType.X25519, "did:example:alice#x");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var carol = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:carol#k");
        var msg = new MessageBuilder()
            .WithType("https://didcomm.org/empty/1.0/empty")
            .WithFrom("did:example:carol")
            .WithTo("did:example:bob")
            .Build();

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(
                msg, new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: alice.PrivateJwk.ToEcdhKey(_crypto),
                Skid: alice.PublicJwk.Kid,
                Signers: new[] { carol.PrivateJwk.ToJwsSigner() }),
            _crypto);

        Action act = () => EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: new DictionarySenderKeyLookup(new[] { alice.PublicJwk }),
            signerLookup: kid => kid == carol.PublicJwk.Kid ? carol.PublicJwk : null,
            _crypto);

        act.Should().Throw<ConsistencyException>().WithMessage("*FR-CONSIST-05*");
    }

    // ---- Issue #17: only the legal FR-ENV-02 compositions (+ authcrypt(sign) on receive, FR-ENV-03)
    //      may unpack. Illegal layer orderings, built by hand-wrapping a packed envelope, MUST be
    //      rejected as malformed structure BEFORE any consistency/content processing. ----

    private static string AnoncryptWrap(string inner, Jwk recipientPublicJwk) =>
        DpEnc.JweBuilder.BuildEcdhEsA256Kw(
            Encoding.UTF8.GetBytes(inner), new[] { recipientPublicJwk }, "A256GCM", _crypto, MediaTypes.Encrypted);

    private static string AuthcryptWrap(string inner, Jwk recipientPublicJwk, Jwk senderPrivateJwk, string skid) =>
        DpEnc.JweBuilder.BuildEcdh1PuA256Kw(
            Encoding.UTF8.GetBytes(inner), new[] { recipientPublicJwk }, senderPrivateJwk, skid, "A256CBC-HS512", _crypto, MediaTypes.Encrypted);

    private static Task<string> SignWrapAsync(string inner, Jwk signerPrivateJwk)
    {
        var signers = new List<DpSig.JwsSigner> { JwsSignerFactory.FromPrivateJwk(signerPrivateJwk) };
        return DpSig.JwsBuilder.BuildJsonAsync(Encoding.UTF8.GetBytes(inner), signers, MediaTypes.Signed, detachedPayload: false);
    }

    private static Message EmptyMessage() => new MessageBuilder()
        .WithType("https://didcomm.org/empty/1.0/empty")
        .WithFrom("did:example:alice")
        .WithTo("did:example:bob")
        .Build();

    [Fact]
    public async Task Anoncrypt_of_anoncrypt_is_rejected_as_illegal_composition()
    {
        // [AnonEncrypt, AnonEncrypt, Plaintext] — only anoncrypt(authcrypt) is legal; the inner
        // encrypt MUST be authenticated. This is the case the EnvelopeKind stack alone can't tell
        // apart from the legal anoncrypt(authcrypt) — the auth flag is what distinguishes them.
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var inner = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256GCM"), _crypto);
        var outer = AnoncryptWrap(inner, bob.PublicJwk);

        Action act = () => EnvelopeReaderTestRunner.Unpack(outer,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }), senderLookup: null, signerLookup: null, _crypto);

        act.Should().Throw<MalformedMessageException>().WithMessage("*Illegal*composition*");
    }

    [Fact]
    public async Task Authcrypt_of_authcrypt_is_rejected_as_illegal_composition()
    {
        // [AuthEncrypt, AuthEncrypt, Plaintext] — double authcrypt is not a legal shape.
        var alice = TestKeyMaterial.Generate(KeyType.X25519, "did:example:alice#x");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var inner = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: alice.PrivateJwk.ToEcdhKey(_crypto), Skid: alice.PublicJwk.Kid), _crypto);
        var outer = AuthcryptWrap(inner, bob.PublicJwk, alice.PrivateJwk, alice.PublicJwk.Kid!);

        Action act = () => EnvelopeReaderTestRunner.Unpack(outer,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: new DictionarySenderKeyLookup(new[] { alice.PublicJwk }),
            signerLookup: null, _crypto);

        act.Should().Throw<MalformedMessageException>().WithMessage("*Illegal*composition*");
    }

    [Fact]
    public async Task Sign_outside_encrypt_is_rejected_as_illegal_composition()
    {
        // [Sign, AnonEncrypt, Plaintext] — DIDComm signs INSIDE encrypt (FR-ENV-05). A JWS wrapping a
        // JWE signs opaque ciphertext, defeating FR-SIG-06's anti-surreptitious-forwarding intent.
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var inner = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256GCM"), _crypto);
        var outer = await SignWrapAsync(inner, signer.PrivateJwk);

        Action act = () => EnvelopeReaderTestRunner.Unpack(outer,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: null,
            signerLookup: _ => signer.PublicJwk, _crypto);

        act.Should().Throw<MalformedMessageException>().WithMessage("*Illegal*composition*");
    }

    [Fact]
    public async Task Signed_of_signed_is_rejected_as_illegal_composition()
    {
        // [Sign, Sign, Plaintext] — double signature is not a legal shape.
        var s1 = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k1");
        var s2 = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k2");
        var inner = await EnvelopeWriter.PackSignedAsync(new PackSignedParameters(EmptyMessage(), new[] { s1.PrivateJwk.ToJwsSigner() }));
        var outer = await SignWrapAsync(inner, s2.PrivateJwk);

        Action act = () => EnvelopeReaderTestRunner.Unpack(outer,
            new DictionarySecretsLookup(Array.Empty<Jwk>()),
            senderLookup: null,
            signerLookup: kid => kid == s1.PublicJwk.Kid ? s1.PublicJwk : kid == s2.PublicJwk.Kid ? s2.PublicJwk : null,
            _crypto);

        act.Should().Throw<MalformedMessageException>().WithMessage("*Illegal*composition*");
    }

    [Fact]
    public async Task Authcrypt_of_sign_is_accepted_on_receive_FrEnv03()
    {
        // [AuthEncrypt, Sign, Plaintext] — we never EMIT authcrypt(sign), but the spec lets us ACCEPT
        // it on receive (FR-ENV-03). With the signer and skid both under did:example:alice, the
        // consistency checks pass and the message unpacks; the gate must NOT reject the shape.
        var aliceKa = TestKeyMaterial.Generate(KeyType.X25519, "did:example:alice#x");
        var aliceSign = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: aliceKa.PrivateJwk.ToEcdhKey(_crypto),
                Skid: aliceKa.PublicJwk.Kid,
                Signers: new[] { aliceSign.PrivateJwk.ToJwsSigner() }), _crypto);

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: new DictionarySenderKeyLookup(new[] { aliceKa.PublicJwk }),
            signerLookup: kid => kid == aliceSign.PublicJwk.Kid ? aliceSign.PublicJwk : null,
            _crypto);

        unpacked.Stack.Should().Equal(EnvelopeKind.Encrypted, EnvelopeKind.Signed, EnvelopeKind.Plaintext);
        unpacked.Authenticated.Should().BeTrue();
        unpacked.NonRepudiation.Should().BeTrue();
    }

    [Fact]
    public async Task Anoncrypt_authcrypt_sign_is_accepted_on_receive()
    {
        // [AnonEncrypt, AuthEncrypt, Sign, Plaintext] — protect-sender + sign. The library emits this
        // via ProtectSender + signers, and the spec's Appendix C.3 vector requires accepting it. The
        // legal receive grammar (anoncrypt? authcrypt? sign? plaintext) admits it.
        var aliceKa = TestKeyMaterial.Generate(KeyType.X25519, "did:example:alice#x");
        var aliceSign = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: aliceKa.PrivateJwk.ToEcdhKey(_crypto),
                Skid: aliceKa.PublicJwk.Kid,
                Signers: new[] { aliceSign.PrivateJwk.ToJwsSigner() },
                ProtectSender: true), _crypto);

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: new DictionarySenderKeyLookup(new[] { aliceKa.PublicJwk }),
            signerLookup: kid => kid == aliceSign.PublicJwk.Kid ? aliceSign.PublicJwk : null,
            _crypto);

        unpacked.Stack.Should().Equal(EnvelopeKind.Encrypted, EnvelopeKind.Encrypted, EnvelopeKind.Signed, EnvelopeKind.Plaintext);
        unpacked.Authenticated.Should().BeTrue();
        unpacked.AnonymousSender.Should().BeTrue();
        unpacked.NonRepudiation.Should().BeTrue();
    }

    [Fact]
    public async Task Wrong_length_iv_is_a_uniform_decrypt_failure_under_constant_work()
    {
        // Constant-work decrypt (dataproofs #12, consumed via the async ParseAsync path): a non-canonical
        // iv length is folded into the SAME uniform "JWE could not be decrypted." failure
        // (JoseCryptoException -> CryptoException) as a wrong-key / tampered-ciphertext failure, so a
        // malformed iv cannot be distinguished from a decrypt failure by exception type or message —
        // closing that oracle. (Pre-1.1.0 the synchronous parser surfaced the iv length as an
        // ArgumentException -> MalformedMessageException; the constant-work path deliberately does not.)
        // The ArgumentException -> MalformedMessageException boundary guard (#22, FR-API-07) remains
        // covered by the signed-path test below.
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256GCM"), _crypto);

        var jwe = System.Text.Json.Nodes.JsonNode.Parse(packed)!.AsObject();
        jwe["iv"] = DidComm.Jose.Base64Url.Encode(new byte[5]); // valid base64url, wrong length
        var tampered = jwe.ToJsonString();

        Action act = () => EnvelopeReaderTestRunner.Unpack(tampered,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }), senderLookup: null, signerLookup: null, _crypto);

        act.Should().Throw<CryptoException>();
    }

    [Fact]
    public async Task ArgumentException_from_the_delegated_parse_maps_to_MalformedMessageException()
    {
        // Issue #22 boundary guard — directly exercised. The wrong-length-iv path is wrapped upstream,
        // so this drives the new catch via a signer lookup that throws ArgumentException (the lookup is
        // invoked inside the delegated parse). Contract: ANY ArgumentException from the delegated parse
        // becomes MalformedMessageException, never escapes raw; InnerException is preserved for diagnosis.
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var packed = await EnvelopeWriter.PackSignedAsync(new PackSignedParameters(EmptyMessage(), new[] { signer.PrivateJwk.ToJwsSigner() }));

        Action act = () => EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(Array.Empty<Jwk>()),
            senderLookup: null,
            signerLookup: _ => throw new ArgumentException("boom from a buggy lookup"),
            _crypto);

        act.Should().Throw<MalformedMessageException>().WithInnerException<ArgumentException>();
    }

    [Fact]
    public async Task Non_string_unprotected_kid_stays_inside_the_typed_exception_hierarchy()
    {
        // Issue #58, the reported repro. A remote, unauthenticated peer sends a JWS whose per-signature
        // unprotected 'header.kid' is a JSON number. The read happens while the parser enumerates raw
        // signatures — before any signature is checked — so no key material and no prior relationship
        // are needed to reach it. FR-API-07 promises every unpack failure is a DidCommException, which
        // is what `catch (DidCommException)` in consumer code (and in the samples) relies on.
        //
        // This pins the CONTRACT, not the mechanism: with DataProofsDotnet.Jose 1.1.1 the parser itself
        // rejects the non-string kid as MalformedJoseException, so the existing handler satisfies this.
        // Under 1.1.0 it escaped as a raw InvalidOperationException. Either way the assertion is the
        // same, which is the point — it holds no matter which layer does the rejecting.
        //
        // The hostile member has to be planted where the parser actually reads it, and that moved: up to
        // DataProofsDotnet.Jose 1.2.1 a single signer serialized Flattened, so the unprotected header was
        // the ROOT "header" member; from 1.3.0 it serializes General, so it is signatures[0].header. A
        // root-level "header" on a General JWS is just an unread stray property, which would leave this
        // test asserting nothing — the sibling assertion below keeps that from going unnoticed.
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var packed = await EnvelopeWriter.PackSignedAsync(new PackSignedParameters(EmptyMessage(), new[] { signer.PrivateJwk.ToJwsSigner() }));

        // Guard against a silently vacuous test: without the mutation this exact input unpacks cleanly,
        // so the throw asserted below is caused by the hostile kid and by nothing else.
        var benign = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(Array.Empty<Jwk>()),
            senderLookup: null,
            signerLookup: kid => kid == signer.PublicJwk.Kid ? signer.PublicJwk : null,
            _crypto);
        benign.SignerKid.Should().Be(signer.PublicJwk.Kid);

        var hostile = System.Text.Json.Nodes.JsonNode.Parse(packed)!.AsObject();
        hostile["signatures"]!.AsArray()[0]!["header"] = new System.Text.Json.Nodes.JsonObject { ["kid"] = 123 };

        Action act = () => EnvelopeReaderTestRunner.Unpack(hostile.ToJsonString(),
            new DictionarySecretsLookup(Array.Empty<Jwk>()),
            senderLookup: null,
            signerLookup: kid => kid == signer.PublicJwk.Kid ? signer.PublicJwk : null,
            _crypto);

        act.Should().Throw<DidCommException>();
    }

    [Fact]
    public async Task Untyped_fault_from_the_delegated_JWS_parse_maps_to_MalformedMessageException()
    {
        // Issue #58, the guard itself. Unlike the test above, this one cannot be satisfied by a fixed
        // dependency: it drives an InvalidOperationException — which nothing in the JWS catch list
        // handled before — through the consumer's signer lookup, the one input to the delegated parse
        // this library can neither validate nor enumerate the failure modes of. Deleting the catch-all
        // fails this test. That is what makes the guard load-bearing rather than merely coexisting with
        // DataProofsDotnet.Jose 1.1.1.
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var packed = await EnvelopeWriter.PackSignedAsync(new PackSignedParameters(EmptyMessage(), new[] { signer.PrivateJwk.ToJwsSigner() }));

        Action act = () => EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(Array.Empty<Jwk>()),
            senderLookup: null,
            signerLookup: _ => throw new InvalidOperationException("an untyped fault the parser never wrapped"),
            _crypto);

        act.Should().Throw<MalformedMessageException>().WithInnerException<InvalidOperationException>();
    }

    [Fact]
    public async Task A_signer_lookup_timeout_while_the_caller_has_not_cancelled_maps_to_MalformedMessageException()
    {
        // A DID resolver over HttpClient reports its own timeout as TaskCanceledException while the
        // caller's token is live (a did:web host that hangs). That is a fault of the lookup, like the
        // InvalidOperationException above, and must not escape UnpackAsync raw: cancellation is decided
        // by the caller's token, not by the exception's type (L-077).
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var packed = await EnvelopeWriter.PackSignedAsync(new PackSignedParameters(EmptyMessage(), new[] { signer.PrivateJwk.ToJwsSigner() }));
        var timeout = new TaskCanceledException("the resolver's own request timed out");

        var act = () => EnvelopeReader.UnpackAsync(packed,
            new KeyOperationResolver(new DictionarySecretsLookup(Array.Empty<Jwk>()), null, _crypto),
            senderLookup: null,
            signerLookup: (_, _) => ValueTask.FromException<Jwk?>(timeout),
            _crypto,
            ct: CancellationToken.None);

        (await act.Should().ThrowExactlyAsync<MalformedMessageException>()).Which.InnerException.Should().BeSameAs(timeout);
    }

    [Fact]
    public async Task A_signer_lookup_cancelled_by_the_caller_surfaces_as_cancellation()
    {
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var packed = await EnvelopeWriter.PackSignedAsync(new PackSignedParameters(EmptyMessage(), new[] { signer.PrivateJwk.ToJwsSigner() }));
        using var cts = new CancellationTokenSource();

        var act = () => EnvelopeReader.UnpackAsync(packed,
            new KeyOperationResolver(new DictionarySecretsLookup(Array.Empty<Jwk>()), null, _crypto),
            senderLookup: null,
            signerLookup: (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return ValueTask.FromResult<Jwk?>(signer.PublicJwk);
            },
            _crypto,
            ct: cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task Typed_DidComm_failures_from_the_signer_lookup_pass_through_the_guard_untouched()
    {
        // Issue #58, the other half of the contract. The catch-all excludes the whole DidCommException
        // hierarchy rather than a hand-listed set, because on the built-in NetDidKeyService the signer
        // lookup IS the DID-resolution path: a DidResolutionException must stay a resolution failure
        // with its Did/Reason intact, not be flattened into "Malformed JWS." This guards against the
        // filter being narrowed to `is not MalformedMessageException` later, which would silently
        // relabel every resolution failure on the signed path.
        var signer = TestKeyMaterial.Generate(KeyType.Ed25519, "did:example:alice#k");
        var packed = await EnvelopeWriter.PackSignedAsync(new PackSignedParameters(EmptyMessage(), new[] { signer.PrivateJwk.ToJwsSigner() }));

        Action act = () => EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(Array.Empty<Jwk>()),
            senderLookup: null,
            signerLookup: _ => throw new DidResolutionException("did:example:alice", "resolver is unreachable"),
            _crypto);

        act.Should().Throw<DidResolutionException>().Which.Did.Should().Be("did:example:alice");
    }

    [Fact]
    public async Task AnonymousSender_reflects_the_outermost_encrypt_layer_not_accumulation()
    {
        // Issue #23 — characterization / defense-in-depth (NOT a regression guard: the #17 gate already
        // rejects the only shapes where the old OR-accumulation would have differed, so this passes on
        // main too). It pins the documented contract: for anoncrypt(authcrypt(...)) the OUTERMOST encrypt
        // layer is anoncrypt, so AnonymousSender is true even though the inner authcrypt authenticates
        // the sender — the flag now reads from the outermost layer rather than OR-accumulating.
        var alice = TestKeyMaterial.Generate(KeyType.X25519, "did:example:alice#x");
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");

        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: alice.PrivateJwk.ToEcdhKey(_crypto), Skid: alice.PublicJwk.Kid, ProtectSender: true), _crypto);

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(new[] { bob.PrivateJwk }),
            senderLookup: new DictionarySenderKeyLookup(new[] { alice.PublicJwk }),
            signerLookup: null, _crypto);

        unpacked.AnonymousSender.Should().BeTrue();             // outermost layer is anoncrypt
        unpacked.Authenticated.Should().BeTrue();               // inner authcrypt bound the sender
        unpacked.SenderKid.Should().Be(alice.PublicJwk.Kid);
    }

    [Theory]
    [InlineData(KeyType.X25519)]
    [InlineData(KeyType.P256)]
    [InlineData(KeyType.P384)]
    [InlineData(KeyType.P521)]
    public async Task Unheld_recipient_on_every_curve_fails_uniformly_via_the_decoy_path(KeyType keyType)
    {
        // PR #46 review, point 2: the reader always drives ParseAsync — with a throwaway X25519 decoy
        // handle when NO recipient key is held — and the parser substitutes its own work-curve decoy.
        // So an unheld envelope on ANY agreement curve (notably the NIST curves, where our decoy curve
        // differs from the envelope's work curve) fails with the SAME uniform CryptoException as a
        // held-but-wrong-key envelope. This verifies the EC decoy path end-to-end from our side, not just
        // the X25519 case the other tests cover.
        var bob = TestKeyMaterial.Generate(keyType, "did:example:bob#enc");
        // anoncrypt (ECDH-ES) — A256GCM is legal here (FR-ENC-09 only pins authcrypt), and the curve under
        // test is the recipient's, carried by the ephemeral epk the parser keys its work-curve decoy off.
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256GCM"), _crypto);

        // Hold NO recipient key: the agent cannot decrypt, so the decoy path must run and fail uniformly.
        Action act = () => EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(Array.Empty<Jwk>()), senderLookup: null, signerLookup: null, _crypto);

        act.Should().Throw<CryptoException>();
    }

    [Theory]
    [InlineData(typeof(KeyNotFoundException))]
    [InlineData(typeof(System.Security.Cryptography.CryptographicException))]
    public async Task Opaque_recipient_handle_fault_maps_to_uniform_CryptoException(Type faultType)
    {
        // Adversarial regression (issue #45 review, Finding 1): an opaque (keystore/HSM) recipient handle
        // can fault in ways the in-process decoy path never can — a KeyNotFoundException when the kid is
        // rotated out between selection and derive, or an enclave CryptographicException. UnpackAsync MUST
        // fold these into the SAME uniform CryptoException as any decrypt failure, so no raw exception
        // escapes the FR-API-07 contract and the held path leaks no possession oracle by exception type.
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256GCM"), _crypto);

        var fault = (Exception)Activator.CreateInstance(faultType)!;
        var faulting = new FaultingOpaqueResolver(bob.PublicJwk, fault);

        Action act = () => EnvelopeReaderTestRunner.Unpack(packed, faulting, senderLookup: null, signerLookup: null, _crypto);

        act.Should().Throw<CryptoException>();
    }

    public static TheoryData<string, string> EnvelopesByHeldKeyFault()
    {
        var data = new TheoryData<string, string>();
        foreach (var envelope in new[] { "well-formed", "apu-not-base64url", "crit" })
        {
            foreach (var stage in new[] { "lookup", "curve", "derive" })
                data.Add(envelope, stage);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(EnvelopesByHeldKeyFault))]
    public async Task A_held_keys_fault_gives_the_exception_a_stranger_gets_for_the_same_envelope(string envelope, string stage)
    {
        // PR #148 review round 2: only a holder reaches its key's lookup, curve and key agreement, so a
        // fault in any of them must end the unpack exactly as for a receiver without the key, the
        // parser's own rejection of a malformed envelope included. A lookup or curve fault used to end
        // it before the parser checked the rest of the envelope.
        var bob = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#x");
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256GCM"), _crypto);
        packed = envelope switch
        {
            "well-formed" => packed,
            "apu-not-base64url" => WithProtectedHeaderMember(packed, "apu", "not base64url!"),
            "crit" => WithProtectedHeaderMember(packed, "crit", new System.Text.Json.Nodes.JsonArray("exp")),
            _ => throw new ArgumentOutOfRangeException(nameof(envelope)),
        };
        var fault = new InvalidOperationException("the key store is in a state it cannot do this in");

        var stranger = Failure(() => EnvelopeReaderTestRunner.Unpack(packed,
            new DictionarySecretsLookup(Array.Empty<Jwk>()), senderLookup: null, signerLookup: null, _crypto));
        var held = Failure(() => EnvelopeReaderTestRunner.Unpack(packed,
            new FaultingOpaqueResolver(bob.PublicJwk, fault, stage), senderLookup: null, signerLookup: null, _crypto));

        stranger.Should().BeOfType(envelope == "well-formed" ? typeof(CryptoException) : typeof(MalformedMessageException));
        held.GetType().Should().Be(stranger.GetType());
        held.Message.Should().Be(stranger.Message);
        if (envelope == "well-formed")
            held.InnerException.Should().BeSameAs(fault, "the key's fault stays readable for diagnosis");
    }

    public static TheoryData<KeyType, bool, bool> CurvesByLaterCurveRead()
    {
        var data = new TheoryData<KeyType, bool, bool>();
        foreach (var keyType in new[] { KeyType.X25519, KeyType.P256, KeyType.P384, KeyType.P521 })
        {
            foreach (var authcrypt in new[] { false, true })
            {
                data.Add(keyType, authcrypt, false);
                data.Add(keyType, authcrypt, true);
            }
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(CurvesByLaterCurveRead))]
    public async Task A_held_handles_curve_is_read_once_so_a_later_failure_or_change_does_not_matter(KeyType keyType, bool authcrypt, bool laterReadsThrow)
    {
        // The parser chooses the key by the first read of its curve and reads it again to check the
        // epk and an authcrypt sender's key, and in an authcrypt's second parse. A handle whose curve
        // later fails or changes used to fail those checks with a curve-mismatch message no stranger
        // gets, on the NIST curves (PR #148 review round 2, adversarial pass). Read once, the key works.
        var bob = TestKeyMaterial.Generate(keyType, "did:example:bob#k");
        var alice = TestKeyMaterial.Generate(keyType, "did:example:alice#k");
        var packed = await EnvelopeWriter.PackEncryptedAsync(authcrypt
            ? new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256CBC-HS512",
                SenderKey: alice.PrivateJwk.ToEcdhKey(_crypto), Skid: alice.PublicJwk.Kid)
            : new PackEncryptedParameters(EmptyMessage(), new[] { bob.PublicJwk }, "A256GCM"), _crypto);
        var handle = new CurveAfterFirstReadKey(bob.PrivateJwk.ToEcdhKey(_crypto), laterReadsThrow ? null : "X25519");

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed, new SingleHandleResolver(bob.PublicJwk.Kid!, handle),
            senderLookup: authcrypt ? new DictionarySenderKeyLookup(new[] { alice.PublicJwk }) : null, signerLookup: null, _crypto);

        unpacked.Authenticated.Should().Be(authcrypt);
        handle.Reads.Should().Be(1);
    }

    [Theory]
    [InlineData("well-formed", "works")]
    [InlineData("well-formed", "lookup-fails")]
    [InlineData("well-formed", "cannot-agree")]
    [InlineData("apu-not-base64url", "works")]
    [InlineData("apu-not-base64url", "lookup-fails")]
    public async Task When_the_first_held_kids_lookup_fails_the_next_held_kid_the_message_names_is_used(string envelope, string secondKey)
    {
        // The message names two keys the receiver holds. When the store cannot hand over the first one's
        // key, unpack goes on to the second, as it does for a first key that cannot agree, and ends as a
        // receiver without the first key does (PR #148 review round 2, decided by the owner).
        var k1 = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#k1");
        var k2 = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#k2");
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { k1.PublicJwk, k2.PublicJwk }, "A256GCM"), _crypto);
        if (envelope == "apu-not-base64url")
            packed = WithProtectedHeaderMember(packed, "apu", "not base64url!");
        var k1Fault = new InvalidOperationException("the store's backend for k1 is down");
        var k2Fault = new InvalidOperationException("the store's backend for k2 is down");
        Func<Task<DpEnc.IEcdhKey?>> k2Lookup = secondKey switch
        {
            "works" => () => Task.FromResult<DpEnc.IEcdhKey?>(k2.PrivateJwk.ToEcdhKey(_crypto)),
            "lookup-fails" => () => Task.FromException<DpEnc.IEcdhKey?>(k2Fault),
            "cannot-agree" => () => Task.FromResult<DpEnc.IEcdhKey?>(null),
            _ => throw new ArgumentOutOfRangeException(nameof(secondKey)),
        };
        var holder = new LookupResolver(new Dictionary<string, Func<Task<DpEnc.IEcdhKey?>>>
        {
            [k1.PublicJwk.Kid!] = () => Task.FromException<DpEnc.IEcdhKey?>(k1Fault),
            [k2.PublicJwk.Kid!] = k2Lookup,
        });
        var withoutK1 = new LookupResolver(new Dictionary<string, Func<Task<DpEnc.IEcdhKey?>>>
        {
            [k2.PublicJwk.Kid!] = k2Lookup,
        });

        UnpackResult Unpack(ISecretsResolver secrets)
            => EnvelopeReaderTestRunner.Unpack(packed, secrets, senderLookup: null, signerLookup: null, _crypto);

        if (envelope == "well-formed" && secondKey == "works")
        {
            Unpack(holder).RecipientKid.Should().Be(k2.PublicJwk.Kid);
            Unpack(withoutK1).RecipientKid.Should().Be(k2.PublicJwk.Kid);
            holder.Lookups.Should().Equal(k1.PublicJwk.Kid, k2.PublicJwk.Kid);
            return;
        }
        var stranger = Failure(() => Unpack(withoutK1));
        var held = Failure(() => Unpack(holder));
        held.GetType().Should().Be(stranger.GetType());
        held.Message.Should().Be(stranger.Message);
        if (envelope == "well-formed")
            held.InnerException.Should().BeSameAs(k1Fault, "the first failed lookup stays readable for diagnosis");
        else
            held.Should().BeOfType<MalformedMessageException>();
    }

    [Theory]
    [InlineData("fails-once")]   // k1's first lookup fails, and a second one would hand over its key
    [InlineData("always-fails")] // every lookup of k1 fails
    [InlineData("cannot-agree")] // k1 is held but its key cannot agree (a null handle)
    public async Task A_held_kid_the_message_names_twice_is_looked_up_once(string k1Lookup)
    {
        // The recipient list is the sender's, so it can name a kid more than once. Each distinct held kid
        // is looked up once, in the list's order: a repeat of a kid already looked up costs no second call to
        // the store (PR #148 review round 3). The parser still sees every entry.
        var k1 = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#k1");
        var k2 = TestKeyMaterial.Generate(KeyType.X25519, "did:example:bob#k2");
        var packed = await EnvelopeWriter.PackEncryptedAsync(
            new PackEncryptedParameters(EmptyMessage(), new[] { k1.PublicJwk, k1.PublicJwk, k2.PublicJwk }, "A256GCM"), _crypto);
        var k1Lookups = 0;
        var k2Handle = new CountingEcdhKey(k2.PrivateJwk.ToEcdhKey(_crypto));
        var holder = new LookupResolver(new Dictionary<string, Func<Task<DpEnc.IEcdhKey?>>>
        {
            [k1.PublicJwk.Kid!] = () => (k1Lookup, ++k1Lookups) switch
            {
                ("cannot-agree", _) => Task.FromResult<DpEnc.IEcdhKey?>(null),
                ("fails-once", > 1) => Task.FromResult<DpEnc.IEcdhKey?>(k1.PrivateJwk.ToEcdhKey(_crypto)),
                _ => Task.FromException<DpEnc.IEcdhKey?>(new InvalidOperationException("the store's backend for k1 is down")),
            },
            [k2.PublicJwk.Kid!] = () => Task.FromResult<DpEnc.IEcdhKey?>(k2Handle),
        });

        var unpacked = EnvelopeReaderTestRunner.Unpack(packed, holder, senderLookup: null, signerLookup: null, _crypto);

        holder.Lookups.Should().Equal(k1.PublicJwk.Kid, k2.PublicJwk.Kid);
        k2Handle.Derives.Should().Be(1);
        unpacked.RecipientKid.Should().Be(k2.PublicJwk.Kid);
        unpacked.AllRecipientKids.Should().Equal(k1.PublicJwk.Kid, k1.PublicJwk.Kid, k2.PublicJwk.Kid);
    }

    private static Exception Failure(Action unpack)
    {
        try
        {
            unpack();
        }
        catch (Exception ex)
        {
            return ex;
        }
        throw new InvalidOperationException("The unpack was expected to fail.");
    }

    private static string WithProtectedHeaderMember(string packed, string name, System.Text.Json.Nodes.JsonNode value)
    {
        var jwe = System.Text.Json.Nodes.JsonNode.Parse(packed)!.AsObject();
        var header = System.Text.Json.Nodes.JsonNode.Parse(
            System.Buffers.Text.Base64Url.DecodeFromChars(jwe["protected"]!.GetValue<string>()))!.AsObject();
        header[name] = value;
        jwe["protected"] = System.Buffers.Text.Base64Url.EncodeToString(Encoding.UTF8.GetBytes(header.ToJsonString()));
        return jwe.ToJsonString();
    }

    // Reports the recipient kid as held and returns a key-agreement handle whose derive throws — modelling
    // a keystore key that vanishes (or an enclave that errors) between selection and the ECDH operation.
    // With a stage of "lookup" the handle's lookup itself throws, and with "curve" reading its curve does.
    private sealed class FaultingOpaqueResolver : ISecretsResolver, IOpaqueKeyResolver
    {
        private readonly Jwk _publicJwk;
        private readonly Exception _fault;
        private readonly string _stage;
        public FaultingOpaqueResolver(Jwk publicJwk, Exception fault, string stage = "derive") { _publicJwk = publicJwk; _fault = fault; _stage = stage; }

        public Task<Jwk?> FindAsync(string kid, CancellationToken ct = default)
            => Task.FromResult<Jwk?>(kid == _publicJwk.Kid ? _publicJwk : null);
        public Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(kids.Where(k => k == _publicJwk.Kid).ToArray());
        public Task<ISigner?> ResolveSignerAsync(string kid, CancellationToken ct = default)
            => Task.FromResult<ISigner?>(null);
        public Task<DpEnc.IEcdhKey?> ResolveKeyAgreementAsync(string kid, CancellationToken ct = default)
            => _stage == "lookup"
                ? Task.FromException<DpEnc.IEcdhKey?>(_fault)
                : Task.FromResult<DpEnc.IEcdhKey?>(new ThrowingEcdhKey(_publicJwk.Crv!, _fault, curveThrows: _stage == "curve"));
    }

    // Reports one held kid, whose key-agreement handle is the given one.
    private sealed class SingleHandleResolver : ISecretsResolver, IOpaqueKeyResolver
    {
        private readonly string _kid;
        private readonly DpEnc.IEcdhKey _handle;
        public SingleHandleResolver(string kid, DpEnc.IEcdhKey handle) { _kid = kid; _handle = handle; }

        public Task<Jwk?> FindAsync(string kid, CancellationToken ct = default) => Task.FromResult<Jwk?>(null);
        public Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(kids.Where(k => k == _kid).ToArray());
        public Task<ISigner?> ResolveSignerAsync(string kid, CancellationToken ct = default) => Task.FromResult<ISigner?>(null);
        public Task<DpEnc.IEcdhKey?> ResolveKeyAgreementAsync(string kid, CancellationToken ct = default)
            => Task.FromResult<DpEnc.IEcdhKey?>(kid == _kid ? _handle : null);
    }

    // Reports every kid in its table as held; each key-agreement lookup runs that kid's entry. Records the
    // kids looked up, in order.
    private sealed class LookupResolver : ISecretsResolver, IOpaqueKeyResolver
    {
        private readonly IReadOnlyDictionary<string, Func<Task<DpEnc.IEcdhKey?>>> _lookups;
        private readonly List<string> _looked = new();
        public LookupResolver(IReadOnlyDictionary<string, Func<Task<DpEnc.IEcdhKey?>>> lookups) => _lookups = lookups;

        public IReadOnlyList<string> Lookups => _looked;
        public Task<Jwk?> FindAsync(string kid, CancellationToken ct = default) => Task.FromResult<Jwk?>(null);
        public Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(kids.Where(_lookups.ContainsKey).ToArray());
        public Task<ISigner?> ResolveSignerAsync(string kid, CancellationToken ct = default) => Task.FromResult<ISigner?>(null);
        public Task<DpEnc.IEcdhKey?> ResolveKeyAgreementAsync(string kid, CancellationToken ct = default)
        {
            _looked.Add(kid);
            return _lookups.TryGetValue(kid, out var lookup) ? lookup() : Task.FromResult<DpEnc.IEcdhKey?>(null);
        }
    }

    // A working handle that counts its key agreements.
    private sealed class CountingEcdhKey : DpEnc.IEcdhKey
    {
        private readonly DpEnc.IEcdhKey _inner;
        private int _derives;
        public CountingEcdhKey(DpEnc.IEcdhKey inner) => _inner = inner;
        public int Derives => _derives;
        public string Crv => _inner.Crv;
        public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _derives);
            return _inner.DeriveAsync(peerPublicKey, ct);
        }
    }

    // A handle whose curve is right on the first read; after it, each read throws (later is null) or
    // reports later. Its key agreement always works.
    private sealed class CurveAfterFirstReadKey : DpEnc.IEcdhKey
    {
        private readonly DpEnc.IEcdhKey _inner;
        private readonly string? _later;
        private int _reads;
        public CurveAfterFirstReadKey(DpEnc.IEcdhKey inner, string? later) { _inner = inner; _later = later; }
        public int Reads => _reads;
        public string Crv => ++_reads == 1 ? _inner.Crv : _later ?? throw new InvalidOperationException("the handle lost its session");
        public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
            => _inner.DeriveAsync(peerPublicKey, ct);
    }

    private sealed class ThrowingEcdhKey : DpEnc.IEcdhKey
    {
        private readonly Exception _fault;
        private readonly string _crv;
        private readonly bool _curveThrows;
        public ThrowingEcdhKey(string crv, Exception fault, bool curveThrows = false) { _crv = crv; _fault = fault; _curveThrows = curveThrows; }
        public string Crv => _curveThrows ? throw _fault : _crv;
        public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
            => throw _fault;
    }
}
