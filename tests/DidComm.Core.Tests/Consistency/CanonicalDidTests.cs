using AwesomeAssertions;
using DidComm.Consistency;
using DidComm.TestSupport;
using DidComm.Tests.Facade;
using Xunit;

namespace DidComm.Tests.Consistency;

/// <summary>
/// <see cref="CanonicalDid"/>: the one spelling by which recipient DIDs are compared (PRD §4.3, #126).
/// The expected values are the did:peer specification's own examples, or are worked out by
/// <see cref="TwoSpellings"/>, which doesn't use the code under test.
/// </summary>
public sealed class CanonicalDidTests
{
    // did:peer specification, "Method 2" and "Method 3" examples.
    private const string SpecPeer2 = "did:peer:2.Ez6LSbysY2xFMRpGMhb7tFTLMpeuPRaqaWM1yECx2AtzE3KCc.Vz6MkqRYqQiSgvZQdnBytw86Qbs2ZWUkGv22od935YF4s8M7V.Vz6MkgoLTnTypo3tDRwCkZXSccTPHRLhF4ZnjhueYAFpEX6vg.SeyJ0IjoiZG0iLCJzIjoiaHR0cHM6Ly9leGFtcGxlLmNvbS9lbmRwb2ludCIsInIiOlsiZGlkOmV4YW1wbGU6c29tZW1lZGlhdG9yI3NvbWVrZXkiXSwiYSI6WyJkaWRjb21tL3YyIiwiZGlkY29tbS9haXAyO2Vudj1yZmM1ODciXX0";
    private const string SpecPeer3 = "did:peer:3zQmS19jtYDvGtKVrJhQnRFpBQAx3pJ9omx2HpNrcXFuRCz9";

    // did:peer specification, "Method 4": the long and the short form example.
    private const string SpecPeer4Long = "did:peer:4zQmd8CpeFPci817KDsbSAKWcXAE2mjvCQSasRewvbSF54Bd:z2M1k7h4psgp4CmJcnQn2Ljp7Pz7ktsd7oBhMU3dWY5s4fhFNj17qcRTQ427C7QHNT6cQ7T3XfRh35Q2GhaNFZmWHVFq4vL7F8nm36PA9Y96DvdrUiRUaiCuXnBFrn1o7mxFZAx14JL4t8vUWpuDPwQuddVo1T8myRiVH7wdxuoYbsva5x6idEpCQydJdFjiHGCpNc2UtjzPQ8awSXkctGCnBmgkhrj5gto3D4i3EREXYq4Z8r2cWGBr2UzbSmnxW2BuYddFo9Yfm6mKjtJyLpF74ytqrF5xtf84MnGFg1hMBmh1xVx1JwjZ2BeMJs7mNS8DTZhKC7KH38EgqDtUZzfjhpjmmUfkXg2KFEA3EGbbVm1DPqQXayPYKAsYPS9AyKkcQ3fzWafLPP93UfNhtUPL8JW5pMcSV3P8v6j3vPXqnnGknNyBprD6YGUVtgLiAqDBDUF3LSxFQJCVYYtghMTv8WuSw9h1a1SRFrDQLGHE4UrkgoRvwaGWr64aM87T1eVGkP5Dt4L1AbboeK2ceLArPScrdYGTpi3BpTkLwZCdjdiFSfTy9okL1YNRARqUf2wm8DvkVGUU7u5nQA3ZMaXWJAewk6k1YUxKd7LvofGUK4YEDtoxN5vb6r1Q2godrGqaPkjfL3RoYPpDYymf9XhcgG8Kx3DZaA6cyTs24t45KxYAfeCw4wqUpCH9HbpD78TbEUr9PPAsJgXBvBj2VVsxnr7FKbK4KykGcg1W8M1JPz21Z4Y72LWgGQCmixovrkHktcTX1uNHjAvKBqVD5C7XmVfHgXCHj7djCh3vzLNuVLtEED8J1hhqsB1oCBGiuh3xXr7fZ9wUjJCQ1HYHqxLJKdYKtoCiPmgKM7etVftXkmTFETZmpM19aRyih3bao76LdpQtbw636r7a3qt8v4WfxsXJetSL8c7t24SqQBcAY89FBsbEnFNrQCMK3JEseKHVaU388ctvRD45uQfe5GndFxthj4iSDomk4uRFd1uRbywoP1tRuabHTDX42UxPjz";
    private const string SpecPeer4Short = "did:peer:4zQmd8CpeFPci817KDsbSAKWcXAE2mjvCQSasRewvbSF54Bd";

