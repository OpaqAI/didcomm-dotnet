using System.Text.Json.Nodes;
using DidComm.Exceptions;
using DidComm.Facade;
using DidComm.Messages;
using DidComm.Resolution;
using DidComm.Tests.Envelopes;
using AwesomeAssertions;
using Microsoft.IdentityModel.Tokens;
using NetCrypto;
using NetDid.Core;
using NetDid.Core.Model;
using Xunit;

namespace DidComm.Tests.Resolution;

/// <summary>
/// A DID document can publish a JWK that lacks a member its curve needs (an EC key without
/// <c>y</c>) or whose <c>kty</c> is not its curve's. No key can be read from such a method, so the
/// key service leaves it out, as it does a method on a curve the relationship cannot use, and the
/// message fails as one whose key the document does not publish: <see cref="CryptoException"/>.
/// Each case sits next to a control with the same key published whole (FR-API-07).
/// </summary>
/// <remarks>
/// Before, a P-256 key published without <c>y</c> was projected anyway and failed later, as
/// <see cref="MalformedMessageException"/> for the signer and the sender; on the <c>from_prior</c>
/// path its thumbprint threw a raw <c>MalformedJoseException</c> out of UnpackAsync
/// (see <c>FromPriorUnreadableSignerKeyTests</c>).
/// </remarks>
public sealed class IncompleteKeyJwkTests
{
    private const string Alice = "did:example:alice";
    private const string Bob = "did:example:bob";

    [Theory]
    [InlineData("no-y")]
    [InlineData("kty-okp")]
    [InlineData("whole")]
    public async Task A_signed_message_whose_signers_P256_key_is_published_incomplete_is_refused_as_a_key_the_document_does_not_publish(string form)
    {
        var signer = TestKeyMaterial.Generate(KeyType.P256, Alice + "#auth-1");
        var keyService = new NetDidKeyService(new StaticResolver(
            (Alice, Document(Alice, Published(signer.PublicJwk, form), authentication: true))));
        var alice = new DidCommClient(new DictionarySecretsLookup(new[] { signer.PrivateJwk }), new NetDidKeyService(new StaticResolver(
            (Alice, Document(Alice, signer.PublicJwk, authentication: true)))), new DidCommOptions());
        var bob = new DidCommClient(new DictionarySecretsLookup(Array.Empty<Jwk>()), keyService, new DidCommOptions());
        var packed = await alice.PackSignedAsync(Message(Alice, Bob), Alice);

        var unpack = () => bob.UnpackAsync(packed);

        if (form == "whole")
            (await unpack()).Message.From.Should().Be(Alice);
        else
            await unpack.Should().ThrowExactlyAsync<CryptoException>();
    }

    [Theory]
    [InlineData("no-y")]
    [InlineData("kty-okp")]
    [InlineData("whole")]
    public async Task An_authcrypt_message_whose_senders_P256_key_is_published_incomplete_is_refused_as_a_key_the_document_does_not_publish(string form)
    {
        var sender = TestKeyMaterial.Generate(KeyType.P256, Alice + "#ka-1");
        var recipient = TestKeyMaterial.Generate(KeyType.P256, Bob + "#ka-1");
        var senderView = new NetDidKeyService(new StaticResolver(
            (Alice, Document(Alice, sender.PublicJwk, keyAgreement: true)),
            (Bob, Document(Bob, recipient.PublicJwk, keyAgreement: true))));
        var receiverView = new NetDidKeyService(new StaticResolver(
            (Alice, Document(Alice, Published(sender.PublicJwk, form), keyAgreement: true)),
            (Bob, Document(Bob, recipient.PublicJwk, keyAgreement: true))));
        var alice = new DidCommClient(new DictionarySecretsLookup(new[] { sender.PrivateJwk }), senderView, new DidCommOptions());
        var bob = new DidCommClient(new DictionarySecretsLookup(new[] { recipient.PrivateJwk }), receiverView, new DidCommOptions());
        var packed = (await alice.PackEncryptedAsync(Message(Alice, Bob), new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice))).Message;

        var unpack = () => bob.UnpackAsync(packed);

        if (form == "whole")
            (await unpack()).Message.From.Should().Be(Alice);
        else
            await unpack.Should().ThrowExactlyAsync<CryptoException>();
    }

    private static Message Message(string from, string to) =>
        new MessageBuilder().WithType("https://example.com/p/1.0/m").WithFrom(from).WithTo(to)
            .WithBody(JsonNode.Parse("""{"v":1}""")!.AsObject()).Build();

    private static Jwk Published(Jwk key, string form) => new()
    {
        Kty = form == "kty-okp" ? "OKP" : key.Kty,
        Crv = key.Crv,
        X = key.X,
        Y = form == "no-y" ? null : key.Y,
        Kid = key.Kid,
    };

    private static DidDocument Document(string did, Jwk key, bool authentication = false, bool keyAgreement = false)
    {
        var method = new VerificationMethod
        {
            Id = key.Kid!,
            Type = "JsonWebKey2020",
            Controller = new Did(did),
            PublicKeyJwk = new JsonWebKey { Kty = key.Kty, Crv = key.Crv, X = key.X, Y = key.Y },
        };
        return new DidDocument
        {
            Id = new Did(did),
            VerificationMethod = new[] { method },
            Authentication = authentication ? new[] { VerificationRelationshipEntry.FromEmbedded(method) } : null,
            KeyAgreement = keyAgreement ? new[] { VerificationRelationshipEntry.FromEmbedded(method) } : null,
        };
    }

    private sealed class StaticResolver : IDidResolver
    {
        private readonly Dictionary<string, DidDocument> _documents;

        public StaticResolver(params (string Did, DidDocument Document)[] entries)
            => _documents = entries.ToDictionary(e => e.Did, e => e.Document, StringComparer.Ordinal);

        public bool CanResolve(string did) => _documents.ContainsKey(did);

        public Task<DidResolutionResult> ResolveAsync(string did, DidResolutionOptions? options = null, CancellationToken ct = default)
            => Task.FromResult(_documents.TryGetValue(did, out var document)
                ? new DidResolutionResult { DidDocument = document, ResolutionMetadata = new DidResolutionMetadata() }
                : DidResolutionResult.NotFound(did));
    }
}
