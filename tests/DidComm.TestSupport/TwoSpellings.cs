using System.Security.Cryptography;
using System.Text;
using DidComm.Jose;
using DidComm.Resolution;
using NetCid;
using NetCrypto;
using NetDid.Core.Model;
using NetDid.Method.Peer;
using JwkConversion = DataProofsDotnet.Jose.JwkConversion;

namespace DidComm.TestSupport;

/// <summary>
/// A freshly minted did:peer DID in both of its spellings, with its private keys under each: the long
/// and the short form of a did:peer:4, or a did:peer:2 (the long one) and its did:peer:3. The short
/// one is worked out here from the did:peer specification, not by the code under test.
/// </summary>
/// <param name="Long">The spelling that contains the document. The default resolver resolves it.</param>
/// <param name="Short">The spelling that contains only the hash. The default resolver doesn't resolve it.</param>
/// <param name="LongKeys">The private keys, with key ids under <paramref name="Long"/>.</param>
/// <param name="ShortKeys">The same keys, with key ids under <paramref name="Short"/>.</param>
public sealed record TwoSpellings(string Long, string Short, IReadOnlyList<Jwk> LongKeys, IReadOnlyList<Jwk> ShortKeys)
{
    private const string Peer2 = "did:peer:2";
    private const string Peer4 = "did:peer:4";

    /// <summary>Mint a DID with an X25519 key agreement key and an Ed25519 authentication key.</summary>
    /// <param name="numalgo">The did:peer method: 2 or 4.</param>
    /// <param name="endpoint">The <c>DIDCommMessaging</c> endpoint to put into the document, if any.</param>
    public static async Task<TwoSpellings> MintAsync(int numalgo, string? endpoint = null)
    {
        var generator = new DefaultKeyGenerator();
        var agreement = generator.Generate(KeyType.X25519);
        var authentication = generator.Generate(KeyType.Ed25519);
        var services = endpoint is null ? null : new[] { DidCommServiceBuilder.ForEndpoint(new Uri(endpoint)).Build() };
        var options = numalgo switch
        {
            2 => new DidPeerCreateOptions
            {
                Numalgo = PeerNumalgo.Two,
                Keys =
                [
                    new PeerKeyPurpose(new KeyPairSigner(agreement, new DefaultCryptoProvider()), PeerPurpose.KeyAgreement),
                    new PeerKeyPurpose(new KeyPairSigner(authentication, new DefaultCryptoProvider()), PeerPurpose.Authentication),
                ],
                Services = services,
            },
            4 => new DidPeerCreateOptions
            {
                Numalgo = PeerNumalgo.Four,
                InputDocument = new DidDocument
                {
                    VerificationMethod =
                    [
                        new VerificationMethod { Id = "#key-1", Type = "Multikey", PublicKeyMultibase = agreement.MultibasePublicKey },
                        new VerificationMethod { Id = "#key-2", Type = "Multikey", PublicKeyMultibase = authentication.MultibasePublicKey },
                    ],
                    KeyAgreement = [VerificationRelationshipEntry.FromReference("#key-1")],
                    Authentication = [VerificationRelationshipEntry.FromReference("#key-2")],
                    Service = services,
                },
            },
            _ => throw new ArgumentOutOfRangeException(nameof(numalgo)),
        };

        var longForm = (await new DidPeerMethod(generator).CreateAsync(options)).Did.Value!;
        var shortForm = ShortOf(longForm);
        return new TwoSpellings(longForm, shortForm, KeysOf(longForm), KeysOf(shortForm));

        Jwk[] KeysOf(string did) =>
        [
            JwkConversion.ToPrivateJwk(agreement, did + "#key-1"),
            JwkConversion.ToPrivateJwk(authentication, did + "#key-2"),
        ];
    }

    /// <summary>The short spelling of a did:peer:2 or of a did:peer:4 long form.</summary>
    public static string ShortOf(string longForm)
        => longForm.StartsWith(Peer2, StringComparison.Ordinal)
            ? "did:peer:3" + Multihash.EncodeBase58Btc(MultihashCode.Sha2_256, SHA256.HashData(Encoding.UTF8.GetBytes(longForm[Peer2.Length..])), includeMultibasePrefix: true)
            : longForm[..longForm.IndexOf(':', Peer4.Length)];
}