    [Theory]
    [InlineData(SpecPeer2, SpecPeer3)]
    [InlineData(SpecPeer4Long, SpecPeer4Short)]
    public void The_specifications_examples_have_the_short_spellings_it_states(string longForm, string shortForm)
    {
        CanonicalDid.Of(longForm).Should().Be(shortForm);
        CanonicalDid.OfSubject(longForm).Should().Be(shortForm);
        CanonicalDid.Same(longForm, shortForm).Should().BeTrue();
        CanonicalDid.Same(shortForm, longForm).Should().BeTrue();
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_minted_did_and_every_did_url_under_either_spelling_have_the_short_spelling(int numalgo)
    {
        var bob = await TwoSpellings.MintAsync(numalgo);

        foreach (var spelling in new[] { bob.Long, bob.Short })
        {
            foreach (var suffix in new[] { "", "#key-1", "?service=didcomm", "/inbox", ";x=1/p?q=1#f" })
                CanonicalDid.Of(spelling + suffix).Should().Be(bob.Short, "{0} is a DID URL of that DID", suffix);
        }
    }

    [Fact]
    public async Task A_did_peer_4_long_form_with_another_documents_hash_has_no_canonical_form()
    {
        var bob = await TwoSpellings.MintAsync(4);
        var mallory = await TwoSpellings.MintAsync(4);
        var document = bob.Long[(bob.Short.Length + 1)..];
        var changed = document[..20] + (document[20] == 'A' ? 'B' : 'A') + document[21..];

        foreach (var forged in new[]
        {
            bob.Short + ":" + changed, // one character of the document changed after the hash was taken
            bob.Short + mallory.Long[mallory.Short.Length..], // Bob's hash, Mallory's document
            bob.Short + ":", // no document
            bob.Long + ":" + document, // a second document
            "did:peer:4:" + document, // no hash
        })
        {
            CanonicalDid.OfSubject(forged).Should().BeNull();
            CanonicalDid.Of(forged).Should().BeNull();
            CanonicalDid.Same(forged, bob.Short).Should().BeFalse();
            CanonicalDid.Same(forged, bob.Long).Should().BeFalse();
            CanonicalDid.Same(forged, forged).Should().BeFalse("two values without a canonical form are never one recipient");
        }
    }

    [Theory]
    [InlineData("did:example:bob")]
    [InlineData("did:key:z6MkiTBz1ymuepAQ4HEHYSF1H8quG5GLVVQR3djdX3mDooWp")]
    [InlineData("did:web:example.com:users:bob")]
    [InlineData("did:peer:0z6MkiTBz1ymuepAQ4HEHYSF1H8quG5GLVVQR3djdX3mDooWp")]
    [InlineData("did:peer:1zQmZMygzYqNwU6Uhmewx5Xepf2VLp5S4HLSwwgf2aiKZuwa")]
    [InlineData(SpecPeer3)]
    [InlineData(SpecPeer4Short)]
    public void Any_other_did_is_its_own_canonical_form(string did)
    {
        CanonicalDid.Of(did).Should().Be(did);
        CanonicalDid.OfSubject(did).Should().Be(did);
    }

    [Theory]
    [InlineData(SpecPeer2)]
    [InlineData(SpecPeer4Long)]
    [InlineData("did:example:bob")]
    public void Converting_twice_is_the_same_as_converting_once(string did)
    {
        var once = CanonicalDid.OfSubject(did)!;

        CanonicalDid.OfSubject(once).Should().Be(once);
    }

    [Theory]
    [InlineData("did:peer:2.")]
    [InlineData("did:peer:4")]
    [InlineData("did:example:")]
    public void A_value_over_the_length_bound_has_none(string prefix)
    {
        var longest = prefix + new string('a', LengthCap.KeyIdCap - prefix.Length);

        CanonicalDid.OfSubject(longest).Should().NotBeNull("4096 characters is within the bound (FR-API-09)");
        CanonicalDid.OfSubject(longest + "a").Should().BeNull();
        CanonicalDid.Of(longest + "a").Should().BeNull();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not a DID")]
    [InlineData("https://example.com/bob")]
    public void A_value_that_is_not_a_did_has_none(string? value)
    {
        CanonicalDid.Of(value).Should().BeNull();
        CanonicalDid.Same(value, value).Should().BeFalse();
    }

    [Fact]
    public async Task Two_different_dids_are_never_the_same()
    {
        var bob = await TwoSpellings.MintAsync(2);
        var mallory = await TwoSpellings.MintAsync(2);

        CanonicalDid.Same(bob.Long, mallory.Long).Should().BeFalse();
        CanonicalDid.Same(bob.Long, mallory.Short).Should().BeFalse();
        CanonicalDid.Same(bob.Short, mallory.Short).Should().BeFalse();
    }
}
