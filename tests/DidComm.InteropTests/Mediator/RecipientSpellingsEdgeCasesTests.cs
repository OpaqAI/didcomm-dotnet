using System.Net;
using AwesomeAssertions;
using DidComm.InteropTests.Mediator.Client;
using DidComm.Mediator.Coordination;
using DidComm.Mediator.Pickup;
using DidComm.Protocols.Routing;
using DidComm.TestSupport;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace DidComm.InteropTests.Mediator;

/// <summary>
/// The less common ways the two spellings of a did:peer DID meet in one mediator (#126): several
/// layers, extra routing keys, and DIDs as long as the library accepts.
/// </summary>
public sealed class RecipientSpellingsEdgeCasesTests
{
    [Theory]
    [InlineData(2, RewrapMode.PassThrough)]
    [InlineData(4, RewrapMode.PassThrough)]
    [InlineData(2, RewrapMode.ReanoncryptToNext)]
    [InlineData(4, RewrapMode.ReanoncryptToNext)]
    public async Task Layers_that_name_the_mediator_in_turn_by_either_spelling_are_all_opened(int numalgo, RewrapMode mode)
    {
        var own = await TwoSpellings.MintAsync(numalgo, "http://mediator.test/");
        await using var mediator = await MediatorTestServer.StartAsync(o =>
        {
            o.Identity = own.Identity(useLong: true);
            o.Mediator = m => m.RewrapMode = mode;
        });
        var bob = await mediator.NewPeerAsync();
        var contact = await TwoSpellings.MintAsync(numalgo);
        await mediator.EnrolAsync(bob, contact.Short);
        var alice = await mediator.NewSenderAsync();

        var (packed, _) = await alice.ForwardAsync(own.Long, contact.Long, await alice.AuthcryptAsync(alice.Note(contact.Long), contact.Long));
        foreach (var next in new[] { own.Short + "#key-1", own.Long, own.Short })
            (packed, _) = await alice.ForwardAsync(own.Long, next, packed);
        await PostAsync(mediator, packed);

        mediator.Outcomes.Should().Equal(ForwardOutcomes.Queued);
        (await mediator.FetchAsync(bob)).Should().ContainSingle();
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task A_layer_for_a_wallets_extra_routing_key_is_opened_whichever_spelling_next_and_the_filter_use(int numalgo, bool nextLong)
    {
        // The mediator writes the DID as sent into that layer; the wallet holds the long spelling.
        var contact = await TwoSpellings.MintAsync(numalgo);
        var agreement = contact.LongKeys.Single(k => k.Crv == "X25519");
        var routingKey = new Jwk { Kty = agreement.Kty, Crv = agreement.Crv, X = agreement.X, Kid = agreement.Kid };
        await using var mediator = await MediatorTestServer.StartAsync(o =>
            o.ConfigureServices = s => s.AddSingleton<IRecipientRoutingKeyProvider>(new OneRoutingKey(routingKey)));
        await using var harness = await MediatorClientHarness.CreateAsync(mediator);
        var account = await harness.NewPeerAsync();
        harness.Hold(mediator.Own(contact.Peer(useLong: true)));
        await mediator.EnrolAsync(account, contact.Long);
        var alice = await mediator.NewSenderAsync();
        var note = alice.Note(contact.Long);

        var (packed, _) = await alice.ForwardAsync(mediator.Did, nextLong ? contact.Long : contact.Short, await alice.AuthcryptAsync(note, contact.Long));
        await PostAsync(mediator, packed);
        var batch = await harness.Pickup.FetchAsync(mediator.Did, account.Did, 10, contact.Short);

        var item = batch.Items.Should().ContainSingle().Subject;
        item.Error.Should().BeNull();
        item.Unpacked!.Message.Id.Should().Be(note.Id);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task The_longest_did_the_library_accepts_is_one_recipient_and_one_character_more_is_none(int numalgo)
    {
        await using var mediator = await MediatorTestServer.StartAsync();
        var bob = await mediator.NewPeerAsync();
        await mediator.EnrolAsync(bob);
        var (longest, tooLong) = (OfLength(numalgo, 2048), OfLength(numalgo, 2049));
        var other = TwoSpellings.ShortOf(longest);
        await mediator.EnrolAsync(bob, longest);
        (await AddAsync(mediator, bob, other)).Should().Be(RecipientUpdateOutcome.NoChange);
        var alice = await mediator.NewSenderAsync();
        var note = await alice.AuthcryptAsync(alice.Note(bob.Did), bob.Did);

        // A DID URL may have 4096 characters.
        foreach (var next in new[] { longest, other, Fill(longest + "#", 4096), Fill(other + "#", 4096), Fill(longest + "#", 4097), tooLong, tooLong + "#key-1" })
        {
            var (packed, _) = await alice.ForwardAsync(mediator.Did, bob.Did, note, forward => forward.Body!["next"] = next);
            await PostAsync(mediator, packed);
        }

        mediator.Outcomes.Should().Equal(
            ForwardOutcomes.Queued, ForwardOutcomes.Queued, ForwardOutcomes.Queued, ForwardOutcomes.Queued,
            ForwardOutcomes.DroppedMalformed, ForwardOutcomes.DroppedMalformed, ForwardOutcomes.DroppedMalformed);
        foreach (var spelling in new[] { longest, other })
            (await mediator.StatusAsync(bob, spelling)).MessageCount.Should().Be(4);
    }

    private static async Task PostAsync(MediatorTestServer mediator, string packed)
    {
        (await mediator.PostAsync(packed)).Status.Should().Be(HttpStatusCode.Accepted);
        await mediator.FlushAsync();
    }

    private static async Task<RecipientUpdateOutcome> AddAsync(MediatorTestServer mediator, AspNetCore.TestPeer peer, string did)
    {
        var update = CoordinateMediation.CreateRecipientUpdate(peer.Did, mediator.Did, new[] { new RecipientUpdate(did, RecipientUpdateAction.Add) });
        CoordinateMediation.TryParseRecipientUpdateResponse((await mediator.AskAsync(peer, update)).Message, out var results).Should().BeTrue();
        var result = results.Should().ContainSingle().Subject;
        result.RecipientDid.Should().Be(did, "an answer names the DID as it was sent");
        return result.Result;
    }

    /// <summary>A did:peer DID of exactly <paramref name="length"/> characters. Only its spelling is real: nothing resolves it.</summary>
    private static string OfLength(int numalgo, int length)
    {
        if (numalgo == 2)
            return Fill("did:peer:2.", length);
        // The hash of a did:peer:4 is computed as that of a did:peer:2: over what follows the numalgo.
        for (var document = "z"; ; document += "a")
        {
            var hash = TwoSpellings.ShortOf("did:peer:2" + document)["did:peer:3".Length..];
            var did = $"did:peer:4{hash}:{document}";
            if (did.Length == length)
                return did;
            if (did.Length < length - 2)
                document += new string('a', length - 2 - did.Length);
        }
    }

    private static string Fill(string start, int length) => start.PadRight(length, 'a');

    private sealed class OneRoutingKey(Jwk key) : IRecipientRoutingKeyProvider
    {
        public ValueTask<IReadOnlyList<Jwk>> GetAsync(string recipientDid, CancellationToken ct) => new(new[] { key });
    }
}
