using System.Text.Json.Nodes;
using AwesomeAssertions;
using DidComm.Exceptions;
using DidComm.Facade;
using DidComm.Messages;
using DidComm.Resolution;
using DidComm.Tests.Envelopes;
using Microsoft.IdentityModel.Tokens;
using NetCrypto;
using NetDid.Core;
using NetDid.Core.Model;
using Xunit;
using VerificationRelationship = DidComm.Resolution.VerificationRelationship;

namespace DidComm.Tests.Facade;

/// <summary>
/// After a message has decrypted, unpack checks its keys against their DID documents (FR-CONSIST-06):
/// the recipient key against our own document and, on a key service without same-document bindings,
/// the sender and signer keys against theirs. Each check resolves a DID, and a resolver can fail in
/// ways of its own, such as a did:web host that times out (<see cref="TaskCanceledException"/> while
/// the caller's token is live) or does not answer at all. Such a fault means the key could not be
/// authorized, so it comes out of <c>UnpackAsync</c> as <see cref="ConsistencyException"/>, with the
/// fault inside, and never as cancellation (FR-API-07). A typed failure keeps its type, the caller's
/// own cancellation still cancels, and the message is never delivered on a fault.
/// </summary>
public sealed class PostDecryptionAuthorizationFaultTests
{
    private const string Alice = "did:example:alice";
    private const string Bob = "did:example:bob";

    /// <summary>Where the fault happens: the check, and the resolution of the DID it makes.</summary>
    public enum Site
    {
        /// <summary>Same-document bindings: Bob's own document, resolved once after decryption.</summary>
        RecipientCapture,

        /// <summary>A key service without bindings: Bob's document, for the recipient key.</summary>
        LegacyRecipient,

        /// <summary>A key service without bindings: Alice's document again, for the authcrypt sender key.</summary>
        LegacySender,

        /// <summary>A key service without bindings: Alice's document again, for the signer key.</summary>
        LegacySigner,
    }

    public enum Fault
    {
        None,
        OwnTimeout,
        Http,
        NotFound,
        CallerCancellation,
    }

