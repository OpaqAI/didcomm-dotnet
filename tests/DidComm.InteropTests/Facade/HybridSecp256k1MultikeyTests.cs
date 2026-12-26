using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using DidComm.InteropTests.Resolution;
using DidComm.Resolution;
using AwesomeAssertions;
using NetCrypto;
using NetDid.Core.Model;
using NetDid.Core.Serialization;
using Xunit;
using DpJwkConversion = DataProofsDotnet.Jose.JwkConversion;
using VerificationRelationship = DidComm.Resolution.VerificationRelationship;

namespace DidComm.InteropTests.Facade;

/// <summary>
/// NetCrypto 2.0.0 no longer verifies with a secp256k1 public key in SEC1 hybrid form (prefix 0x06
/// or 0x07). That does not reach didcomm (#146): didcomm reads a signer's key from a DID document
/// only as a JWK, which carries the x and y coordinates and so has no prefix, or as a Multikey. A
/// Multikey in hybrid form, or uncompressed, is not a key didcomm offers: the verification method
/// is skipped, exactly as before. The compressed Multikey of the same key is the control.
/// </summary>
public sealed class HybridSecp256k1MultikeyTests
{
    private const string Did = "did:example:signer";

    [Fact]
    public async Task A_compressed_secp256k1_Multikey_is_offered_as_the_signers_key()
    {
        using var key = new DefaultKeyGenerator().Generate(KeyType.Secp256k1);
        var expected = DpJwkConversion.ToPublicJwk(KeyType.Secp256k1, key.PublicKey.ToArray(), "k");

        var keys = await AuthenticationKeysAsync(key.PublicKey.ToArray());

        keys.Should().HaveCount(1);
        keys[0].Crv.Should().Be("secp256k1");
        keys[0].X.Should().Be(expected.X);
        keys[0].Y.Should().Be(expected.Y);
    }

    [Theory]
    [InlineData("hybrid")]
    [InlineData("hybrid with the wrong parity")]
    [InlineData("uncompressed")]
    public async Task A_secp256k1_Multikey_that_is_not_compressed_is_not_offered_as_a_key(string form)
    {
        using var key = new DefaultKeyGenerator().Generate(KeyType.Secp256k1);
        var jwk = DpJwkConversion.ToPublicJwk(KeyType.Secp256k1, key.PublicKey.ToArray(), "k");
        var x = FromBase64Url(jwk.X!);
        var y = FromBase64Url(jwk.Y!);
        var yIsOdd = (y[^1] & 1) == 1;
        byte prefix = form switch
        {
            "hybrid" => (byte)(yIsOdd ? 0x07 : 0x06),
            "hybrid with the wrong parity" => (byte)(yIsOdd ? 0x06 : 0x07),
            "uncompressed" => 0x04,
            _ => throw new ArgumentOutOfRangeException(nameof(form)),
        };

        var keys = await AuthenticationKeysAsync([prefix, .. x, .. y]);

        keys.Should().BeEmpty();
    }

    /// <summary>The signing keys didcomm reads from a document whose one authentication method is the
    /// secp256k1 Multikey of <paramref name="sec1PublicKey"/>.</summary>
    private static async Task<IReadOnlyList<DataProofsDotnet.Jose.Jwk>> AuthenticationKeysAsync(byte[] sec1PublicKey)
    {
        // Multicodec secp256k1-pub (0xe7, as the varint 0xe7 0x01), then base58-btc.
        var multikey = "z" + Base58Btc([0xe7, 0x01, .. sec1PublicKey]);
        var document = new JsonObject
        {
            ["@context"] = new JsonArray("https://www.w3.org/ns/did/v1", "https://w3id.org/security/multikey/v1"),
            ["id"] = Did,
            ["verificationMethod"] = new JsonArray(new JsonObject
            {
                ["id"] = Did + "#k",
                ["type"] = "Multikey",
                ["controller"] = Did,
                ["publicKeyMultibase"] = multikey,
            }),
            ["authentication"] = new JsonArray(Did + "#k"),
        };
        var docs = new Dictionary<string, DidDocument> { [Did] = DidDocumentSerializer.Deserialize(document.ToJsonString())! };
        var keyService = new NetDidKeyService(new FixtureDidResolver(docs));

        return await keyService.GetVerificationMethodsAsync(Did, VerificationRelationship.Authentication);
    }

    private static byte[] FromBase64Url(string value)
        => Convert.FromBase64String(value.Replace('-', '+').Replace('_', '/').PadRight((value.Length + 3) / 4 * 4, '='));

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
