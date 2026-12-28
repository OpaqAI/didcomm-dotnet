using AwesomeAssertions;
using DidComm.Mediator.Coordination;
using DidComm.Mediator.Pickup;
using DidComm.Mediator.Tests.Coordination;
using DidComm.TestSupport;
using Xunit;

namespace DidComm.Mediator.Tests.Pickup;

/// <summary>
/// The two spellings of a did:peer DID are one recipient to the mailbox (#126, FR-PICK-02, -03, -11):
/// either one finds what is queued for the DID, and the answer repeats the one the request used.
/// </summary>
public sealed class RecipientSpellingsPickupTests
{
    /// <summary>did:peer method, then whether the DID is registered, addressed and asked for by its long spelling.</summary>
    public static TheoryData<int, bool, bool, bool> Spellings
    {
        get
        {
            var data = new TheoryData<int, bool, bool, bool>();
            foreach (var numalgo in new[] { 2, 4 })
            {
                foreach (var registeredLong in new[] { true, false })
                {
                    data.Add(numalgo, registeredLong, true, false);
                    data.Add(numalgo, registeredLong, false, true);
                    data.Add(numalgo, registeredLong, false, false);
                }
            }
            return data;
        }
    }

    [Theory]
    [MemberData(nameof(Spellings))]
    public async Task Either_spelling_finds_the_message_and_the_answer_repeats_the_spelling_that_was_sent(int numalgo, bool registeredLong, bool addressedLong, bool askedLong)
    {
        await using var h = await MessagePickupHandlerHarness.CreateAsync();
        var contact = await TwoSpellings.MintAsync(numalgo);
        await h.EnrolAsync(h.Alice, h.Alice, registeredLong ? contact.Long : contact.Short);
        await h.QueueAsync(h.Alice, 100, 1); // for another DID of Alice's: in none of the answers
        var id = await h.QueueAsync(addressedLong ? contact.Long : contact.Short, 200, 2);
        var asked = askedLong ? contact.Long : contact.Short;
        var t0 = h.Start.ToUnixTimeSeconds();

        var status = h.StatusRequest(h.Alice, asked);
        (await h.SendAsync(status)).ShouldBeStatus(status, h.Mediator, h.Alice, 1, 200, live: false, recipientDid: asked, times: new MessagePickupHandlerTimes(0, t0, t0));
        var status40 = h.StatusRequest40(h.Alice, asked);
        (await h.SendAsync(status40)).ShouldBeStatus40(status40, h.Mediator, h.Alice, 1, 200, live: false, recipientDid: asked, times: new MessagePickup40Times(t0 * 1000, t0 * 1000));

        var http = h.Http(h.Alice);
        var fetch = h.DeliveryRequest(h.Alice, 10, asked);
        (await h.SendAsync(fetch, http)).ShouldBeNoReply();
        http.Sent.Should().ContainSingle().Which.ShouldBeDelivery(fetch, h.Mediator, h.Alice, asked, new[] { id });

        // The same message over 4.0, once its lease has run out.
        h.Clock.Advance(new MessagePickupOptions().LeaseTimeout);
        var http40 = h.Http(h.Alice);
        var fetch40 = h.DeliveryRequest40(h.Alice, 10, asked);
        (await h.SendAsync(fetch40, http40)).ShouldBeNoReply40();
        http40.Sent.Should().ContainSingle().Which.ShouldBeDelivery40(fetch40, h.Mediator, h.Alice, asked, new[] { id });
    }

    [Fact]
    public async Task A_filter_with_the_wrong_hash_is_an_empty_queue_and_never_the_whole_one()
    {
        await using var h = await MessagePickupHandlerHarness.CreateAsync();
        var contact = await TwoSpellings.MintAsync(4);
        var other = await TwoSpellings.MintAsync(4);
        var forged = contact.Short + other.Long[other.Short.Length..]; // the contact's hash, another document
        await h.EnrolAsync(h.Alice, h.Alice, contact.Long);
        await h.QueueAsync(h.Alice, 100, 1);
        await h.QueueAsync(contact.Long, 200, 2);
        var http = h.Http(h.Alice);
        h.ResetTraces();

        var status = h.StatusRequest(h.Alice, forged);
        (await h.SendAsync(status, http)).ShouldBeStatus(status, h.Mediator, h.Alice, 0, 0, live: false, recipientDid: forged);
        var status40 = h.StatusRequest40(h.Alice, forged);
        (await h.SendAsync(status40, http)).ShouldBeStatus40(status40, h.Mediator, h.Alice, 0, 0, live: false, recipientDid: forged);
        var fetch = h.DeliveryRequest(h.Alice, 10, forged);
        (await h.SendAsync(fetch, http)).ShouldBeStatus(fetch, h.Mediator, h.Alice, 0, 0, live: false, recipientDid: forged);
        var fetch40 = h.DeliveryRequest40(h.Alice, 10, forged);
        (await h.SendAsync(fetch40, http)).ShouldBeEmptyDelivery40(fetch40, h.Mediator, h.Alice, forged);

        http.Attempts.Should().BeEmpty();
        h.MediationTrace.Should().BeEmpty("the value alone decides it");
        h.StoreTrace.Should().BeEmpty();
        (await h.StoredAsync(h.Alice)).Should().Be(2);
        (await h.Fixture.Queue.DeliverAsync(forged, PickupFixture.Payload(100, 3))).Outcome.Should().Be(PickupDeliveryOutcome.NotRegistered);
    }

