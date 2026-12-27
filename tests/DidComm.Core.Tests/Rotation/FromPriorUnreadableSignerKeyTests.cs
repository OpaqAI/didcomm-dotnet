using System.Text.Json.Nodes;
using DidComm.Exceptions;
using DidComm.Facade;
using DidComm.Messages;
using DidComm.Protocols.Rotation;
using DidComm.Resolution;
using DidComm.Tests.Envelopes;
using DidComm.Tests.Protocols.Routing;
using AwesomeAssertions;
using Microsoft.IdentityModel.Tokens;
using NetCrypto;
using NetDid.Core;
using NetDid.Core.Model;
using NetDid.Method.Peer;
using Xunit;

namespace DidComm.Tests.Rotation;

/// <summary>
/// A <c>from_prior</c> JWT is verified with the signing key that the prior DID's document publishes,
/// and reading that key's bytes out of its JWK is done by didcomm itself, not by the JOSE parser. The
/// prior DID's document is the sender's to publish, and a termination <c>from_prior</c> arrives on a
/// message with no <c>from</c>, so anyone can hand the receiver a key that cannot be read, or a prior
/// DID whose lookup fails (a did:web host that hangs). Each such key must come out of
/// <see cref="FromPriorValidator"/> and <see cref="DidCommClient.UnpackAsync"/> as a
/// <see cref="ConsistencyException"/> (the rotation is not authorized), never as a raw runtime
/// exception (FR-ROT-01, FR-API-07).
/// </summary>
/// <remarks>
/// Before the fix, a P-256 key published with a leading zero byte of <c>x</c> dropped escaped as
/// <see cref="ArgumentException"/>: NetCrypto 2.0.0 refuses a coordinate that is not the curve's full
/// width, where NetCrypto 1.7.1 accepted it. A 31-byte Ed25519 <c>x</c> escaped as
/// <c>MalformedJoseException</c>, a point off the curve as <c>CryptographicException</c>, and a P-521
/// key under an <c>ES512</c> header as <see cref="NotSupportedException"/> (the JOSE layer has no
/// ES512), on main as well.
/// </remarks>
public sealed class FromPriorUnreadableSignerKeyTests
{
    private const string PriorDid = "did:example:prior";
    private const string PriorKid = "did:example:prior#auth-1";
    private const string NewDid = "did:example:new";
    private const string Bob = "did:example:bob";

    /// <summary>
    /// The prior DID's signing key, and the JWK its document publishes for it:
    /// <list type="bullet">
    /// <item><c>p256-short-x</c>: a real P-256 key whose <c>x</c> starts with a zero byte, published with
    /// that byte dropped, as an encoder that trims leading zeros writes it (about 1 key in 128).</item>
    /// <item><c>ed25519-x-31-bytes</c>: an Ed25519 <c>x</c> of 31 bytes.</item>
    /// <item><c>p256-off-curve</c>: a P-256 point whose <c>y</c> has its last bit flipped.</item>
    /// <item><c>p256-no-y</c>: a P-256 key published without its <c>y</c>.</item>
    /// <item><c>p256-kty-okp</c>: a P-256 key published with <c>kty</c> <c>OKP</c>.</item>
    /// <item><c>p521-es512</c>: a well-formed P-521 key, which the JWT's header names with <c>ES512</c>.</item>
    /// <item><c>well-formed</c>: the key as it is (the control).</item>
    /// </list>
    /// </summary>
    private static (Jwk Private, Jwk Published) PriorKey(string variant, string kid = PriorKid)
    {
        switch (variant)
        {
            case "p256-short-x":
            {
                var key = P256KeyWithLeadingZeroX(kid);
                var x = DidComm.Jose.Base64Url.Decode(key.PublicJwk.X!);
                return (key.PrivateJwk, Copy(key.PublicJwk, x: DidComm.Jose.Base64Url.Encode(x[1..])));
            }
            case "ed25519-x-31-bytes":
            {
                var key = TestKeyMaterial.Generate(KeyType.Ed25519, kid);
                var x = DidComm.Jose.Base64Url.Decode(key.PublicJwk.X!);
                return (key.PrivateJwk, Copy(key.PublicJwk, x: DidComm.Jose.Base64Url.Encode(x[..31])));
            }
            case "p256-off-curve":
            {
                var key = TestKeyMaterial.Generate(KeyType.P256, kid);
                var y = DidComm.Jose.Base64Url.Decode(key.PublicJwk.Y!);
                y[^1] ^= 1;
                return (key.PrivateJwk, Copy(key.PublicJwk, y: DidComm.Jose.Base64Url.Encode(y)));
            }
            case "p256-no-y":
            {
                var key = TestKeyMaterial.Generate(KeyType.P256, kid);
                var published = Copy(key.PublicJwk);
                published.Y = null;
                return (key.PrivateJwk, published);
            }
            case "p256-kty-okp":
            {
                var key = TestKeyMaterial.Generate(KeyType.P256, kid);
                var published = Copy(key.PublicJwk);
                published.Kty = "OKP";
                return (key.PrivateJwk, published);
            }
            case "p521-es512":
            {
                var key = TestKeyMaterial.Generate(KeyType.P521, kid);
                return (key.PrivateJwk, key.PublicJwk);
            }
            case "well-formed":
            {
                var key = TestKeyMaterial.Generate(KeyType.Ed25519, kid);
                return (key.PrivateJwk, key.PublicJwk);
            }
            default:
                throw new ArgumentOutOfRangeException(nameof(variant));
        }
    }

