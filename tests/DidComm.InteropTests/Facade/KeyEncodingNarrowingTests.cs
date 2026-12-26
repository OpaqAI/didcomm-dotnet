using System.Text;
using System.Text.Json.Nodes;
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
using DpBase64Url = DataProofsDotnet.Jose.Base64Url;
using DpEnc = DataProofsDotnet.Jose.Encryption;
using DpJwkConversion = DataProofsDotnet.Jose.JwkConversion;
using JoseCryptoProvider = DataProofsDotnet.Jose.JoseCryptoProvider;

namespace DidComm.InteropTests.Facade;

/// <summary>
/// Badly encoded keys in a received message (#146). An EC JWK coordinate shorter than the curve's
/// width (its leading zero byte dropped) is refused since DataProofsDotnet 3.0.0 and NetCrypto 2.0.0;
/// the previous floors accepted it. An Ed25519 or X25519 <c>x</c> that is not 32 bytes was already
/// refused, as <see cref="MalformedMessageException"/>, and still is. Each place a key enters a
/// received message is tested on its own, at <see cref="DidCommClient.UnpackAsync"/>, next to a
/// well-formed control (lesson L-048): the JWS signer's key and the authcrypt sender's key, both read
/// from the sender's DID document, and the JWE's ephemeral key (<c>epk</c>), read from the message.
/// </summary>
/// <remarks>
/// The sender always packs with a correct document. Only the receiver's view of the sender's document
/// carries the badly encoded key, which names the same public key. So the previous floors, which read
/// the short coordinate as the same number, opened the short-coordinate messages.
/// </remarks>
public sealed class KeyEncodingNarrowingTests
{
    private const string Alice = "did:example:alice";
    private const string Bob = "did:example:bob";
    private const string AliceSign = Alice + "#sign";
    private const string AliceAgree = Alice + "#agree";
    private const string BobAgree = Bob + "#agree";

    // ── The JWS signer's key ────────────────────────────────────────────────────────────────────

    [Fact]
    public async Task A_signed_message_verifies_when_the_signers_P256_key_is_published_at_full_width()
    {
        using var signing = P256WithLeadingZeroX();
        var (packed, receiver) = await SignedAsync(signing, PublicJwk(signing, AliceSign));

        (await receiver.UnpackAsync(packed)).NonRepudiation.Should().BeTrue();
    }

    [Fact]
    public async Task A_signed_message_is_refused_when_the_signers_P256_key_has_a_short_x_coordinate()
    {
        using var signing = P256WithLeadingZeroX();
        var (packed, receiver) = await SignedAsync(signing, WithShortX(PublicJwk(signing, AliceSign)));

        var act = async () => await receiver.UnpackAsync(packed);

        await act.Should().ThrowExactlyAsync<CryptoException>();
    }

    [Fact]
    public async Task A_signed_message_is_refused_when_the_signers_Ed25519_x_is_not_32_bytes()
    {
        using var signing = new DefaultKeyGenerator().Generate(KeyType.Ed25519);
        var (packed, receiver) = await SignedAsync(signing, WithOneMoreXByte(PublicJwk(signing, AliceSign)));

        var act = async () => await receiver.UnpackAsync(packed);

        await act.Should().ThrowExactlyAsync<MalformedMessageException>();
    }

    // ── The authcrypt sender's key ──────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_authcrypt_message_opens_when_the_senders_P256_key_is_published_at_full_width()
    {
        using var aliceAgreement = P256WithLeadingZeroX();
        using var bobAgreement = new DefaultKeyGenerator().Generate(KeyType.P256);
        var (packed, receiver) = await AuthcryptAsync(aliceAgreement, bobAgreement, PublicJwk(aliceAgreement, AliceAgree));

        (await receiver.UnpackAsync(packed)).Authenticated.Should().BeTrue();
    }

    [Fact]
    public async Task An_authcrypt_message_is_refused_when_the_senders_P256_key_has_a_short_x_coordinate()
    {
        using var aliceAgreement = P256WithLeadingZeroX();
        using var bobAgreement = new DefaultKeyGenerator().Generate(KeyType.P256);
        var (packed, receiver) = await AuthcryptAsync(aliceAgreement, bobAgreement, WithShortX(PublicJwk(aliceAgreement, AliceAgree)));

        var act = async () => await receiver.UnpackAsync(packed);

        await act.Should().ThrowExactlyAsync<CryptoException>();
    }

