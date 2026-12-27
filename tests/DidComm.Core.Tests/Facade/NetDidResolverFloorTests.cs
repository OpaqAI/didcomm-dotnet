using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using DidComm.Exceptions;
using DidComm.Extensions.DependencyInjection;
using DidComm.Facade;
using DidComm.Messages;
using DidComm.TestSupport;
using AwesomeAssertions;
using Microsoft.Extensions.DependencyInjection;
using NetCrypto;
using Xunit;

namespace DidComm.Tests.Facade;

/// <summary>
/// What NetDid 5.0.0, the resolver <c>UseNetDidResolver()</c> registers, changes for a DidComm client
/// (#146): a did:key or did:peer:2 key written in a multibase other than base58-btc, and a did:peer:2
/// identifier that is not in its canonical form, no longer resolve, so a message cannot be packed to
/// them; nor does a did:peer:4 whose key has two member names that are equal ignoring case. The
/// base58-btc and canonical forms of the same DIDs are the controls. Also: the service provider
/// still builds with <see cref="ServiceProviderOptions.ValidateOnBuild"/> with the NetCrypto BBS
/// services NetDid 5.0.0 now registers.
/// </summary>
public sealed class NetDidResolverFloorTests
{
    private const byte X25519PubCodec0 = 0xec;
    private const byte Ed25519PubCodec0 = 0xed;

    [Fact]
    public void The_service_provider_still_builds_with_ValidateOnBuild_after_UseNetDidResolver()
    {
        var services = new ServiceCollection();
        services.AddDidComm(b =>
        {
            b.UseNetDidResolver();
            b.UseSecretsResolver(new InMemorySecretsResolver());
        });

        var act = () =>
        {
            using var sp = services.BuildServiceProvider(new ServiceProviderOptions { ValidateOnBuild = true, ValidateScopes = true });
            sp.GetRequiredService<DidCommClient>().Should().NotBeNull();
        };

        act.Should().NotThrow();
        // The services NetDid 5.0.0 adds, which didcomm does not use, are in the provider just validated.
        services.Select(d => d.ServiceType).Should().Contain(new[]
        {
            typeof(IBbsHolderBindingProvider), typeof(IBbsPseudonymCustody), typeof(IBbsHolderBindingCustody),
        });
    }