    public static TheoryData<Site, Fault> Cases()
    {
        var data = new TheoryData<Site, Fault>();
        foreach (var site in Enum.GetValues<Site>())
        {
            foreach (var fault in Enum.GetValues<Fault>())
                data.Add(site, fault);
        }
        return data;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task A_resolver_fault_while_keys_are_authorized_after_decryption_is_a_ConsistencyException(Site site, Fault fault)
    {
        var aliceKa = TestKeyMaterial.Generate(KeyType.X25519, Alice + "#ka-1");
        var aliceAuth = TestKeyMaterial.Generate(KeyType.Ed25519, Alice + "#auth-1");
        var bobKa = TestKeyMaterial.Generate(KeyType.X25519, Bob + "#ka-1");
        var aliceDoc = Doc(Alice, (aliceKa.PublicJwk, VerificationRelationship.KeyAgreement), (aliceAuth.PublicJwk, VerificationRelationship.Authentication));
        var bobDoc = Doc(Bob, (bobKa.PublicJwk, VerificationRelationship.KeyAgreement));
        var packed = await PackAsync(site, aliceKa, aliceAuth, aliceDoc, bobDoc);

        // Before decryption the receiver resolves Alice once for an authcrypt sender key; a signer key
        // is looked up once inside the decrypted layer. The check under test makes the resolution after
        // those: the first of Bob, or the second of Alice.
        var (did, resolution) = site switch
        {
            Site.RecipientCapture or Site.LegacyRecipient => (Bob, 1),
            _ => (Alice, 2),
        };
        using var cts = new CancellationTokenSource();
        var thrownFault = fault switch
        {
            Fault.OwnTimeout => new TaskCanceledException("The resolver's own request timed out."),
            Fault.Http => new HttpRequestException("The DID host did not answer."),
            _ => (Exception?)null,
        };
        var resolver = new Resolver(aliceDoc, bobDoc)
        {
            Intercept = (resolving, count) =>
            {
                if (resolving != did || count != resolution)
                    return null;
                switch (fault)
                {
                    case Fault.NotFound:
                        return DidResolutionResult.NotFound(resolving);
                    case Fault.CallerCancellation:
                        cts.Cancel();
                        throw new OperationCanceledException(cts.Token);
                    case Fault.None:
                        return null;
                    default:
                        throw thrownFault!;
                }
            },
        };
        var netDid = new NetDidKeyService(resolver);
        IDidKeyService keyService = site == Site.RecipientCapture ? netDid : new ListingOnlyKeyService(netDid);
        var bob = new DidCommClient(new DictionarySecretsLookup(new[] { bobKa.PrivateJwk }), keyService, new DidCommOptions());

        var unpack = async () => await bob.UnpackAsync(packed, cts.Token);

        switch (fault)
        {
            case Fault.None:
                var result = await unpack();
                result.Message.From.Should().Be(Alice, "an authorized message is delivered");
                break;
            case Fault.NotFound:
                await unpack.Should().ThrowExactlyAsync<DidResolutionException>("a typed failure keeps its type");
                break;
            case Fault.CallerCancellation:
                (await unpack.Should().ThrowAsync<OperationCanceledException>())
                    .Which.CancellationToken.Should().Be(cts.Token);
                break;
            default:
                var failure = (await unpack.Should().ThrowExactlyAsync<ConsistencyException>()).Which;
                failure.InnerException.Should().BeSameAs(thrownFault);
                failure.Message.Should().NotContain(Alice).And.NotContain(Bob, "the message names no wire value (#116)");
                break;
        }

        resolver.Resolutions(did).Should().Be(resolution, "the check under test made the last resolution of that DID");
    }

    private static async Task<string> PackAsync(Site site, TestKeyMaterial aliceKa, TestKeyMaterial aliceAuth, DidDocument aliceDoc, DidDocument bobDoc)
    {
        var message = new MessageBuilder()
            .WithType("https://example.com/protocols/test/1.0/ping")
            .WithFrom(Alice)
            .WithTo(Bob)
            .WithBody(JsonNode.Parse("""{"v":1}""")!.AsObject())
            .Build();
        var alice = new DidCommClient(
            new DictionarySecretsLookup(new[] { aliceKa.PrivateJwk, aliceAuth.PrivateJwk }),
            new NetDidKeyService(new Resolver(aliceDoc, bobDoc)),
            new DidCommOptions());
        var options = site switch
        {
            Site.LegacySender => new PackEncryptedOptions(Recipients: new[] { Bob }, From: Alice),
            Site.LegacySigner => new PackEncryptedOptions(Recipients: new[] { Bob }, SignFrom: Alice),
            _ => new PackEncryptedOptions(Recipients: new[] { Bob }),
        };
        return (await alice.PackEncryptedAsync(message, options)).Message;
    }

    private static DidDocument Doc(string did, params (Jwk PublicJwk, VerificationRelationship Relationship)[] keys)
    {
        var methods = new List<VerificationMethod>();
        var authentication = new List<VerificationRelationshipEntry>();
        var keyAgreement = new List<VerificationRelationshipEntry>();
        foreach (var (publicJwk, relationship) in keys)
        {
            var method = new VerificationMethod
            {
                Id = publicJwk.Kid!,
                Type = "JsonWebKey2020",
                Controller = new Did(did),
                PublicKeyJwk = new JsonWebKey { Kty = publicJwk.Kty, Crv = publicJwk.Crv, X = publicJwk.X, Y = publicJwk.Y },
            };
            methods.Add(method);
            (relationship == VerificationRelationship.Authentication ? authentication : keyAgreement)
                .Add(VerificationRelationshipEntry.FromEmbedded(method));
        }

        return new DidDocument
        {
            Id = new Did(did),
            VerificationMethod = methods.ToArray(),
            Authentication = authentication.ToArray(),
            KeyAgreement = keyAgreement.ToArray(),
        };
    }

    /// <summary>
    /// Serves fixed documents and counts the resolutions of each DID. <see cref="Intercept"/> sees each
    /// resolution with its count (from 1) and may throw, or answer instead of the documents.
    /// </summary>
    private sealed class Resolver(params DidDocument[] documents) : IDidResolver
    {
        private readonly Dictionary<string, int> _counts = new(StringComparer.Ordinal);

        public Func<string, int, DidResolutionResult?>? Intercept { get; init; }

        public int Resolutions(string did)
        {
            lock (_counts)
                return _counts.GetValueOrDefault(did);
        }

        public bool CanResolve(string did) => true;

        public Task<DidResolutionResult> ResolveAsync(string did, DidResolutionOptions? options = null, CancellationToken ct = default)
        {
            int count;
            lock (_counts)
                _counts[did] = count = _counts.GetValueOrDefault(did) + 1;

            if (Intercept?.Invoke(did, count) is { } answer)
                return Task.FromResult(answer);

            var document = documents.FirstOrDefault(d => d.Id.ToString() == did);
            return Task.FromResult(document is null
                ? DidResolutionResult.NotFound(did)
                : new DidResolutionResult { DidDocument = document, ResolutionMetadata = new DidResolutionMetadata() });
        }
    }

    /// <summary>A key service that lists keys only: it does not offer <see cref="IDidKeyBindingService"/>.</summary>
    private sealed class ListingOnlyKeyService(NetDidKeyService inner) : IDidKeyService
    {
        public Task<IReadOnlyList<Jwk>> GetVerificationMethodsAsync(string did, VerificationRelationship relationship, CancellationToken ct = default)
            => inner.GetVerificationMethodsAsync(did, relationship, ct);

        public Task<bool> IsKeyAuthorizedAsync(string did, string kid, VerificationRelationship relationship, CancellationToken ct = default)
            => inner.IsKeyAuthorizedAsync(did, kid, relationship, ct);

        public void RejectUnsupportedMethod(string did) => inner.RejectUnsupportedMethod(did);
    }
}