    [Fact]
    public async Task A_filter_that_names_nobody_cannot_be_handed_to_a_store()
    {
        var contact = await TwoSpellings.MintAsync(4);

        foreach (var value in new[] { contact.Long + "x", contact.Short + "#key-1", "not a DID", "" })
        {
            var filter = PickupFilter.Of(value);
            filter.IsNone.Should().BeFalse();
            filter.NamesNobody.Should().BeTrue();
            filter.Sent.Should().Be(value);
            // A store reads null as "the whole queue".
            FluentActions.Invoking(() => filter.ForStore).Should().Throw<InvalidOperationException>();
        }

        PickupFilter.Of(null).IsNone.Should().BeTrue();
        PickupFilter.Of(null).ForStore.Should().BeNull();
        PickupFilter.Of(contact.Long).ForStore.Should().Be(contact.Short);
        PickupFilter.Of(contact.Long).Sent.Should().Be(contact.Long);
    }

    /// <summary>A record the host wrote itself with the DID as it was registered, over stores that compare as text: delivered, not removed as unregistered.</summary>
    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_stored_record_is_never_removed_for_the_spelling_of_its_did(int numalgo)
    {
        await using var h = await MessagePickupHandlerHarness.CreateAsync();
        var contact = await TwoSpellings.MintAsync(numalgo);
        await h.EnrolAsync(h.Alice, h.Alice, contact.Long);
        var id = await h.QueueAsync(contact.Long, 200, 1);
        h.Store.OnLease = async (request, ct) => (await h.Store.Inner.LeaseAsync(request, ct)).Select(m => m with { RecipientDid = contact.Long }).ToArray();
        h.Mediation.OnFindGrantByRecipientDid = (did, ct) => did == contact.Long ? default : h.Mediation.Inner.FindGrantByRecipientDidAsync(did, ct);
        var http = h.Http(h.Alice);

        var fetch = h.DeliveryRequest(h.Alice, 10);
        (await h.SendAsync(fetch, http)).ShouldBeNoReply();

        http.Sent.Should().ContainSingle().Which.ShouldBeDelivery(fetch, h.Mediator, h.Alice, null, new[] { id });
        (await h.StoredAsync(h.Alice)).Should().Be(1);
    }

    [Theory]
    [InlineData(2, true)]
    [InlineData(2, false)]
    [InlineData(4, true)]
    [InlineData(4, false)]
    public async Task A_did_removed_by_one_spelling_while_a_message_to_the_other_is_stored_keeps_nothing(int numalgo, bool sentToLong)
    {
        await using var h = await MessagePickupHandlerHarness.CreateAsync();
        var contact = await TwoSpellings.MintAsync(numalgo);
        var (sentTo, removedBy) = sentToLong ? (contact.Long, contact.Short) : (contact.Short, contact.Long);
        await h.EnrolAsync(h.Alice, h.Alice, contact.Long);
        h.Store.OnEnqueue = async (message, lease, now, ct) =>
        {
            var outcome = await h.Store.Inner.EnqueueAsync(message, lease, now, ct);
            await h.Mediation.UpdateRecipientsAsync(h.Alice, [new RecipientChange(removedBy, RecipientUpdateAction.Remove)], ct);
            return outcome;
        };

        var result = await h.Fixture.Queue.DeliverAsync(sentTo, PickupFixture.Payload(100));

        result.Outcome.Should().Be(PickupDeliveryOutcome.NotRegistered);
        h.Store.Inner.MessageCount.Should().Be(0);
    }

    [Theory]
    [InlineData(2)]
    [InlineData(4)]
    public async Task A_revoke_by_the_peers_did_ends_everything_and_frees_both_spellings(int numalgo)
    {
        await using var fixture = PickupFixture.Create();
        var mediator = (await fixture.NewPeerAsync()).Did;
        var mallory = (await fixture.NewPeerAsync()).Did;
        var bob = await TwoSpellings.MintAsync(numalgo);

        foreach (var next in new[] { bob.Long, bob.Short })
        {
            await fixture.EnrolAsync(bob.Long, mediator, bob.Long);
            await fixture.QueueAsync(bob.Short, PickupFixture.Payload(100));

            (await fixture.Queue.RevokeAndPurgeAsync(bob.Long)).Should().Be(new GrantRevocation(Revoked: true, Purged: 1));

            fixture.Memory.MessageCount.Should().Be(0);
            (await fixture.Host.Store.FindGrantByRecipientDidAsync(bob.Long, CancellationToken.None)).Should().BeNull();
            // Another peer can take the DID now, by either spelling; EnrolAsync throws when it can't.
            await fixture.EnrolAsync(mallory, mediator, next);
            await fixture.Queue.RevokeAndPurgeAsync(mallory);
        }
    }
}