    [Fact]
    public async Task A_message_packs_to_a_did_key_written_in_base58btc()
    {
        using var key = new DefaultKeyGenerator().Generate(KeyType.X25519);

        var packed = await AnoncryptToAsync("did:key:z" + Base58Btc(Multicodec(X25519PubCodec0, key.PublicKey)));

        packed.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_did_key_written_in_base64url_no_longer_resolves()
    {
        // The same kind of key as the control above, written with multibase prefix 'u' (base64url)
        // instead of 'z'. NetDid 4 resolved it, as a second DID string for the same key.
        using var key = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var did = "did:key:u" + Base64Url(Multicodec(X25519PubCodec0, key.PublicKey));

        var act = async () => await AnoncryptToAsync(did);

        var refusal = (await act.Should().ThrowExactlyAsync<DidResolutionException>()).Which;
        refusal.Did.Should().Be(did);
        refusal.Reason.Should().Be("invalidDid");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_message_packs_to_a_did_peer_2_in_its_canonical_form(bool withService)
    {
        var peer = PeerElements.Generate();
        var did = withService
            ? "did:peer:2." + peer.Agreement + "." + peer.Signing + "." + peer.Service
            : "did:peer:2." + peer.Agreement + "." + peer.Signing;

        var packed = await AnoncryptToAsync(did);

        packed.Should().NotBeNullOrEmpty();
    }

    /// <summary>
    /// Each form below named the same document as a canonical did:peer:2 under NetDid 4, so one
    /// peer had several DID strings. (A padded service block is not here: '=' is not a DID
    /// character, so didcomm refuses that DID before it reaches the resolver.)
    /// </summary>
    [Theory]
    [InlineData("a trailing separator")]
    [InlineData("an empty element")]
    [InlineData("a separator other than a dot")]
    [InlineData("a key in base64url")]
    [InlineData("a service block with its unused bits set")]
    public async Task A_did_peer_2_not_in_its_canonical_form_no_longer_resolves(string defect)
    {
        var peer = PeerElements.Generate();
        var did = defect switch
        {
            "a trailing separator" => "did:peer:2." + peer.Agreement + "." + peer.Signing + ".",
            "an empty element" => "did:peer:2.." + peer.Agreement + "." + peer.Signing,
            "a separator other than a dot" => "did:peer:2x" + peer.Agreement + "." + peer.Signing,
            "a key in base64url" => "did:peer:2.Eu" + Base64Url(Multicodec(X25519PubCodec0, peer.AgreementKey)) + "." + peer.Signing,
            "a service block with its unused bits set" => "did:peer:2." + peer.Agreement + "." + peer.Signing + "." + WithLowBitFlipped(peer.Service),
            _ => throw new ArgumentOutOfRangeException(nameof(defect)),
        };

        var act = async () => await AnoncryptToAsync(did);

        var refusal = (await act.Should().ThrowExactlyAsync<DidResolutionException>()).Which;
        refusal.Did.Should().Be(did);
        refusal.Reason.Should().Be("invalidDid");
    }

    [Fact]
    public async Task A_message_packs_to_a_did_peer_4_whose_key_names_each_member_once()
    {
        using var key = new DefaultKeyGenerator().Generate(KeyType.X25519);
        var jwk = new JsonObject { ["kty"] = "OKP", ["crv"] = "X25519", ["x"] = Base64Url(key.PublicKey.ToArray()) };

        var packed = await AnoncryptToAsync(DidPeer4WithAgreementKey(jwk));

        packed.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task A_did_peer_4_whose_key_has_member_names_equal_ignoring_case_no_longer_resolves()
    {
        // "x" names one key and "X" another. A reader that compares member names exactly (RFC 7517)
        // sees the first; NetDid 4 read the second, so the document showed different keys to
        // different readers.
        var keyGen = new DefaultKeyGenerator();
        using var shown = keyGen.Generate(KeyType.X25519);
        using var hidden = keyGen.Generate(KeyType.X25519);
        var jwk = new JsonObject
        {
            ["kty"] = "OKP",
            ["crv"] = "X25519",
            ["x"] = Base64Url(shown.PublicKey.ToArray()),
            ["X"] = Base64Url(hidden.PublicKey.ToArray()),
        };
        var did = DidPeer4WithAgreementKey(jwk);

        var act = async () => await AnoncryptToAsync(did);

        var refusal = (await act.Should().ThrowExactlyAsync<DidResolutionException>()).Which;
        refusal.Did.Should().Be(did);
        refusal.Reason.Should().Be("notFound");
    }

    /// <summary>A did:peer:4 long form whose document has one key-agreement key, written as
    /// <paramref name="publicKeyJwk"/>.</summary>
    private static string DidPeer4WithAgreementKey(JsonObject publicKeyJwk)
    {
        var document = new JsonObject
        {
            ["@context"] = new JsonArray("https://www.w3.org/ns/did/v1", "https://w3id.org/security/suites/jws-2020/v1"),
            ["verificationMethod"] = new JsonArray(new JsonObject
            {
                ["id"] = "#agree",
                ["type"] = "JsonWebKey2020",
                ["publicKeyJwk"] = publicKeyJwk,
            }),
            ["keyAgreement"] = new JsonArray("#agree"),
        };

        // JSON multicodec (0x0200, as the varint 0x80 0x04), then base58-btc; the short form is the
        // SHA-256 multihash (0x12 0x20) of that string, also base58-btc.
        var longForm = "z" + Base58Btc([0x80, 0x04, .. Encoding.UTF8.GetBytes(document.ToJsonString())]);
        var shortForm = "z" + Base58Btc([0x12, 0x20, .. System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(longForm))]);
        return "did:peer:4" + shortForm + ":" + longForm;
    }

    /// <summary>The elements of one did:peer:2, each in its canonical form: an X25519 agreement key,
    /// an Ed25519 signing key and a DIDComm service block.</summary>
    private sealed record PeerElements(byte[] AgreementKey, string Agreement, string Signing, string Service)
    {
        // 71 bytes of JSON, so base64url leaves two unused bits in its last character.
        private const string ServiceJson = """{"t":"dm","s":{"uri":"https://example.com/didcomm","a":["didcomm/v2"]}}""";

        public static PeerElements Generate()
        {
            var keyGen = new DefaultKeyGenerator();
            using var agreement = keyGen.Generate(KeyType.X25519);
            using var signing = keyGen.Generate(KeyType.Ed25519);
            return new PeerElements(
                agreement.PublicKey.ToArray(),
                "Ez" + Base58Btc(Multicodec(X25519PubCodec0, agreement.PublicKey)),
                "Vz" + Base58Btc(Multicodec(Ed25519PubCodec0, signing.PublicKey)),
                "S" + Base64Url(Encoding.UTF8.GetBytes(ServiceJson)));
        }
    }

    private static async Task<string> AnoncryptToAsync(string recipientDid)
    {
        var services = new ServiceCollection();
        services.AddDidComm(b =>
        {
            b.UseNetDidResolver();
            b.UseSecretsResolver(new InMemorySecretsResolver());
        });
        using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<DidCommClient>();
        var message = new MessageBuilder()
            .WithType("https://didcomm.org/basicmessage/2.0/message")
            .WithTo(recipientDid)
            .WithBody(new JsonObject { ["content"] = "hello" })
            .Build();
        return (await client.PackEncryptedAsync(message, new PackEncryptedOptions(Recipients: new[] { recipientDid }))).Message;
    }

    /// <summary>The two-byte varint multicodec header (<c>codec 0x01</c>) followed by the key.</summary>
    private static byte[] Multicodec(byte codec, ReadOnlySpan<byte> key) => [codec, 0x01, .. key];

    private static string Base64Url(byte[] data)
        => Convert.ToBase64String(data).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    /// <summary>Sets the lowest bit of the last character's value: a bit base64url does not use there,
    /// so the decoded bytes are unchanged.</summary>
    private static string WithLowBitFlipped(string base64Url)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
        var last = alphabet.IndexOf(base64Url[^1]);
        return base64Url[..^1] + alphabet[last ^ 1];
    }

    private static string Base58Btc(byte[] data)
    {
        const string alphabet = "123456789ABCDEFGHJKLMNPQRSTUVWXYZabcdefghijkmnopqrstuvwxyz";
        var value = new BigInteger(data, isUnsigned: true, isBigEndian: true);
        var text = new StringBuilder();
        while (value > 0)
        {
            value = BigInteger.DivRem(value, 58, out var remainder);
            text.Insert(0, alphabet[(int)remainder]);
        }

        foreach (var b in data)
        {
            if (b != 0)
                break;
            text.Insert(0, '1');
        }

        return text.ToString();
    }
}