    /// <summary>
    /// The rotation JWT from <see cref="PriorDid"/> to <see cref="NewDid"/>, signed with
    /// <paramref name="priorPrivate"/>. The JOSE layer cannot sign ES512, so for <c>p521-es512</c> the
    /// JWT is put together by hand: its header names <c>ES512</c> and the prior key, and its signature
    /// is 132 zero bytes, the length of an ES512 signature. Any sender can do the same.
    /// </summary>
    private static async Task<string> RotationJwtAsync(string variant, Jwk priorPrivate)
    {
        var claims = new FromPriorClaims(Sub: NewDid, Iss: PriorDid, Iat: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        if (variant != "p521-es512")
            return await FromPriorBuilder.BuildAsync(claims, priorPrivate);

        var header = new JsonObject { ["typ"] = "JWT", ["alg"] = "ES512", ["kid"] = priorPrivate.Kid };
        var payload = new JsonObject { ["sub"] = claims.Sub, ["iss"] = claims.Iss, ["iat"] = claims.Iat };
        return string.Join('.',
            DidComm.Jose.Base64Url.Encode(System.Text.Encoding.UTF8.GetBytes(header.ToJsonString())),
            DidComm.Jose.Base64Url.Encode(System.Text.Encoding.UTF8.GetBytes(payload.ToJsonString())),
            DidComm.Jose.Base64Url.Encode(new byte[132]));
    }

    /// <summary>A copy of <paramref name="jwk"/> with the given members replaced.</summary>
    private static Jwk Copy(Jwk jwk, string? x = null, string? y = null, string? kid = null) => new()
    {
        Kty = jwk.Kty,
        Crv = jwk.Crv,
        X = x ?? jwk.X,
        Y = y ?? jwk.Y,
        D = jwk.D,
        Kid = kid ?? jwk.Kid,
    };

    private static TestKeyMaterial P256KeyWithLeadingZeroX(string kid)
    {
        for (var i = 0; i < 100_000; i++)
        {
            var key = TestKeyMaterial.Generate(KeyType.P256, kid);
            if (DidComm.Jose.Base64Url.Decode(key.PublicJwk.X!)[0] == 0)
                return key;
        }
        throw new InvalidOperationException("No P-256 key with a leading zero byte in x was generated.");
    }

    [Theory]
    [InlineData("p256-short-x")]
    [InlineData("ed25519-x-31-bytes")]
    [InlineData("p256-off-curve")]
    [InlineData("p256-no-y")]
    [InlineData("p256-kty-okp")]
    [InlineData("p521-es512")]
    public async Task The_validator_refuses_a_prior_key_it_cannot_read_as_an_unauthorized_rotation(string variant)
    {
        var (priorPrivate, priorPublished) = PriorKey(variant);
        var jwt = await RotationJwtAsync(variant, priorPrivate);
        var keyService = new NetDidKeyService(new StaticResolver((PriorDid, Document(PriorDid, priorPublished, authentication: true))));

        var validate = () => FromPriorValidator.ValidateAsync(jwt, NewDid, keyService);

        var thrown = await validate.Should().ThrowExactlyAsync<ConsistencyException>();
        thrown.Which.Message.Should().NotContain(priorPublished.X!, "the message names no wire value (#116)");
    }

    [Fact]
    public async Task The_validator_accepts_the_same_rotation_when_the_prior_key_is_well_formed()
    {
        var (priorPrivate, priorPublished) = PriorKey("well-formed");
        var jwt = await FromPriorBuilder.BuildAsync(
            new FromPriorClaims(Sub: NewDid, Iss: PriorDid, Iat: DateTimeOffset.UtcNow.ToUnixTimeSeconds()), priorPrivate);
        var keyService = new NetDidKeyService(new StaticResolver((PriorDid, Document(PriorDid, priorPublished, authentication: true))));

        var claims = await FromPriorValidator.ValidateAsync(jwt, NewDid, keyService);

        claims.Iss.Should().Be(PriorDid);
    }

    [Theory]
    [InlineData("p256-short-x")]
    [InlineData("ed25519-x-31-bytes")]
    [InlineData("p256-off-curve")]
    [InlineData("p256-no-y")]
    [InlineData("p256-kty-okp")]
    [InlineData("p521-es512")]
    public async Task Unpack_refuses_an_authcrypt_rotation_whose_prior_key_cannot_be_read_with_ConsistencyException(string variant)
    {
        var (packed, receiver) = await AuthcryptRotationAsync(variant);

        var unpack = () => receiver.UnpackAsync(packed);

        await unpack.Should().ThrowExactlyAsync<ConsistencyException>();
    }

    [Fact]
    public async Task Unpack_accepts_the_same_authcrypt_rotation_when_the_prior_key_is_well_formed()
    {
        var (packed, receiver) = await AuthcryptRotationAsync("well-formed");

        var result = await receiver.UnpackAsync(packed);

        result.FromPrior.Should().NotBeNull();
        result.FromPrior!.Iss.Should().Be(PriorDid);
    }

    // ── The prior DID's key cannot be looked up ─────────────────────────────────────────────────

    private static Exception LookupFault(string name) => name switch
    {
        "unreachable" => new HttpRequestException("the prior DID's host did not answer"),
        "resolver-timeout" => new TaskCanceledException("the resolver's own request timed out"),
        "invalid-operation" => new InvalidOperationException("the resolver is in a state it cannot do this in"),
        _ => throw new ArgumentOutOfRangeException(nameof(name)),
    };

    [Theory]
    [InlineData("unreachable", true)]
    [InlineData("resolver-timeout", true)]
    [InlineData("invalid-operation", true)]
    [InlineData("unreachable", false)]
    [InlineData("resolver-timeout", false)]
    public async Task The_validator_refuses_a_rotation_whose_prior_key_lookup_faults_as_an_unauthorized_rotation(string fault, bool bindingKeyService)
    {
        // The built-in key service binds the key to the document it came from in one resolution; a
        // custom IDidKeyService without that capability takes the two-call path. Both must type the
        // lookup's faults. The caller has not cancelled, so a TaskCanceledException is the resolver's own.
        var (priorPrivate, _) = PriorKey("well-formed");
        var jwt = await RotationJwtAsync("well-formed", priorPrivate);
        var failure = LookupFault(fault);
        IDidKeyService keyService = bindingKeyService
            ? new NetDidKeyService(new StaticResolver { BeforeResolve = (_, _) => throw failure })
            : new ForwardTestEnvelopes.ThrowingKeyService(failure);

        var validate = () => FromPriorValidator.ValidateAsync(jwt, NewDid, keyService, CancellationToken.None);

        var refused = (await validate.Should().ThrowExactlyAsync<ConsistencyException>()).Which;
        refused.InnerException.Should().BeSameAs(failure);
        refused.Message.Should().NotContain(PriorDid, "the message names no wire value (#116)");
    }

    [Fact]
    public async Task The_validator_lets_the_callers_own_cancellation_through_while_it_looks_up_the_prior_key()
    {
        var (priorPrivate, _) = PriorKey("well-formed");
        var jwt = await RotationJwtAsync("well-formed", priorPrivate);
        using var cts = new CancellationTokenSource();
        var keyService = new NetDidKeyService(new StaticResolver
        {
            BeforeResolve = (_, ct) =>
            {
                cts.Cancel();
                ct.ThrowIfCancellationRequested();
                return Task.CompletedTask;
            },
        });

        var validate = () => FromPriorValidator.ValidateAsync(jwt, NewDid, keyService, cts.Token);

        await validate.Should().ThrowAsync<OperationCanceledException>();
    }

    [Fact]
    public async Task The_validator_passes_a_typed_resolution_failure_for_the_prior_DID_through_unchanged()
    {
        // A prior DID that does not resolve is already a typed failure; it keeps its own type.
        var (priorPrivate, _) = PriorKey("well-formed");
        var jwt = await RotationJwtAsync("well-formed", priorPrivate);
        var keyService = new NetDidKeyService(new StaticResolver());

        var validate = () => FromPriorValidator.ValidateAsync(jwt, NewDid, keyService, CancellationToken.None);

        await validate.Should().ThrowExactlyAsync<DidResolutionException>();
    }

    [Theory]
    [InlineData("unreachable")]
    [InlineData("resolver-timeout")]
    public async Task Unpack_refuses_an_authcrypt_rotation_whose_prior_key_lookup_faults_with_ConsistencyException(string fault)
    {
        var failure = LookupFault(fault);
        var (packed, receiver) = await AuthcryptRotationAsync("well-formed", priorLookupFault: failure);

        var unpack = () => receiver.UnpackAsync(packed, CancellationToken.None);

        (await unpack.Should().ThrowExactlyAsync<ConsistencyException>()).Which.InnerException.Should().BeSameAs(failure);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task An_anonymous_termination_from_a_did_peer_4_whose_key_has_a_short_x_is_refused_with_ConsistencyException(bool shortX)
    {
        // The termination form needs no authentication: the message has no 'from'. Its 'iss' is a
        // did:peer:4 long form, which resolves offline from the DID string, so any sender can choose
        // the document and the key in it.
        var prior = P256KeyWithLeadingZeroX("placeholder");
        var x = DidComm.Jose.Base64Url.Decode(prior.PublicJwk.X!);
        var publishedX = DidComm.Jose.Base64Url.Encode(shortX ? x[1..] : x);

        var peer = new DidPeerMethod(new DefaultKeyGenerator());
        var input = new DidDocument
        {
            VerificationMethod =
            [
                new VerificationMethod
                {
                    Id = "#key-1",
                    Type = "JsonWebKey2020",
                    PublicKeyJwk = new JsonWebKey { Kty = "EC", Crv = "P-256", X = publishedX, Y = prior.PublicJwk.Y },
                },
            ],
            Authentication = [VerificationRelationshipEntry.FromReference("#key-1")],
        };
        var created = await peer.CreateAsync(new DidPeerCreateOptions { Numalgo = PeerNumalgo.Four, InputDocument = input });
        var priorDid = created.Did.Value!;

        var signingJwk = Copy(prior.PrivateJwk, kid: priorDid + "#key-1");
        var jwt = await FromPriorBuilder.BuildTerminationAsync(priorDid, DateTimeOffset.UtcNow.ToUnixTimeSeconds(), signingJwk);

        var bobKeyAgreement = TestKeyMaterial.Generate(KeyType.X25519, Bob + "#ka-1");
        var keyService = new NetDidKeyService(new PeerThenStaticResolver(
            peer, (Bob, Document(Bob, bobKeyAgreement.PublicJwk, keyAgreement: true))));
        var anonymousSender = new DidCommClient(new DictionarySecretsLookup(Array.Empty<Jwk>()), keyService, new DidCommOptions());
        var bob = new DidCommClient(new DictionarySecretsLookup(new[] { bobKeyAgreement.PrivateJwk }), keyService, new DidCommOptions());

        var message = new MessageBuilder().WithType("https://example.com/p/1.0/m").WithTo(Bob)
            .WithFromPrior(jwt).WithBody(JsonNode.Parse("""{"v":1}""")!.AsObject()).Build();
        var packed = (await anonymousSender.PackEncryptedAsync(message, new PackEncryptedOptions(Recipients: new[] { Bob }))).Message;

        var unpack = () => bob.UnpackAsync(packed);

        if (shortX)
        {
            await unpack.Should().ThrowExactlyAsync<ConsistencyException>();
        }
        else
        {
            var result = await unpack();
            result.FromPrior!.IsTermination.Should().BeTrue();
        }
    }

    /// <summary>
    /// An authcrypt message from <see cref="NewDid"/> to <see cref="Bob"/> whose <c>from_prior</c> names
    /// <see cref="PriorDid"/>, whose document publishes the prior key in the given form. Any peer can
    /// send this: it authcrypts from its own DID and names, as the prior DID, a document it controls
    /// (or the honest document of a peer whose encoder trimmed a coordinate).
    /// </summary>
    private static async Task<(string Packed, DidCommClient Receiver)> AuthcryptRotationAsync(string variant, Exception? priorLookupFault = null)
    {
        var (priorPrivate, priorPublished) = PriorKey(variant);
        var newKeyAgreement = TestKeyMaterial.Generate(KeyType.X25519, NewDid + "#ka-1");
        var bobKeyAgreement = TestKeyMaterial.Generate(KeyType.X25519, Bob + "#ka-1");
        var jwt = await RotationJwtAsync(variant, priorPrivate);

        var keyService = new NetDidKeyService(new StaticResolver(
            (PriorDid, Document(PriorDid, priorPublished, authentication: true)),
            (NewDid, Document(NewDid, newKeyAgreement.PublicJwk, keyAgreement: true)),
            (Bob, Document(Bob, bobKeyAgreement.PublicJwk, keyAgreement: true)))
        {
            BeforeResolve = (did, _) => did == PriorDid && priorLookupFault is not null ? throw priorLookupFault : Task.CompletedTask,
        });
        var sender = new DidCommClient(new DictionarySecretsLookup(new[] { newKeyAgreement.PrivateJwk }), keyService, new DidCommOptions());
        var receiver = new DidCommClient(new DictionarySecretsLookup(new[] { bobKeyAgreement.PrivateJwk }), keyService, new DidCommOptions());

        var message = new MessageBuilder().WithType("https://example.com/p/1.0/m").WithFrom(NewDid).WithTo(Bob)
            .WithFromPrior(jwt).WithBody(JsonNode.Parse("""{"v":1}""")!.AsObject()).Build();
        var packed = (await sender.PackEncryptedAsync(message, new PackEncryptedOptions(Recipients: new[] { Bob }, From: NewDid))).Message;
        return (packed, receiver);
    }

    /// <summary>A DID document with one JsonWebKey2020 method, listed under the relationships asked for.</summary>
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

        /// <summary>Runs before each resolution, with the DID; may throw.</summary>
        public Func<string, CancellationToken, Task>? BeforeResolve { get; init; }

        public bool CanResolve(string did) => true;

        public async Task<DidResolutionResult> ResolveAsync(string did, DidResolutionOptions? options = null, CancellationToken ct = default)
        {
            if (BeforeResolve is { } before)
                await before(did, ct);
            return _documents.TryGetValue(did, out var document)
                ? new DidResolutionResult { DidDocument = document, ResolutionMetadata = new DidResolutionMetadata() }
                : DidResolutionResult.NotFound(did);
        }
    }

    /// <summary>Resolves did:peer through NetDid's did:peer method and everything else from a fixed set.</summary>
    private sealed class PeerThenStaticResolver : IDidResolver
    {
        private readonly IDidResolver _peer;
        private readonly StaticResolver _static;

        public PeerThenStaticResolver(IDidResolver peer, params (string Did, DidDocument Document)[] documents)
        {
            _peer = peer;
            _static = new StaticResolver(documents);
        }

        public bool CanResolve(string did) => did.StartsWith("did:peer:", StringComparison.Ordinal) || _static.CanResolve(did);

        public Task<DidResolutionResult> ResolveAsync(string did, DidResolutionOptions? options = null, CancellationToken ct = default)
            => did.StartsWith("did:peer:", StringComparison.Ordinal)
                ? _peer.ResolveAsync(did, options, ct)
                : _static.ResolveAsync(did, options, ct);
    }
}