    [Fact]
    public async Task An_authcrypt_message_is_refused_when_the_senders_X25519_x_is_not_32_bytes()
    {
        var keyGen = new DefaultKeyGenerator();
        using var aliceAgreement = keyGen.Generate(KeyType.X25519);
        using var bobAgreement = keyGen.Generate(KeyType.X25519);
        var (packed, receiver) = await AuthcryptAsync(aliceAgreement, bobAgreement, WithOneMoreXByte(PublicJwk(aliceAgreement, AliceAgree)));

        var act = async () => await receiver.UnpackAsync(packed);

        await act.Should().ThrowExactlyAsync<MalformedMessageException>();
    }

    // ── The JWE's ephemeral key ─────────────────────────────────────────────────────────────────

    [Fact]
    public async Task An_epk_with_a_short_P256_x_coordinate_is_refused_before_any_key_agreement()
    {
        // Rewriting epk changes the protected header, so the message can never decrypt either way.
        // What changed is where it stops: the previous floor read the short coordinate as the same
        // point, ran the key agreement and then failed the tag check; this one refuses the epk itself.
        using var bobAgreement = new DefaultKeyGenerator().Generate(KeyType.P256);
        var receiver = new CountingAgreementResolver(DpJwkConversion.ToPrivateJwk(bobAgreement, BobAgree));
        var client = Client(receiver, Docs(bobAgreement: PublicJwk(bobAgreement, BobAgree)));
        using var epk = P256WithLeadingZeroX();
        var packed = (await client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }))).Message;
        var hostile = WithEpk(packed, PublicJwk(epk, "epk"), shorten: true);

        var act = async () => await client.UnpackAsync(hostile);

        await act.Should().ThrowExactlyAsync<CryptoException>();
        receiver.Derives.Should().Be(0);
    }

    [Fact]
    public async Task An_epk_rewritten_at_full_width_still_reaches_the_key_agreement()
    {
        // Control for the test above: the same epk point written at full width stays readable, so the
        // key agreement runs and only the tag check fails.
        using var bobAgreement = new DefaultKeyGenerator().Generate(KeyType.P256);
        var receiver = new CountingAgreementResolver(DpJwkConversion.ToPrivateJwk(bobAgreement, BobAgree));
        var client = Client(receiver, Docs(bobAgreement: PublicJwk(bobAgreement, BobAgree)));
        using var epk = P256WithLeadingZeroX();
        var packed = (await client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }))).Message;
        var rewritten = WithEpk(packed, PublicJwk(epk, "epk"), shorten: false);

        var act = async () => await client.UnpackAsync(rewritten);

        await act.Should().ThrowExactlyAsync<CryptoException>();
        receiver.Derives.Should().BeGreaterThan(0);
    }

    [Fact]
    public async Task An_epk_whose_X25519_x_is_not_32_bytes_is_refused_before_any_key_agreement()
    {
        var keyGen = new DefaultKeyGenerator();
        using var bobAgreement = keyGen.Generate(KeyType.X25519);
        var receiver = new CountingAgreementResolver(DpJwkConversion.ToPrivateJwk(bobAgreement, BobAgree));
        var client = Client(receiver, Docs(bobAgreement: PublicJwk(bobAgreement, BobAgree)));
        using var epk = keyGen.Generate(KeyType.X25519);
        var packed = (await client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }))).Message;
        var hostile = WithX25519Epk(packed, [.. epk.PublicKey.ToArray(), 0]);

        var act = async () => await client.UnpackAsync(hostile);

        await act.Should().ThrowExactlyAsync<MalformedMessageException>();
        receiver.Derives.Should().Be(0);
    }

    [Fact]
    public async Task An_X25519_epk_rewritten_at_32_bytes_still_reaches_the_key_agreement()
    {
        // Control for the test above: another 32-byte X25519 key in the epk is readable, so the key
        // agreement runs and only the tag check fails.
        var keyGen = new DefaultKeyGenerator();
        using var bobAgreement = keyGen.Generate(KeyType.X25519);
        var receiver = new CountingAgreementResolver(DpJwkConversion.ToPrivateJwk(bobAgreement, BobAgree));
        var client = Client(receiver, Docs(bobAgreement: PublicJwk(bobAgreement, BobAgree)));
        using var epk = keyGen.Generate(KeyType.X25519);
        var packed = (await client.PackEncryptedAsync(NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }))).Message;
        var rewritten = WithX25519Epk(packed, epk.PublicKey.ToArray());

        var act = async () => await client.UnpackAsync(rewritten);

        await act.Should().ThrowExactlyAsync<CryptoException>();
        receiver.Derives.Should().BeGreaterThan(0);
    }

    // ── Helpers ─────────────────────────────────────────────────────────────────────────────────

    private static async Task<(string Packed, DidCommClient Receiver)> SignedAsync(KeyPair signing, Jwk receiversViewOfSigningKey)
    {
        var sender = Client(new InMemorySecretsResolver(new[] { DpJwkConversion.ToPrivateJwk(signing, AliceSign) }),
            Docs(aliceSigning: PublicJwk(signing, AliceSign)));
        var packed = await sender.PackSignedAsync(NewMessage(), Alice);
        var receiver = Client(new InMemorySecretsResolver(), Docs(aliceSigning: receiversViewOfSigningKey));
        return (packed, receiver);
    }

    private static async Task<(string Packed, DidCommClient Receiver)> AuthcryptAsync(
        KeyPair aliceAgreement, KeyPair bobAgreement, Jwk receiversViewOfAliceAgreement)
    {
        var bobPublic = PublicJwk(bobAgreement, BobAgree);
        var sender = Client(new InMemorySecretsResolver(new[] { DpJwkConversion.ToPrivateJwk(aliceAgreement, AliceAgree) }),
            Docs(aliceAgreement: PublicJwk(aliceAgreement, AliceAgree), bobAgreement: bobPublic));
        var packed = (await sender.PackEncryptedAsync(
            NewMessage(), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice))).Message;
        var receiver = Client(new InMemorySecretsResolver(new[] { DpJwkConversion.ToPrivateJwk(bobAgreement, BobAgree) }),
            Docs(aliceAgreement: receiversViewOfAliceAgreement, bobAgreement: bobPublic));
        return (packed, receiver);
    }

    private static JsonObject ProtectedHeader(string packed)
    {
        var jwe = JsonNode.Parse(packed)!.AsObject();
        return JsonNode.Parse(Encoding.UTF8.GetString(DpBase64Url.Decode(jwe["protected"]!.GetValue<string>())))!.AsObject();
    }

    /// <summary>
    /// Put <paramref name="epk"/> (a P-256 point whose x starts with a zero byte) in the JWE's protected
    /// header, with x either shortened by that byte or at full width.
    /// </summary>
    private static string WithEpk(string packed, Jwk epk, bool shorten)
    {
        var jwe = JsonNode.Parse(packed)!.AsObject();
        var header = ProtectedHeader(packed);
        header["epk"]!["crv"]!.GetValue<string>().Should().Be("P-256");
        var x = DpBase64Url.Decode(epk.X!);
        x.Should().HaveCount(32);
        x[0].Should().Be(0);
        header["epk"]!["x"] = DpBase64Url.Encode(shorten ? x.AsSpan(1) : x);
        header["epk"]!["y"] = epk.Y;
        jwe["protected"] = DpBase64Url.Encode(Encoding.UTF8.GetBytes(header.ToJsonString()));
        return jwe.ToJsonString();
    }

    /// <summary>Put an X25519 epk whose <c>x</c> is <paramref name="x"/> in the JWE's protected header.</summary>
    private static string WithX25519Epk(string packed, byte[] x)
    {
        var jwe = JsonNode.Parse(packed)!.AsObject();
        var header = ProtectedHeader(packed);
        header["epk"]!["crv"]!.GetValue<string>().Should().Be("X25519");
        header["epk"]!["x"] = DpBase64Url.Encode(x);
        jwe["protected"] = DpBase64Url.Encode(Encoding.UTF8.GetBytes(header.ToJsonString()));
        return jwe.ToJsonString();
    }

    private static KeyPair P256WithLeadingZeroX()
    {
        var keyGen = new DefaultKeyGenerator();
        for (var attempt = 0; attempt < 100_000; attempt++)
        {
            var pair = keyGen.Generate(KeyType.P256);
            if (DpBase64Url.Decode(PublicJwk(pair, "probe").X!)[0] == 0)
                return pair;
            pair.Dispose();
        }

        throw new InvalidOperationException("No P-256 key with a leading zero x byte in 100,000 keys.");
    }

    private static Jwk PublicJwk(KeyPair pair, string kid)
    {
        var full = DpJwkConversion.ToPrivateJwk(pair, kid);
        return new Jwk { Kty = full.Kty, Crv = full.Crv, X = full.X, Y = full.Y, Kid = kid };
    }

    private static Jwk WithShortX(Jwk jwk)
    {
        var x = DpBase64Url.Decode(jwk.X!);
        x[0].Should().Be(0);
        return new Jwk { Kty = jwk.Kty, Crv = jwk.Crv, X = DpBase64Url.Encode(x.AsSpan(1)), Y = jwk.Y, Kid = jwk.Kid };
    }

    private static Jwk WithOneMoreXByte(Jwk jwk)
    {
        var x = DpBase64Url.Decode(jwk.X!);
        x.Should().HaveCount(32);
        return new Jwk { Kty = jwk.Kty, Crv = jwk.Crv, X = DpBase64Url.Encode([.. x, 0]), Kid = jwk.Kid };
    }

    private static Message NewMessage() => new MessageBuilder()
        .WithType("https://didcomm.org/basicmessage/2.0/message")
        .WithFrom(Alice)
        .WithTo(Bob)
        .WithBody(new JsonObject { ["content"] = "hello" })
        .Build();

    private static DidCommClient Client(ISecretsResolver secrets, IReadOnlyDictionary<string, DidDocument> docs)
        => new(secrets, new NetDidKeyService(new FixtureDidResolver(docs)), new DidCommOptions());

    /// <summary>Alice's and Bob's documents. Keys not given are fresh Ed25519 / X25519 keys nobody holds.</summary>
    private static IReadOnlyDictionary<string, DidDocument> Docs(Jwk? aliceSigning = null, Jwk? aliceAgreement = null, Jwk? bobAgreement = null)
    {
        var keyGen = new DefaultKeyGenerator();
        Jwk Fresh(KeyType type, string kid) { using var pair = keyGen.Generate(type); return PublicJwk(pair, kid); }

        return new Dictionary<string, DidDocument>(StringComparer.Ordinal)
        {
            [Alice] = Document(Alice, aliceSigning ?? Fresh(KeyType.Ed25519, AliceSign), aliceAgreement ?? Fresh(KeyType.X25519, AliceAgree)),
            [Bob] = Document(Bob, Fresh(KeyType.Ed25519, Bob + "#sign"), bobAgreement ?? Fresh(KeyType.X25519, BobAgree)),
        };
    }

    private static DidDocument Document(string did, Jwk signing, Jwk agreement)
    {
        var json = new JsonObject
        {
            ["id"] = did,
            ["authentication"] = new JsonArray(signing.Kid),
            ["keyAgreement"] = new JsonArray(agreement.Kid),
            ["verificationMethod"] = new JsonArray(Method(did, signing), Method(did, agreement)),
        };
        return DidDocumentSerializer.Deserialize(json.ToJsonString())!;
    }

    private static JsonObject Method(string did, Jwk jwk)
    {
        var publicKeyJwk = new JsonObject { ["kty"] = jwk.Kty, ["crv"] = jwk.Crv, ["x"] = jwk.X };
        if (jwk.Y is not null)
            publicKeyJwk["y"] = jwk.Y;
        return new JsonObject { ["id"] = jwk.Kid, ["type"] = "JsonWebKey2020", ["controller"] = did, ["publicKeyJwk"] = publicKeyJwk };
    }

    /// <summary>Holds one private key-agreement JWK and counts the key agreements run with it.</summary>
    private sealed class CountingAgreementResolver : ISecretsResolver, IOpaqueKeyResolver
    {
        private readonly Jwk _private;
        private int _derives;

        public CountingAgreementResolver(Jwk privateJwk) => _private = privateJwk;

        public int Derives => Volatile.Read(ref _derives);

        public Task<Jwk?> FindAsync(string kid, CancellationToken ct = default)
            => Task.FromResult<Jwk?>(kid == _private.Kid ? _private : null);

        public Task<IReadOnlyList<string>> FindPresentAsync(IEnumerable<string> kids, CancellationToken ct = default)
            => Task.FromResult<IReadOnlyList<string>>(kids.Where(k => k == _private.Kid).ToArray());

        public Task<ISigner?> ResolveSignerAsync(string kid, CancellationToken ct = default) => Task.FromResult<ISigner?>(null);

        public Task<DpEnc.IEcdhKey?> ResolveKeyAgreementAsync(string kid, CancellationToken ct = default)
            => Task.FromResult<DpEnc.IEcdhKey?>(kid == _private.Kid
                ? new Counting(new DpEnc.RawEcdhKey(_private.Crv!, DpBase64Url.Decode(_private.D!), new JoseCryptoProvider()), this)
                : null);

        private sealed class Counting(DpEnc.IEcdhKey inner, CountingAgreementResolver owner) : DpEnc.IEcdhKey
        {
            public string Crv => inner.Crv;

            public ValueTask<byte[]> DeriveAsync(ReadOnlyMemory<byte> peerPublicKey, CancellationToken ct = default)
            {
                Interlocked.Increment(ref owner._derives);
                return inner.DeriveAsync(peerPublicKey, ct);
            }
        }
    }
}
